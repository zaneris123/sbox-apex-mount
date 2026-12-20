using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using ApexMount.Oodle;

namespace ApexMount.Formats;

/// <summary>
/// An Apex Legends streaming file (.starpak / .opt.starpak), read through a seekable stream so the multi gigabyte
/// files are never loaded whole.
/// <para>
/// Layout: magic <c>SRPk</c>, u32 version 1, then <c>0xCB</c> padding up to 0x1000. Data entries follow, each starting
/// on a 4 KiB boundary and packed back to back (entry n + 1 starts where entry n's 4 KiB aligned size ends). The file
/// ends with an index of <c>count</c> (u64 offset, u64 size) pairs sorted by offset, followed by u64 <c>count</c>. The
/// index itself starts right after the last entry, and the sizes are allocated sizes (multiples of 4 KiB), not exact
/// data lengths.
/// </para>
/// <para>
/// An asset's starpak offset is the absolute file offset of its entry; the low 12 bits hold the index of the starpak in
/// the pak's starpak path list and must be masked off (<see cref="DataOffset"/>).
/// </para>
/// <para>
/// A texture entry holds the texture's streamed mips for this file, largest first, each one starting on its own 4 KiB
/// boundary. Each mip is either an independent Oodle stream (Mermaid or Kraken in practice) or stored raw. A raw mip
/// is one whose compressed form would not have been smaller in pages. There is no flag for it in the file:
/// <see cref="ReadSegment"/> tells the two apart from the Oodle stream header, and when it has the stored size it also
/// uses that.
/// </para>
/// <para>
/// For txtr v10 the texture header gives everything needed: u8 at +0x19 is the number of mips in the .starpak and
/// u8 at +0x1A the number in the .opt.starpak (the opt mips are the largest ones), and from +0x20 one u16 per
/// streamed mip, largest first, holding the mip's stored size in pages minus one. Every raw mip seen so far has a
/// stored size equal to its 4 KiB aligned decompressed size.
/// </para>
/// </summary>
public sealed partial class StarPak : IDisposable
{
	public const uint Magic = 0x6B505253; // "SRPk"
	public const int PageSize = 0x1000;

	public readonly record struct Entry( long Offset, long Size );

	public string Path { get; }
	public int Version { get; }
	public long Length { get; }

	/// <summary>The trailing index, sorted by offset.</summary>
	public IReadOnlyList<Entry> Entries => _entries;

	private readonly Entry[] _entries;
	private readonly Stream _stream;
	private readonly object _lock = new();

	private StarPak( string path, Stream stream )
	{
		Path = path;
		_stream = stream;
		Length = stream.Length;

		var head = new byte[8];
		ReadAt( 0, head );
		if ( BinaryPrimitives.ReadUInt32LittleEndian( head ) != Magic )
			throw new InvalidDataException( $"{path}: not a starpak." );
		Version = BinaryPrimitives.ReadInt32LittleEndian( head.AsSpan( 4 ) );
		if ( Version != 1 )
			throw new InvalidDataException( $"{path}: starpak version {Version} is not supported." );

		ReadAt( Length - 8, head );
		var count = BinaryPrimitives.ReadInt64LittleEndian( head );
		var indexStart = Length - 8 - count * 16;
		if ( count < 0 || indexStart < PageSize )
			throw new InvalidDataException( $"{path}: bad starpak index ({count} entries)." );

		var index = new byte[count * 16];
		ReadAt( indexStart, index );
		_entries = new Entry[count];
		for ( var i = 0; i < count; i++ )
		{
			_entries[i] = new Entry( BinaryPrimitives.ReadInt64LittleEndian( index.AsSpan( i * 16 ) ),
				BinaryPrimitives.ReadInt64LittleEndian( index.AsSpan( i * 16 + 8 ) ) );
			if ( i > 0 && _entries[i].Offset < _entries[i - 1].Offset )
				throw new InvalidDataException( $"{path}: starpak index is not sorted." );
		}
	}

	/// <summary>Wraps a seekable stream, which the StarPak then owns.</summary>
	public static StarPak Open( string name, Stream stream ) => new( name, stream );

	public void Dispose() => _stream.Dispose();

	/// <summary>The file offset of an asset's starpak offset (the low 12 bits are the starpak index).</summary>
	public static long DataOffset( long assetStarpakOffset ) => assetStarpakOffset & ~(long)(PageSize - 1);

	/// <summary>The starpak index in the pak's starpak path list.</summary>
	public static int StarpakIndex( long assetStarpakOffset ) => (int)(assetStarpakOffset & (PageSize - 1));

	public static long AlignToPage( long x ) => (x + PageSize - 1) & ~(long)(PageSize - 1);

	/// <summary>Finds the index entry that starts at <paramref name="offset"/> (low 12 bits ignored).</summary>
	public bool TryGetEntry( long offset, out Entry entry )
	{
		offset = DataOffset( offset );
		int lo = 0, hi = _entries.Length - 1;
		while ( lo <= hi )
		{
			var mid = (lo + hi) >>> 1;
			var o = _entries[mid].Offset;
			if ( o == offset ) { entry = _entries[mid]; return true; }
			if ( o < offset ) lo = mid + 1; else hi = mid - 1;
		}
		entry = default;
		return false;
	}

	/// <summary>Reads raw file bytes.</summary>
	public void ReadAt( long position, Span<byte> destination )
	{
		if ( position < 0 || position + destination.Length > Length )
			throw new InvalidDataException( $"{Path}: read of {destination.Length} bytes at {position:X} is outside the file." );
		lock ( _lock )
		{
			_stream.Position = position;
			_stream.ReadExactly( destination );
		}
	}

	public byte[] ReadRaw( long position, int length )
	{
		var buffer = new byte[length];
		ReadAt( position, buffer );
		return buffer;
	}

	/// <summary>
	/// Reads one entry that holds a single stream of <paramref name="decompressedSize"/> bytes (raw or Oodle).
	/// The stored size is taken from the index when the entry is in it.
	/// </summary>
	public byte[] ReadEntry( long offset, long decompressedSize )
	{
		var storedSize = TryGetEntry( offset, out var e ) ? e.Size : -1;
		return ReadSegment( DataOffset( offset ), decompressedSize, storedSize, out _ );
	}

	/// <summary>
	/// Reads an entry made of consecutive 4 KiB aligned segments (a texture's streamed mips, largest first) and returns
	/// them concatenated. <paramref name="storedSizes"/> are the allocated sizes in bytes if known (for textures,
	/// <c>(pages + 1) * 4096</c> from the header), or empty.
	/// </summary>
	public byte[] ReadEntry( long offset, ReadOnlySpan<long> decompressedSizes, ReadOnlySpan<long> storedSizes = default )
	{
		long total = 0;
		foreach ( var s in decompressedSizes )
			total += s;
		if ( total > Array.MaxLength )
			throw new NotSupportedException( $"{Path}: entry too large ({total} bytes)." );

		var result = new byte[total];
		var position = DataOffset( offset );
		long written = 0;
		for ( var i = 0; i < decompressedSizes.Length; i++ )
		{
			var stored = i < storedSizes.Length ? storedSizes[i] : -1;
			var data = ReadSegment( position, decompressedSizes[i], stored, out var used );
			data.CopyTo( result.AsSpan( (int)written ) );
			written += data.Length;
			position += stored > 0 ? stored : AlignToPage( used );
		}
		return result;
	}

	/// <summary>
	/// Reads one raw or Oodle compressed segment at a 4 KiB aligned file position.
	/// <paramref name="storedSize"/> is the space the segment takes in the file if known, else -1.
	/// <paramref name="bytesUsed"/> returns how many file bytes the data took (before 4 KiB padding).
	/// </summary>
	public byte[] ReadSegment( long position, long decompressedSize, long storedSize, out long bytesUsed )
	{
		if ( decompressedSize < 0 || decompressedSize > Array.MaxLength )
			throw new NotSupportedException( $"{Path}: segment too large ({decompressedSize} bytes)." );

		// The largest the data can be is the stored size, else the raw size, else (for Oodle) a little over it.
		var limit = storedSize > 0 ? storedSize : decompressedSize + decompressedSize / 64 + 0x1000;
		limit = Math.Min( limit, Length - position );

		// Check for an Oodle stream by walking its quantum headers; this reads only the headers.
		var compressedLength = GetOodleCompressedLength( position, decompressedSize, limit );
		var rawFits = decompressedSize <= limit && (storedSize <= 0 || AlignToPage( decompressedSize ) == storedSize);

		if ( compressedLength > 0 )
		{
			var compressed = new byte[compressedLength];
			ReadAt( position, compressed );
			try
			{
				var memory = DecompressStream( compressed, decompressedSize );
				bytesUsed = compressedLength;
				return memory;
			}
			catch ( Exception e ) when ( rawFits && e is not NotSupportedException )
			{
				// The bytes looked like an Oodle header but are raw data that happens to start the same way.
			}
		}

		if ( !rawFits )
			throw new InvalidDataException( $"{Path}: segment at {position:X} is neither a valid Oodle stream of {decompressedSize} bytes nor raw data." );

		bytesUsed = decompressedSize;
		return ReadRaw( position, (int)decompressedSize );
	}

	private static byte[] DecompressStream( byte[] compressed, long decompressedSize )
	{
		// OodleDecoder.BlockSize (16 MiB windows, for rpaks) only matters past 16 MiB. The largest streamed texture mip
		// in the shipped files is 4096x4096 at one byte per pixel, exactly 16 MiB, so it does not come into play.
		var memory = OodleDecoder.Decompress( compressed, 0, 0, compressed.Length, decompressedSize );
		if ( memory.Length == decompressedSize )
			return memory;
		var data = new byte[decompressedSize];
		Array.Copy( memory, data, decompressedSize );
		return data;
	}

	/// <summary>
	/// Whether the bytes at <paramref name="position"/> start an Oodle stream that produces exactly
	/// <paramref name="decompressedSize"/> bytes within <paramref name="limit"/> file bytes, and if so its length.
	/// Returns -1 when they do not.
	/// </summary>
	public long GetOodleCompressedLength( long position, long decompressedSize, long limit )
	{
		var hdr = new byte[8];
		long src = 0, dst = 0;
		var uncompressed = false;
		var useChecksums = false;
		var decoderType = 0;
		if ( decompressedSize <= 0 )
			return -1;
		while ( dst < decompressedSize )
		{
			if ( src + 8 > limit )
			{
				// Near the end: the remaining headers are short, so read what there is.
				if ( src >= limit ) return -1;
				Array.Clear( hdr );
				ReadAt( position + src, hdr.AsSpan( 0, (int)(limit - src) ) );
			}
			else
				ReadAt( position + src, hdr );

			var h = 0;
			if ( (dst & 0x3FFFF) == 0 )
			{
				// Stream header, as in ooz's Kraken_ParseHeader.
				if ( (hdr[0] & 0xF) != 0xC || ((hdr[0] >> 4) & 3) != 0 )
					return -1;
				var type = hdr[1] & 0x7F;
				if ( type != 5 && type != 6 && type != 10 && type != 11 && type != 12 )
					return -1;
				if ( dst != 0 && type != decoderType )
					return -1;
				decoderType = type;
				uncompressed = ((hdr[0] >> 6) & 1) != 0;
				useChecksums = (hdr[1] >> 7) != 0;
				h = 2;
			}

			var isKraken = decoderType == 6 || decoderType == 10 || decoderType == 12;
			var step = Math.Min( isKraken ? 0x40000 : 0x4000, decompressedSize - dst );
			if ( uncompressed )
			{
				src += h + step;
			}
			else
			{
				if ( src + h + 3 > limit )
					return -1;
				var v = (uint)((hdr[h] << 16) | (hdr[h + 1] << 8) | hdr[h + 2]);
				var size = v & 0x3FFFF;
				if ( size != 0x3ffff )
				{
					if ( size + 1 > step )
						return -1;
					src += h + (useChecksums ? 6 : 3) + size + 1;
				}
				else if ( (v >> 18) == 1 )
					src += h + 4; // memset quantum
				else
					return -1;
			}
			dst += step;
			if ( src > limit )
				return -1;
		}
		return src;
	}
}
