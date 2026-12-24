using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using ApexMount.Oodle;

namespace ApexMount.Formats;

/// <summary>
/// An Apex Legends RPak (version 8). Assets point into "pages" by (page index, offset) pairs.
/// <para>
/// Header layout (0x80 bytes): magic, version, flags, file time, checksum, compressed size, embedded starpak offset,
/// padding, decompressed size (header included), embedded starpak size, padding, then u16 starpak path sizes, virtual
/// segment count, page count, patch count, alignment, u32 pointer, asset, GUID reference and relation counts, then the
/// sizes of two extra non-paged blocks at 0x74 and 0x78.
/// </para>
/// <para>
/// A patch pak ("common(01).rpak", patch count &gt; 0) is the complete newer version of its pak: its header and
/// tables list every asset and page. After the 0x80 byte header it has a patch header (edit stream size, the number
/// of pages rebuilt from the older paks, then per older pak its compressed and decompressed sizes and its patch
/// number), then the usual tables, the edit stream, and only the pages from that page number on. The other pages are
/// rebuilt from the older paks by <see cref="RPakPatch"/>. The game picks the patch to load from patch_master.rpak;
/// <see cref="Name"/> stays the base pak's name.
/// </para>
/// Oodle compressed paks are read through an <see cref="OodleBlockReader"/>, so only the parts that are used get
/// decompressed.
/// </summary>
public sealed class RPak
{
	public const int HeaderSize = 0x80;
	private const int AssetEntrySize = 0x50;

	private const ushort FlagRTech = 0x100;
	private const ushort FlagOodle = 0x200;
	private const ushort FlagZstd = 0x8000;

	public readonly record struct PagePtr( int Index, int Offset )
	{
		public bool IsValid => Index >= 0 && Offset >= 0;
	}

	public readonly record struct Asset( ulong Guid, uint Type, int Version, PagePtr Header, PagePtr Data,
		long StarpakOffset, long OptStarpakOffset, int HeaderSize )
	{
		public string TypeName => Encoding.ASCII.GetString( BitConverter.GetBytes( Type ) );
		public int StarpakIndex => StarpakOffset == -1 ? -1 : (int)(StarpakOffset & 0xFFF);
		public long StarpakDataOffset => StarpakOffset & ~0xFFFL;
		public int OptStarpakIndex => OptStarpakOffset == -1 ? -1 : (int)(OptStarpakOffset & 0xFFF);
	}

	/// <summary>The pak's name: the base pak's file name, also for a patched pak ("common.rpak").</summary>
	public string Name { get; }
	/// <summary>The file this pak was read from: the newest patch ("common(01).rpak") or the base pak.</summary>
	public string FileName { get; }
	/// <summary>How the pages of a patched pak are rebuilt (null when not patched).</summary>
	public RPakPatch Patch { get; }
	public ushort Flags { get; }
	public string[] StarPaks { get; }
	public string[] OptStarPaks { get; }
	public Asset[] Assets { get; }
	/// <summary>
	/// The size of the pak decompressed, header included. For a patched pak, the size the pages would take in one
	/// unpatched pak: its header and tables, then every page.
	/// </summary>
	public long DecompressedSize { get; }

	private readonly PakData _data;
	private readonly PakData[] _older = [];
	private readonly long _pageAreaStart;

	/// <summary>Drops this pak's decompressed blocks from the shared block cache (when the pak is closed).</summary>
	public void ReleaseCache()
	{
		_data.Oodle?.ReleaseCache();
		foreach ( var older in _older )
			older.Oodle?.ReleaseCache();
	}

	/// <summary>
	/// The pages that hold asset headers, once read. They're few and small (190 of common.rpak's 19,597, 12 MB) but lie all
	/// over the pak, and every asset starts at its header: without these, finding a material's textures decompresses a block
	/// for each.
	/// </summary>
	private readonly byte[][] _headerPages;
	private readonly bool[] _isHeaderPage;

	/// <summary>Reads all of the pak's asset headers ahead, for a load that needs many of its assets.</summary>
	public void KeepHeaders( Action<int, Action<int>> parallelFor ) =>
		ForEachByBlock( _pages.Length, i => new PagePtr( _isHeaderPage[i] && _headerPages[i] is null ? i : -1, 0 ), parallelFor, i =>
		{
			// A page that can't be read is left for whoever needs something in it, who says what that was.
			try { HeaderPage( i ); }
			catch ( Exception ) { }
		} );

	/// <summary>Frees the asset headers. Call when a big load is done; they're read again when needed.</summary>
	public void ReleaseHeaders() => Array.Clear( _headerPages );

	private byte[] HeaderPage( int index ) => _headerPages[index] ??= ReadAt( _pages[index], _pageSizes[index] );
	private readonly long[] _pages;
	private readonly int[] _pageSizes;

	/// <summary>Whether this reader can open a pak with this header, and if not, why.</summary>
	public static bool IsSupportedHeader( ReadOnlySpan<byte> header, out string reason )
	{
		reason = null;
		if ( header.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian( header ) != 0x6B615052 )
			reason = "not an RPak";
		else if ( BinaryPrimitives.ReadUInt16LittleEndian( header[4..] ) != 8 )
			reason = $"RPak version {BinaryPrimitives.ReadUInt16LittleEndian( header[4..] )}";
		else
		{
			var flags = BinaryPrimitives.ReadUInt16LittleEndian( header[6..] );
			if ( (flags & FlagZstd) != 0 ) reason = "ZStandard compression is not supported";
			else if ( (flags & FlagRTech) != 0 ) reason = "RTech compression is not supported";
		}
		return reason == null;
	}

	/// <summary>
	/// The base pak name of a pak file name: "common(01).rpak" gives "common.rpak". Other names are returned as is.
	/// </summary>
	public static string BaseName( string fileName )
	{
		var open = fileName.LastIndexOf( '(' );
		if ( !IsPatchSuffix( fileName, open ) )
			return fileName;
		return fileName[..open] + fileName[(open + 4)..];
	}

	/// <summary>The patch number of a pak file name: 1 for "common(01).rpak", 0 for "common.rpak".</summary>
	public static int PatchNumber( string fileName )
	{
		var open = fileName.LastIndexOf( '(' );
		if ( !IsPatchSuffix( fileName, open ) )
			return 0;
		return (fileName[open + 1] - '0') * 10 + (fileName[open + 2] - '0');
	}

	static bool IsPatchSuffix( string fileName, int open ) =>
		open >= 0 && open + 3 < fileName.Length && fileName[open + 3] == ')'
		&& fileName[open + 1] >= '0' && fileName[open + 1] <= '9' && fileName[open + 2] >= '0' && fileName[open + 2] <= '9';

	/// <summary>The file name of patch <paramref name="number"/> of a base pak (0 is the base pak itself).</summary>
	public static string PatchFileName( string baseName, int number )
	{
		if ( number == 0 )
			return baseName;
		var dot = baseName.LastIndexOf( '.' );
		var stem = dot < 0 ? baseName : baseName[..dot];
		var extension = dot < 0 ? "" : baseName[dot..];
		return $"{stem}({number:00}){extension}";
	}

	/// <param name="fileName">The pak file's name ("common.rpak" or a patch, "common(01).rpak").</param>
	/// <param name="readFile">Reads <c>count</c> bytes of the pak file at an absolute position.</param>
	/// <param name="openFile">
	/// Opens another pak file of the same folder by name and gives its reader. Needed for a patch pak, which is rebuilt
	/// from the older paks it patches.
	/// </param>
	public RPak( string fileName, ReadBytes readFile, Func<string, ReadBytes> openFile = null )
	{
		FileName = fileName;
		Name = BaseName( fileName );
		_data = new PakData( fileName, readFile );
		var header = _data.Header;
		Flags = BinaryPrimitives.ReadUInt16LittleEndian( header.AsSpan( 6 ) );

		int U16( int o ) => BinaryPrimitives.ReadUInt16LittleEndian( header.AsSpan( o ) );
		int I32( int o ) => BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( o ) );

		var patchCount = U16( 0x50 );
		var starpakSize = U16( 0x48 );
		var optStarpakSize = U16( 0x4A );
		var segments = U16( 0x4C );
		var pages = U16( 0x4E );
		var pointers = I32( 0x54 );
		var assets = I32( 0x58 );
		var guidRefs = I32( 0x5C );
		var relations = I32( 0x60 );
		var extraSize = (uint)I32( 0x74 );
		var extraSize2 = (uint)I32( 0x78 );

		// A patch pak: after the header, the patch data header (edit stream size, number of pages taken from older paks),
		// then per older pak its compressed and decompressed size, then per older pak its patch number (0: the base).
		var patchHeaderSize = patchCount > 0 ? 8 + 18 * patchCount : 0;
		var patchHeader = patchCount > 0 ? _data.Read( HeaderSize, patchHeaderSize ) : null;
		var editSize = patchCount > 0 ? BinaryPrimitives.ReadInt32LittleEndian( patchHeader ) : 0;
		var olderPages = patchCount > 0 ? BinaryPrimitives.ReadInt32LittleEndian( patchHeader.AsSpan( 4 ) ) : 0;

		// The tables between the header and the page data.
		var tableSize = starpakSize + optStarpakSize + segments * 16L + pages * 12L + pointers * 8L + assets * (long)AssetEntrySize
			+ guidRefs * 8L + relations * 4L + extraSize + extraSize2;
		var tableStart = HeaderSize + patchHeaderSize;
		var tables = _data.Read( tableStart, (int)tableSize );
		var span = tables.AsSpan();

		var offset = 0;
		StarPaks = SplitPaths( span.Slice( offset, starpakSize ) );
		offset += starpakSize;
		OptStarPaks = SplitPaths( span.Slice( offset, optStarpakSize ) );
		offset += optStarpakSize;
		var segmentHeaders = offset;
		offset += segments * 16;
		var pageHeaders = offset;
		offset += pages * 12;
		offset += pointers * 8;
		var assetTable = offset;

		_pageAreaStart = tableStart + tableSize + editSize;
		_pageSizes = new int[pages];
		_pages = new long[pages];
		var pageIsHeader = _isHeaderPage = new bool[pages];
		_headerPages = new byte[pages][];
		var end = _pageAreaStart;
		long ownPages = 0;
		for ( var i = 0; i < pages; i++ )
		{
			var segment = BinaryPrimitives.ReadInt32LittleEndian( span[(pageHeaders + i * 12)..] );
			if ( segment < 0 || segment >= segments )
				throw new InvalidDataException( $"{fileName}: page {i} is in segment {segment} of {segments}." );
			// Segment flags: 1 cpu, 2 temp; neither set means asset headers.
			pageIsHeader[i] = (BinaryPrimitives.ReadUInt32LittleEndian( span[(segmentHeaders + segment * 16)..] ) & 3) == 0;
			_pageSizes[i] = BinaryPrimitives.ReadInt32LittleEndian( span[(pageHeaders + i * 12 + 8)..] );
			_pages[i] = end;
			end += _pageSizes[i];
			if ( i >= olderPages )
				ownPages += _pageSizes[i];
		}
		if ( _pageAreaStart + ownPages != _data.DecompressedSize )
			throw new InvalidDataException( $"{fileName}: page data does not fill the pak ({_pageAreaStart + ownPages} of {_data.DecompressedSize} bytes)." );
		DecompressedSize = end;

		Assets = new Asset[assets];
		for ( var i = 0; i < assets; i++ )
		{
			var a = span[(assetTable + i * AssetEntrySize)..];
			Assets[i] = new Asset(
				BinaryPrimitives.ReadUInt64LittleEndian( a ),
				BinaryPrimitives.ReadUInt32LittleEndian( a[0x4C..] ),
				BinaryPrimitives.ReadInt32LittleEndian( a[0x48..] ),
				new PagePtr( BinaryPrimitives.ReadInt32LittleEndian( a[0x10..] ), BinaryPrimitives.ReadInt32LittleEndian( a[0x14..] ) ),
				new PagePtr( BinaryPrimitives.ReadInt32LittleEndian( a[0x18..] ), BinaryPrimitives.ReadInt32LittleEndian( a[0x1C..] ) ),
				BinaryPrimitives.ReadInt64LittleEndian( a[0x20..] ),
				BinaryPrimitives.ReadInt64LittleEndian( a[0x28..] ),
				BinaryPrimitives.ReadInt32LittleEndian( a[0x44..] ) );
		}

		if ( patchCount == 0 )
			return;

		// A patch pak: open the older paks and run the edit stream over the page layout.
		if ( openFile is null )
			throw new InvalidDataException( $"{fileName}: a patch pak needs the paks it patches." );
		var inputs = new RPakPatch.Input[patchCount + 1];
		inputs[0] = new RPakPatch.Input( fileName, ownPages, ( p, d ) => _data.Read( _pageAreaStart + p, d ) );
		_older = new PakData[patchCount];
		for ( var i = 0; i < patchCount; i++ )
		{
			var number = BinaryPrimitives.ReadUInt16LittleEndian( patchHeader.AsSpan( 8 + 16 * patchCount + 2 * i ) );
			var olderName = PatchFileName( Name, number );
			var older = new PakData( olderName, openFile( olderName ) );
			var compressed = BinaryPrimitives.ReadInt64LittleEndian( patchHeader.AsSpan( 8 + 16 * i ) );
			var decompressed = BinaryPrimitives.ReadInt64LittleEndian( patchHeader.AsSpan( 16 + 16 * i ) );
			if ( older.CompressedSize != compressed || older.DecompressedSize != decompressed )
				throw new InvalidDataException( $"{fileName} patches a different version of {olderName} (sizes {older.CompressedSize}/{older.DecompressedSize}, expected {compressed}/{decompressed})." );
			_older[i] = older;
			inputs[i + 1] = new RPakPatch.Input( olderName, older.DecompressedSize - HeaderSize, ( p, d ) => older.Read( HeaderSize + p, d ) );
		}

		var headers = new (PagePtr, int)[assets];
		for ( var i = 0; i < assets; i++ )
			headers[i] = (Assets[i].Header, Assets[i].HeaderSize);
		var pageStarts = new long[pages];
		for ( var i = 0; i < pages; i++ )
			pageStarts[i] = _pages[i] - _pageAreaStart;
		var edit = _data.Read( tableStart + tableSize, editSize );
		Patch = new RPakPatch( fileName, pageStarts, _pageSizes, pageIsHeader, headers, olderPages, edit, inputs );
	}

	/// <summary>
	/// Reads decompressed bytes at an absolute position (header included). For a patched pak, positions in the page
	/// data are those of <see cref="DecompressedSize"/>'s layout, and the pages come out patched.
	/// </summary>
	public byte[] ReadAt( long position, int length )
	{
		var result = new byte[length];
		ReadAt( position, result );
		return result;
	}

	/// <summary>As above, filling <paramref name="span"/>.</summary>
	public void ReadAt( long position, Span<byte> span )
	{
		if ( Patch is null || position + span.Length <= _pageAreaStart )
		{
			_data.Read( position, span );
			return;
		}
		if ( position < _pageAreaStart )
		{
			var n = (int)(_pageAreaStart - position);
			_data.Read( position, span[..n] );
			span = span[n..];
			position += n;
		}
		Patch.Read( position - _pageAreaStart, span );
	}

	/// <summary>One pak file's decompressed data: its header, then Oodle blocks (or the raw file).</summary>
	private sealed class PakData
	{
		public byte[] Header { get; }
		public OodleBlockReader Oodle { get; }
		public long CompressedSize { get; }
		public long DecompressedSize { get; }
		private readonly ReadBytes _readFile;

		public PakData( string name, ReadBytes readFile )
		{
			_readFile = readFile;
			Header = new byte[HeaderSize];
			readFile( 0, Header );
			if ( !IsSupportedHeader( Header, out var reason ) )
				throw new InvalidDataException( $"{name}: {reason}." );
			var flags = BinaryPrimitives.ReadUInt16LittleEndian( Header.AsSpan( 6 ) );
			CompressedSize = BinaryPrimitives.ReadInt64LittleEndian( Header.AsSpan( 0x18 ) );
			DecompressedSize = BinaryPrimitives.ReadInt64LittleEndian( Header.AsSpan( 0x30 ) );
			if ( (flags & FlagOodle) != 0 )
				Oodle = new OodleBlockReader( readFile, HeaderSize, CompressedSize - HeaderSize, DecompressedSize - HeaderSize );
		}

		public byte[] Read( long position, int length )
		{
			var result = new byte[length];
			Read( position, result );
			return result;
		}

		public void Read( long position, Span<byte> destination )
		{
			if ( Oodle == null )
			{
				_readFile( position, destination );
				return;
			}
			if ( position < HeaderSize )
			{
				var n = (int)Math.Min( destination.Length, HeaderSize - position );
				Header.AsSpan( (int)position, n ).CopyTo( destination );
				destination = destination[n..];
				position += n;
			}
			if ( destination.Length > 0 )
				Oodle.Read( position - HeaderSize, destination );
		}
	}

	private static string[] SplitPaths( ReadOnlySpan<byte> bytes ) =>
		Encoding.UTF8.GetString( bytes ).Split( '\0', StringSplitOptions.RemoveEmptyEntries )
			.Select( p => p.Replace( '\\', '/' ) ).ToArray();

	public static uint FourCC( string text ) => BinaryPrimitives.ReadUInt32LittleEndian( Encoding.ASCII.GetBytes( text ) );

	public int PageCount => _pages.Length;
	public int PageSize( int index ) => _pageSizes[index];

	public byte[] Read( PagePtr pointer, int length )
	{
		Position( pointer, length );
		var result = new byte[length];
		Read( pointer, result );
		return result;
	}

	/// <summary>As above, filling <paramref name="destination"/>.</summary>
	public void Read( PagePtr pointer, Span<byte> destination )
	{
		var position = Position( pointer, destination.Length );
		if ( _isHeaderPage[pointer.Index] )
			HeaderPage( pointer.Index ).AsSpan( pointer.Offset, destination.Length ).CopyTo( destination );
		else
			ReadAt( position, destination );
	}

	private long Position( PagePtr pointer, int length )
	{
		if ( !pointer.IsValid || pointer.Index >= _pages.Length || pointer.Offset + (long)length > _pageSizes[pointer.Index] )
			throw new InvalidDataException( $"{Name}: invalid page read {pointer} + {length}." );
		return _pages[pointer.Index] + pointer.Offset;
	}

	/// <summary>
	/// Runs <paramref name="body"/> for every index with a valid pointer, grouped by the Oodle block it points into so each
	/// is decompressed about once: the groups through <paramref name="parallelFor"/> (count, body) when given, each group's
	/// reads in page order. common.rpak's headers are spread over all its ~96 blocks (1.6 GB decompressed), so reading them
	/// in asset order decompresses blocks many times over.
	/// </summary>
	public void ForEachByBlock( int count, Func<int, PagePtr> pointer, Action<int, Action<int>> parallelFor, Action<int> body )
	{
		var groups = Enumerable.Range( 0, count )
			.Select( i => (Index: i, Pointer: pointer( i )) )
			.Where( x => x.Pointer.IsValid && x.Pointer.Index < _pages.Length )
			.Select( x => (x.Index, x.Pointer, Position: _pages[x.Pointer.Index] + x.Pointer.Offset) )
			.GroupBy( x => BlockOf( x.Pointer ) )
			.Select( g => g.OrderBy( x => x.Position ).Select( x => x.Index ).ToArray() )
			.ToArray();
		void Group( int g )
		{
			foreach ( var i in groups[g] )
				body( i );
		}
		if ( parallelFor is null || groups.Length < 2 )
			for ( var g = 0; g < groups.Length; g++ )
				Group( g );
		else
			parallelFor( groups.Length, Group );
	}

	/// <summary>A number for the Oodle block a pointer points into: what's in the same block is quick to read together. -1 for an invalid one.</summary>
	public long BlockOf( PagePtr pointer )
	{
		if ( !pointer.IsValid || pointer.Index >= _pages.Length )
			return -1;
		var position = _pages[pointer.Index] + pointer.Offset;
		if ( Patch is null || position < _pageAreaStart )
			return (position - HeaderSize) / OodleBlockReader.DefaultBlockSize;
		var (input, within) = Patch.Source( position - _pageAreaStart );
		return input == 0 ? (_pageAreaStart + within - HeaderSize) / OodleBlockReader.DefaultBlockSize
			: ((long)input << 32) + within / OodleBlockReader.DefaultBlockSize;
	}

	public PagePtr ReadPointer( PagePtr pointer, int offset )
	{
		var span = Read( pointer with { Offset = pointer.Offset + offset }, 8 ).AsSpan();
		return new PagePtr( BinaryPrimitives.ReadInt32LittleEndian( span ), BinaryPrimitives.ReadInt32LittleEndian( span[4..] ) );
	}

	public string ReadString( PagePtr pointer, int maxLength = 512 )
	{
		if ( !pointer.IsValid || pointer.Index >= _pages.Length )
			return null;
		var length = (int)Math.Min( maxLength, _pageSizes[pointer.Index] - pointer.Offset );
		var bytes = Read( pointer, length );
		var end = Array.IndexOf( bytes, (byte)0 );
		return Encoding.UTF8.GetString( bytes, 0, end < 0 ? bytes.Length : end );
	}
}
