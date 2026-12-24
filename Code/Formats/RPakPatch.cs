using System;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// The page data of a patched RPak ("name(01).rpak"), rebuilt on demand from the pak files it patches.
/// <para>
/// A patch pak holds the complete header and tables of the new pak version (every asset, page and pointer), its new
/// pages (from <c>patchPageCount</c> on), and an edit stream. The pages below <c>patchPageCount</c> are not stored: the
/// game rebuilds them while it streams the older paks (the base pak, or a lower patch) through the edit stream. Pages
/// are filled in load order, pages <c>patchPageCount</c>..N-1 first and then 0..patchPageCount-1, from one input stream:
/// the patch pak's own page data, then each older pak's decompressed data after its 0x80 byte header, in the order of
/// the patch header's file index list. Asset header pages are filled header by header (in page and offset order); the
/// bytes between two headers of a page are skipped, and nothing past a page's last header is filled.
/// </para>
/// <para>
/// Edit stream layout: two prefix code tables (commands, 64 entries; size exponents, 256 entries), each a run of bytes
/// holding (symbol &lt;&lt; 3 | code length - 1) in code order. Then, read LSB first: 24 bits giving the offset of
/// the literal data from the end of the tables, followed by the commands. A command is a 6 bit table lookup; commands
/// 0-3 then carry a size, an 8 bit lookup giving an exponent e and e more bits, size = 2^e + bits. Commands:
/// 0 copy from input, 1 skip input, 2 insert literal bytes, 3 replace (literal bytes out, input skipped by as much),
/// 4 and 5 replace one byte then copy 3 or 7, 6 replace two bytes then copy 6.
/// </para>
/// <para>
/// Rather than rebuilding pages, the edit stream is run once when the pak opens, without touching any data, into two
/// sorted lists: which input bytes each output range comes from, and which literal bytes overwrite output. A read then
/// copies from the older paks (through their own block caches) and applies the literals, so nothing is held in memory
/// but the edit stream and those lists.
/// </para>
/// </summary>
public sealed class RPakPatch
{
	/// <summary>An input source: <paramref name="Length"/> bytes of an older pak's decompressed data.</summary>
	public sealed record Input( string Name, long Length, Action<long, Span<byte>> Read );

	/// <summary>Output range [Out, Out + Length) comes from input position In.</summary>
	readonly record struct Run( long Out, long In, long Length );

	/// <summary>Output range [Out, Out + Length) is literal data at edit stream offset Literal.</summary>
	readonly record struct Literal( long Out, int Data, int Length );

	readonly Input[] _inputs;
	readonly long[] _inputStarts;
	readonly byte[] _edit;
	readonly Run[] _runs;
	readonly long[] _runOuts;
	readonly Literal[] _literals;
	readonly long[] _literalOuts;

	/// <summary>
	/// Runs the edit stream over the page layout of the patched pak.
	/// </summary>
	/// <param name="pageStarts">Each page's position in the output (the page area), in page order.</param>
	/// <param name="pageSizes">Each page's size.</param>
	/// <param name="pageIsHeader">Whether each page is in an asset header segment.</param>
	/// <param name="headers">Every asset's header pointer and size.</param>
	/// <param name="firstPage">The patch data header's page count: the first page held by the patch pak itself.</param>
	/// <param name="edit">The edit stream.</param>
	/// <param name="inputs">The input stream, in order: the patch pak's own page data, then the older paks.</param>
	public RPakPatch( string name, long[] pageStarts, int[] pageSizes, bool[] pageIsHeader, (RPak.PagePtr Ptr, int Size)[] headers,
		int firstPage, byte[] edit, Input[] inputs )
	{
		_edit = edit;
		_inputs = inputs;
		_inputStarts = new long[inputs.Length + 1];
		for ( var i = 0; i < inputs.Length; i++ )
			_inputStarts[i + 1] = _inputStarts[i] + inputs[i].Length;

		var pages = pageSizes.Length;
		if ( firstPage < 0 || firstPage > pages )
			throw new InvalidDataException( $"{name}: patch page count {firstPage} of {pages}." );

		var runs = new List<Run>();
		var literals = new List<Literal>();
		long inPos = 0;

		void Map( long outPos, long inStart, long length )
		{
			if ( runs.Count > 0 )
			{
				var last = runs[^1];
				if ( last.Out + last.Length == outPos && last.In + last.Length == inStart )
				{
					runs[^1] = last with { Length = last.Length + length };
					return;
				}
			}
			runs.Add( new Run( outPos, inStart, length ) );
		}

		void Put( long outPos, int data, int length )
		{
			if ( data + (long)length > edit.Length )
				throw new InvalidDataException( $"{name}: patch literal data runs past the edit stream." );
			if ( literals.Count > 0 )
			{
				var last = literals[^1];
				if ( last.Out + last.Length == outPos && last.Data + last.Length == data )
				{
					literals[^1] = last with { Length = last.Length + length };
					return;
				}
			}
			literals.Add( new Literal( outPos, data, length ) );
		}

		// Edit stream: the two code tables, then a bit stream starting with the literal data offset.
		var commandSymbols = new byte[64];
		var commandLengths = new byte[64];
		var exponentSymbols = new byte[256];
		var exponentLengths = new byte[256];
		var tableEnd = DecodeTable( edit, 0, 6, commandSymbols, commandLengths, name );
		tableEnd = DecodeTable( edit, tableEnd, 8, exponentSymbols, exponentLengths, name );
		var bits = new BitReader( edit, tableEnd );
		var literal = tableEnd + (int)bits.Take( 24 );

		// The first command copies the patch pak's own pages (the inputs start with them).
		var command = 0;
		long count = inputs.Length > 0 ? inputs[0].Length : 0;
		var pendingLiterals = 0;

		using var destinations = Destinations( name, pageStarts, pageSizes, pageIsHeader, headers, firstPage ).GetEnumerator();
		long outPos = 0, room = 0, skip = 0;
		while ( true )
		{
			if ( room == 0 && skip == 0 )
			{
				if ( !destinations.MoveNext() )
					break;
				(outPos, room, skip) = destinations.Current;
				continue;
			}

			if ( count == 0 && pendingLiterals == 0 )
			{
				if ( bits.BytePosition > edit.Length )
					throw new InvalidDataException( $"{name}: the patch edit stream ended with pages left to fill." );
				var index = (int)bits.Peek( 6 );
				command = commandSymbols[index];
				bits.Skip( commandLengths[index] );
				switch ( command )
				{
					case <= 3:
						var e = (int)bits.Peek( 8 );
						var exponent = exponentSymbols[e];
						bits.Skip( exponentLengths[e] );
						if ( exponent > 40 )
							throw new InvalidDataException( $"{name}: bad patch command size." );
						count = (1L << exponent) + (long)bits.Take( exponent );
						break;
					case 4: pendingLiterals = 1; count = 3; command = 0; break;
					case 5: pendingLiterals = 1; count = 7; command = 0; break;
					case 6: pendingLiterals = 2; count = 6; command = 0; break;
					default: throw new InvalidDataException( $"{name}: unknown patch command {command}." );
				}
			}

			// Commands 4-6 start with literal bytes replacing input bytes (whatever skip is pending).
			if ( pendingLiterals > 0 )
			{
				if ( room == 0 )
					throw new InvalidDataException( $"{name}: patch literal with no destination." );
				var n = (int)Math.Min( pendingLiterals, room );
				Map( outPos, inPos, n );
				Put( outPos, literal, n );
				literal += n;
				inPos += n;
				outPos += n;
				room -= n;
				pendingLiterals -= n;
				continue;
			}

			switch ( command )
			{
				case 0: // copy input
				case 2: // insert literal data
				{
					if ( skip > 0 )
					{
						// The gap before an asset header: consumed by these two commands only, and not written.
						var s = Math.Min( count, skip );
						if ( command == 0 ) inPos += s; else literal += (int)s;
						skip -= s;
						count -= s;
						break;
					}
					var n = Math.Min( count, room );
					if ( command == 0 )
					{
						Map( outPos, inPos, n );
						inPos += n;
					}
					else
					{
						Put( outPos, literal, (int)n );
						literal += (int)n;
					}
					outPos += n;
					room -= n;
					count -= n;
					break;
				}
				case 1: // skip input
					inPos += count;
					count = 0;
					break;
				case 3: // replace: literal data out, input skipped by as much
				{
					if ( room == 0 )
						throw new InvalidDataException( $"{name}: patch replace with no destination." );
					var n = Math.Min( count, room );
					Map( outPos, inPos, n );
					Put( outPos, literal, (int)n );
					literal += (int)n;
					inPos += n;
					outPos += n;
					room -= n;
					count -= n;
					break;
				}
			}
		}

		if ( inPos > _inputStarts[^1] )
			throw new InvalidDataException( $"{name}: patch reads {inPos} input bytes of {_inputStarts[^1]}." );

		runs.Sort( ( a, b ) => a.Out.CompareTo( b.Out ) );
		literals.Sort( ( a, b ) => a.Out.CompareTo( b.Out ) );
		_runs = runs.ToArray();
		_literals = literals.ToArray();
		_runOuts = Array.ConvertAll( _runs, r => r.Out );
		_literalOuts = Array.ConvertAll( _literals, l => l.Out );
	}

	/// <summary>
	/// Where the edit stream's output goes, in load order: whole pages, or for header pages each asset header with the gap
	/// before it (Skip).
	/// </summary>
	static IEnumerable<(long Out, long Size, long Skip)> Destinations( string name, long[] pageStarts, int[] pageSizes, bool[] pageIsHeader,
		(RPak.PagePtr Ptr, int Size)[] headers, int firstPage )
	{
		var pages = pageSizes.Length;
		var pageHeaders = HeadersByPage( name, pageSizes, pageIsHeader, headers );
		for ( var k = 0; k < pages; k++ )
		{
			var p = (firstPage + k) % pages;
			if ( !pageIsHeader[p] )
			{
				if ( pageSizes[p] > 0 )
					yield return (pageStarts[p], pageSizes[p], 0);
				continue;
			}
			var list = pageHeaders[p];
			if ( list is null )
				continue;
			for ( var i = 0; i < list.Count; i++ )
			{
				var skip = i == 0 ? 0 : list[i].Offset - (list[i - 1].Offset + list[i - 1].Size);
				if ( skip < 0 )
					throw new InvalidDataException( $"{name}: asset headers overlap in page {p}." );
				if ( list[i].Size > 0 )
					yield return (pageStarts[p] + list[i].Offset, list[i].Size, skip);
			}
		}
	}

	/// <summary>The asset headers in each header page, by offset; null for a page without any.</summary>
	static List<(int Offset, int Size)>[] HeadersByPage( string name, int[] pageSizes, bool[] pageIsHeader, (RPak.PagePtr Ptr, int Size)[] headers )
	{
		var result = new List<(int Offset, int Size)>[pageSizes.Length];
		foreach ( var (ptr, size) in headers )
		{
			if ( !ptr.IsValid || ptr.Index >= pageSizes.Length || !pageIsHeader[ptr.Index] )
				continue;
			if ( ptr.Offset + (long)size > pageSizes[ptr.Index] )
				throw new InvalidDataException( $"{name}: asset header {ptr} + {size} is past its page." );
			(result[ptr.Index] ??= []).Add( (ptr.Offset, size) );
		}
		foreach ( var list in result )
			list?.Sort( ( a, b ) => a.Offset.CompareTo( b.Offset ) );
		return result;
	}

	/// <summary>
	/// The patch number the game loads for each patched pak, from patch_master.rpak's "Ptch" asset: u32 unknown, u32
	/// count, a pointer to <c>count</c> name pointers ("common.rpak") and a pointer to <c>count</c> u8 patch numbers.
	/// </summary>
	public static Dictionary<string, int> ReadPatchMaster( RPak master )
	{
		var result = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var type = RPak.FourCC( "Ptch" );
		foreach ( var asset in master.Assets )
		{
			if ( asset.Type != type || asset.HeaderSize < 24 )
				continue;
			var header = master.Read( asset.Header, 24 );
			var count = BitConverter.ToInt32( header, 4 );
			if ( count <= 0 || count > 100000 )
				continue;
			var names = master.ReadPointer( asset.Header, 8 );
			var numbers = master.Read( master.ReadPointer( asset.Header, 16 ), count );
			var pointers = master.Read( names, count * 8 );
			for ( var i = 0; i < count; i++ )
			{
				var name = master.ReadString( new RPak.PagePtr( BitConverter.ToInt32( pointers, i * 8 ), BitConverter.ToInt32( pointers, i * 8 + 4 ) ) );
				if ( !string.IsNullOrEmpty( name ) )
					result[name.Replace( '\\', '/' ).Split( '/' )[^1]] = numbers[i];
			}
		}
		return result;
	}

	/// <summary>Copies patched page-area bytes at <paramref name="position"/> into <paramref name="destination"/>.</summary>
	public void Read( long position, Span<byte> destination )
	{
		destination.Clear();
		var end = position + destination.Length;

		for ( var i = First( _runOuts, position, r => _runs[r].Out + _runs[r].Length ); i < _runs.Length && _runs[i].Out < end; i++ )
		{
			var run = _runs[i];
			var from = Math.Max( position, run.Out );
			var to = Math.Min( end, run.Out + run.Length );
			if ( to > from )
				ReadInput( run.In + (from - run.Out), destination.Slice( (int)(from - position), (int)(to - from) ) );
		}

		for ( var i = First( _literalOuts, position, l => _literals[l].Out + _literals[l].Length ); i < _literals.Length && _literals[i].Out < end; i++ )
		{
			var lit = _literals[i];
			var from = Math.Max( position, lit.Out );
			var to = Math.Min( end, lit.Out + lit.Length );
			if ( to > from )
				_edit.AsSpan( lit.Data + (int)(from - lit.Out), (int)(to - from) ).CopyTo( destination.Slice( (int)(from - position), (int)(to - from) ) );
		}
	}

	/// <summary>Which input a position of the page area is copied from, and where in it (the first input when it's only literal data).</summary>
	public (int Input, long Position) Source( long position )
	{
		var i = First( _runOuts, position, r => _runs[r].Out + _runs[r].Length );
		if ( i >= _runs.Length || _runs[i].Out > position )
			return (0, 0);
		var from = _runs[i].In + (position - _runs[i].Out);
		var input = InputAt( from );
		return (input, from - _inputStarts[input]);
	}

	/// <summary>The input that holds a position of the input stream.</summary>
	int InputAt( long position )
	{
		var i = Array.BinarySearch( _inputStarts, position );
		if ( i < 0 )
			i = ~i - 1;
		while ( i < _inputs.Length - 1 && _inputStarts[i + 1] <= position )
			i++;
		if ( i < 0 || i >= _inputs.Length )
			throw new InvalidDataException( $"Patch input position {position} is out of range." );
		return i;
	}

	/// <summary>The first range (sorted by start, not overlapping) that ends after <paramref name="position"/>.</summary>
	static int First( long[] starts, long position, Func<int, long> endOf )
	{
		var i = Array.BinarySearch( starts, position );
		if ( i < 0 )
			i = ~i;
		if ( i > 0 && endOf( i - 1 ) > position )
			i--;
		return i;
	}

	void ReadInput( long position, Span<byte> destination )
	{
		while ( destination.Length > 0 )
		{
			var i = InputAt( position );
			var within = position - _inputStarts[i];
			var n = (int)Math.Min( destination.Length, _inputs[i].Length - within );
			_inputs[i].Read( within, destination[..n] );
			destination = destination[n..];
			position += n;
		}
	}

	/// <summary>
	/// Decodes one prefix code table of 2^<paramref name="bits"/> entries, indexed by the next <paramref name="bits"/>
	/// stream bits (LSB first). Each byte gives one code: the low bits are its length - 1, the rest its symbol; codes
	/// are assigned canonically in byte order. Returns the offset after the table.
	/// </summary>
	static int DecodeTable( byte[] data, int offset, int bits, byte[] symbols, byte[] lengths, string name )
	{
		var lengthBits = 0;
		for ( var v = bits - 2; v > 0; v >>= 1 )
			lengthBits++;
		var lengthMask = (1 << lengthBits) - 1;
		var size = 1 << bits;
		var left = size;
		var code = 0;
		var previous = 0;
		var filled = new bool[size];
		while ( left > 0 )
		{
			if ( offset >= data.Length )
				throw new InvalidDataException( $"{name}: patch code table runs past the edit stream." );
			var b = data[offset++];
			var length = (b & lengthMask) + 1;
			if ( length > bits || length < previous )
				throw new InvalidDataException( $"{name}: bad patch code table." );
			if ( previous != 0 )
				code = (code + 1) << (length - previous);
			previous = length;
			if ( code >= 1 << length )
				throw new InvalidDataException( $"{name}: patch code table overflows." );

			var reversed = 0;
			for ( var i = 0; i < length; i++ )
				reversed |= ((code >> i) & 1) << (length - 1 - i);
			for ( var j = reversed; j < size; j += 1 << length )
			{
				if ( filled[j] )
					throw new InvalidDataException( $"{name}: patch code table overlaps." );
				filled[j] = true;
				symbols[j] = (byte)(b >> lengthBits);
				lengths[j] = (byte)length;
				left--;
			}
		}
		return offset;
	}

	/// <summary>Reads bits LSB first; past the end of the data it reads zeros.</summary>
	sealed class BitReader( byte[] data, int byteOffset )
	{
		long _bit = byteOffset * 8L;

		public long BytePosition => _bit >> 3;

		public ulong Peek( int count )
		{
			ulong value = 0;
			var got = 0;
			var bit = _bit;
			while ( got < count )
			{
				var index = bit >> 3;
				var shift = (int)(bit & 7);
				ulong b = index < data.Length ? data[index] : 0u;
				var take = Math.Min( 8 - shift, count - got );
				value |= ((b >> shift) & ((1UL << take) - 1)) << got;
				got += take;
				bit += take;
			}
			return value;
		}

		public void Skip( int count ) => _bit += count;

		public ulong Take( int count )
		{
			var v = Peek( count );
			_bit += count;
			return v;
		}
	}
}
