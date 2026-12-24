// Oodle Leviathan decompressor, ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.
// This port keeps ooz's structure and names so it can be checked against kraken.cpp line by line.
// Leviathan (decoder type 12) is what Apex Legends RPaks use; Kraken (6) and Mermaid (10) are used in its starpaks.

using System;
using System.Buffers.Binary;
using System.Numerics;

namespace ApexMount.Oodle;

/// <summary>Reads a file's bytes at a position, filling the destination.</summary>
public delegate void ReadBytes( long position, Span<byte> destination );

/// <summary>
/// Decompresses an Oodle Leviathan, Kraken or Mermaid stream. All buffers live in one array so that ooz's pointer arithmetic
/// becomes index arithmetic: the output, then scratch, then the input. A decoder is reused, buffers and all, once it's done:
/// a map decompresses gigabytes of textures, and new buffers for each kept the process's memory far above what's in use.
/// </summary>
public sealed partial class OodleDecoder
{
	private const int ScratchSize = 0x6C000;
	private const int Pad = 64;
	private const int LzTableSize = 376; // sizeof(LeviathanLzTable) in ooz on x64, kept so the scratch limits match.

	/// <summary>Optional diagnostics sink.</summary>
	public static Action<string> Trace;

	/// <summary>Size of the independently compressed blocks the stream is made of, or 0 for one continuous stream.</summary>
	public static int BlockSize = 0x1000000;

	/// <summary>The array being worked in: <see cref="buffer"/>, or one that a caller keeps its output in.</summary>
	private byte[] m = [];
	private byte[] buffer = [];
	private int scratchBase, scratchEnd;
	private readonly int[] offsStream = new int[0x20000];
	private readonly int[] lenStream = new int[0x20000];

	/// <summary>Not a ConcurrentBag: its ThreadLocal crashes the editor when threads end after a hotload.</summary>
	private static readonly Stack<OodleDecoder> Idle = [];

	private OodleDecoder()
	{
	}

	/// <summary>Frees the buffers kept for reuse. Call when a big load is done; decoders in use aren't affected.</summary>
	public static void ReleaseIdle()
	{
		lock ( Idle )
			Idle.Clear();
	}

	/// <summary>
	/// Decompresses the <paramref name="srcLength"/> bytes <paramref name="read"/> gives at <paramref name="srcPosition"/>,
	/// filling <paramref name="destination"/>. Thread-safe.
	/// </summary>
	public static void Decompress( ReadBytes read, long srcPosition, int srcLength, Span<byte> destination )
	{
		if ( (long)destination.Length + Pad + ScratchSize + Pad + srcLength + Pad + 32 > Array.MaxLength )
			throw new NotSupportedException( $"Oodle stream too large ({destination.Length} bytes)." );

		var decoder = Take();
		try
		{
			decoder.Run( read, srcPosition, srcLength, destination );
		}
		finally
		{
			decoder.PutBack();
		}
	}

	private static OodleDecoder Take()
	{
		lock ( Idle )
			if ( Idle.TryPop( out var decoder ) )
				return decoder;
		return new OodleDecoder();
	}

	private void PutBack()
	{
		m = [];
		lock ( Idle )
			Idle.Push( this );
	}

	/// <summary>The size of the pieces a stream is made of, decompressed; each but the last is this long.</summary>
	public const int PieceSize = 0x40000;

	/// <summary>The most a piece can take compressed: as it is, after its headers.</summary>
	private const int MaxCompressedPiece = PieceSize + 8;

	/// <summary>The array <see cref="DecompressPiece"/> needs for a block of <paramref name="length"/> bytes: the block, then scratch and input.</summary>
	public static int BufferSize( int length ) => Align16( Align16( length + Pad ) + ScratchSize + Pad ) + MaxCompressedPiece + Pad;

	/// <summary>
	/// Decompresses the next piece of a block in the array that keeps the block (of <see cref="BufferSize"/>), and returns its
	/// length. The pieces before it have to be there. Thread-safe for different blocks.
	/// </summary>
	/// <param name="srcStart">Where the piece starts in what <paramref name="read"/> reads, and <paramref name="srcEnd"/> ends.</param>
	/// <param name="blockSrcEnd">Where the block's last piece ends.</param>
	/// <param name="length">The block's length, decompressed.</param>
	/// <param name="done">How much of the block is decompressed already: a multiple of <see cref="PieceSize"/>.</param>
	public static int DecompressPiece( ReadBytes read, long srcStart, long srcEnd, long blockSrcEnd, byte[] block, int length, int done )
	{
		var srcLength = (int)(srcEnd - srcStart);
		if ( srcLength > MaxCompressedPiece )
			throw new InvalidOperationException( $"Oodle: a piece of {srcLength} bytes." );
		var decoder = Take();
		try
		{
			decoder.m = block;
			var src = decoder.SetScratch( length );
			// What follows the piece is read with it, as the decoder may look past its end.
			var readLength = (int)Math.Min( blockSrcEnd - srcStart, srcLength + Pad );
			read( srcStart, block.AsSpan( src, readLength ) );
			block.AsSpan( src + readLength, srcLength + Pad - readLength ).Clear();

			var header = new Header();
			if ( !decoder.DecodeStep( ref header, 0, done, length - done, src, srcLength, out var srcUsed, out var dstUsed ) || srcUsed != srcLength )
				throw new InvalidOperationException( $"Oodle: could not decompress the piece at {srcStart}." );
			return dstUsed;
		}
		finally
		{
			decoder.PutBack();
		}
	}

	/// <summary>Puts the scratch space after an output of this length, and returns where the input goes after it.</summary>
	private int SetScratch( int dstLength )
	{
		scratchBase = Align16( dstLength + Pad );
		scratchEnd = scratchBase + ScratchSize;
		return Align16( scratchEnd + Pad );
	}

	private void Run( ReadBytes read, long srcPosition, int srcLength, Span<byte> destination )
	{
		var dstLength = destination.Length;
		var srcBase = SetScratch( dstLength );
		var length = srcBase + srcLength + Pad;
		if ( buffer.Length < length )
			buffer = new byte[length];
		m = buffer;
		// The decoder may look a little past the input's end, which has to read as zeros whatever was decoded here before.
		m.AsSpan( srcBase + srcLength, Pad ).Clear();
		read( srcPosition, m.AsSpan( srcBase, srcLength ) );

		var written = DecompressAll( srcBase, srcLength, 0, dstLength );
		if ( written != dstLength )
			throw new InvalidOperationException( $"Oodle: decompressed {written} of {dstLength} bytes." );
		m.AsSpan( 0, dstLength ).CopyTo( destination );
	}

	private static int Align16( int x ) => (x + 15) & ~15;

	// ---------------------------------------------------------------- memory helpers

	// The loops that run for every few bytes keep the array in a local and use the static ones: read through the field, the
	// array is loaded and checked again at every access.
	private uint U16( int p ) => U16( m, p );
	private uint U32( int p ) => U32( m, p );
	private uint U32BE( int p ) => U32BE( m, p );

	private static uint U16( byte[] m, int p ) => BinaryPrimitives.ReadUInt16LittleEndian( m.AsSpan( p, 2 ) );
	private static uint U32( byte[] m, int p ) => BinaryPrimitives.ReadUInt32LittleEndian( m.AsSpan( p, 4 ) );
	private static uint U32BE( byte[] m, int p ) => BinaryPrimitives.ReadUInt32BigEndian( m.AsSpan( p, 4 ) );
	private static ulong U64( byte[] m, int p ) => BinaryPrimitives.ReadUInt64LittleEndian( m.AsSpan( p, 8 ) );
	private static ulong U64BE( byte[] m, int p ) => BinaryPrimitives.ReadUInt64BigEndian( m.AsSpan( p, 8 ) );
	private static void W64( byte[] m, int p, ulong v ) => BinaryPrimitives.WriteUInt64LittleEndian( m.AsSpan( p, 8 ), v );

	/// <summary>COPY_64: an 8 byte load followed by an 8 byte store, so overlapping copies behave as in ooz.</summary>
	private static void Copy64( byte[] m, int d, int s ) => W64( m, d, U64( m, s ) );

	/// <summary>COPY_64_ADD: bytewise d = s + t over 8 bytes, both loaded before the store.</summary>
	private static void Copy64Add( byte[] m, int d, int s, int t ) => W64( m, d, AddBytes( U64( m, s ), U64( m, t ) ) );

	private static ulong AddBytes( ulong a, ulong b )
	{
		const ulong H = 0x8080808080808080UL;
		return ((a & ~H) + (b & ~H)) ^ ((a ^ b) & H);
	}

	private void Memmove( int d, int s, int n ) => Buffer.BlockCopy( m, s, m, d, n );
	private void Memset( int d, byte v, int n ) => m.AsSpan( d, n ).Fill( v );

	private static uint Bsr( uint x ) => (uint)(31 - BitOperations.LeadingZeroCount( x ));
	private static uint Bsf( uint x ) => (uint)BitOperations.TrailingZeroCount( x );
	private static int CountLeadingZeros( uint x ) => BitOperations.LeadingZeroCount( x );

	// ---------------------------------------------------------------- bit readers

	private struct BitReader
	{
		public int P, PEnd;
		public uint Bits;
		public int BitPos;
	}

	private void Refill( ref BitReader b )
	{
		while ( b.BitPos > 0 )
		{
			b.Bits |= (uint)(b.P < b.PEnd ? m[b.P] : 0) << b.BitPos;
			b.BitPos -= 8;
			b.P++;
		}
	}

	private void RefillBackwards( ref BitReader b )
	{
		while ( b.BitPos > 0 )
		{
			b.P--;
			b.Bits |= (uint)(b.P >= b.PEnd ? m[b.P] : 0) << b.BitPos;
			b.BitPos -= 8;
		}
	}

	private int ReadBit( ref BitReader b )
	{
		Refill( ref b );
		return ReadBitNoRefill( ref b );
	}

	private static int ReadBitNoRefill( ref BitReader b )
	{
		var r = (int)(b.Bits >> 31);
		b.Bits <<= 1;
		b.BitPos += 1;
		return r;
	}

	private static int ReadBitsNoRefill( ref BitReader b, int n )
	{
		var r = (int)(b.Bits >> (32 - n));
		b.Bits <<= n;
		b.BitPos += n;
		return r;
	}

	private static int ReadBitsNoRefillZero( ref BitReader b, int n )
	{
		var r = (int)(b.Bits >> 1 >> (31 - n));
		b.Bits <<= n;
		b.BitPos += n;
		return r;
	}

	private uint ReadMoreThan24Bits( ref BitReader b, int n )
	{
		uint rv;
		if ( n <= 24 )
		{
			rv = (uint)ReadBitsNoRefillZero( ref b, n );
		}
		else
		{
			rv = (uint)ReadBitsNoRefill( ref b, 24 ) << (n - 24);
			Refill( ref b );
			rv += (uint)ReadBitsNoRefill( ref b, n - 24 );
		}
		Refill( ref b );
		return rv;
	}

	private uint ReadMoreThan24BitsB( ref BitReader b, int n )
	{
		uint rv;
		if ( n <= 24 )
		{
			rv = (uint)ReadBitsNoRefillZero( ref b, n );
		}
		else
		{
			rv = (uint)ReadBitsNoRefill( ref b, 24 ) << (n - 24);
			RefillBackwards( ref b );
			rv += (uint)ReadBitsNoRefill( ref b, n - 24 );
		}
		RefillBackwards( ref b );
		return rv;
	}

	private uint ReadDistance( ref BitReader b, uint v, bool backwards )
	{
		uint w, msk, n, rv;
		if ( v < 0xF0 )
		{
			n = (v >> 4) + 4;
			w = BitOperations.RotateLeft( b.Bits | 1, (int)n );
			b.BitPos += (int)n;
			msk = (2u << (int)n) - 1;
			b.Bits = w & ~msk;
			rv = ((w & msk) << 4) + (v & 0xF) - 248;
		}
		else
		{
			n = v - 0xF0 + 4;
			w = BitOperations.RotateLeft( b.Bits | 1, (int)n );
			b.BitPos += (int)n;
			msk = (2u << (int)n) - 1;
			b.Bits = w & ~msk;
			rv = 8322816 + ((w & msk) << 12);
			if ( backwards ) RefillBackwards( ref b ); else Refill( ref b );
			rv += b.Bits >> 20;
			b.BitPos += 12;
			b.Bits <<= 12;
		}
		if ( backwards ) RefillBackwards( ref b ); else Refill( ref b );
		return rv;
	}

	private bool ReadLength( ref BitReader b, out uint v, bool backwards )
	{
		v = 0;
		var n = CountLeadingZeros( b.Bits );
		if ( n > 12 )
			return false;
		b.BitPos += n;
		b.Bits <<= n;
		if ( backwards ) RefillBackwards( ref b ); else Refill( ref b );
		n += 7;
		b.BitPos += n;
		v = (b.Bits >> (32 - n)) - 64;
		b.Bits <<= n;
		if ( backwards ) RefillBackwards( ref b ); else Refill( ref b );
		return true;
	}

	// ---------------------------------------------------------------- stream headers

	private struct Header
	{
		public int DecoderType;
		public bool RestartDecoder, Uncompressed, UseChecksums;
	}

	private struct QuantumHeader
	{
		public uint CompressedSize, Checksum, WholeMatchDistance;
		public byte Flag1, Flag2;
	}

	private int ParseHeader( ref Header hdr, int p )
	{
		int b = m[p];
		if ( (b & 0xF) == 0xC )
		{
			if ( ((b >> 4) & 3) != 0 ) return -1;
			hdr.RestartDecoder = ((b >> 7) & 1) != 0;
			hdr.Uncompressed = ((b >> 6) & 1) != 0;
			b = m[p + 1];
			hdr.DecoderType = b & 0x7F;
			hdr.UseChecksums = (b >> 7) != 0;
			if ( hdr.DecoderType != 6 && hdr.DecoderType != 10 && hdr.DecoderType != 5 && hdr.DecoderType != 11 && hdr.DecoderType != 12 )
				return -1;
			return p + 2;
		}
		return -1;
	}

	private int ParseQuantumHeader( ref QuantumHeader hdr, int p, bool useChecksum )
	{
		var v = (uint)((m[p] << 16) | (m[p + 1] << 8) | m[p + 2]);
		var size = v & 0x3FFFF;
		if ( size != 0x3ffff )
		{
			hdr.CompressedSize = size + 1;
			hdr.Flag1 = (byte)((v >> 18) & 1);
			hdr.Flag2 = (byte)((v >> 19) & 1);
			if ( useChecksum )
			{
				hdr.Checksum = (uint)((m[p + 3] << 16) | (m[p + 4] << 8) | m[p + 5]);
				return p + 6;
			}
			return p + 3;
		}
		v >>= 18;
		if ( v == 1 )
		{
			// memset
			hdr.Checksum = m[p + 3];
			hdr.CompressedSize = 0;
			hdr.WholeMatchDistance = 0;
			return p + 4;
		}
		return -1;
	}

	// ---------------------------------------------------------------- top level

	private int DecompressAll( int src, int srcLen, int dst, int dstLen )
	{
		var hdr = new Header();
		var offset = 0;
		while ( dstLen != 0 )
		{
			// Apex compresses its paks as independent blocks: every BlockSize bytes the window starts over.
			var blockStart = BlockSize > 0 ? offset - offset % BlockSize : 0;
			var blockLeft = BlockSize > 0 ? Math.Min( dstLen, BlockSize - (offset - blockStart) ) : dstLen;
			if ( !DecodeStep( ref hdr, dst + blockStart, offset - blockStart, blockLeft, src, srcLen, out var srcUsed, out var dstUsed ) )
			{
				Trace?.Invoke( $"DecodeStep failed at dst offset {offset:X}, decoder {hdr.DecoderType}" );
				return -1;
			}
			if ( srcUsed == 0 )
				return -1;
			src += srcUsed;
			srcLen -= srcUsed;
			dstLen -= dstUsed;
			offset += dstUsed;
		}
		if ( srcLen != 0 )
			return -1;
		return offset;
	}

	private bool DecodeStep( ref Header hdr, int dstStart, int offset, int dstBytesLeftIn, int src, int srcBytesLeft, out int srcUsed, out int dstUsed )
	{
		var srcIn = src;
		var srcEnd = src + srcBytesLeft;
		var qhdr = new QuantumHeader();
		srcUsed = dstUsed = 0;

		if ( (offset & 0x3FFFF) == 0 )
		{
			src = ParseHeader( ref hdr, src );
			if ( src < 0 )
				return false;
		}

		var isKrakenDecoder = hdr.DecoderType == 6 || hdr.DecoderType == 10 || hdr.DecoderType == 12;
		var dstBytesLeft = Math.Min( isKrakenDecoder ? 0x40000 : 0x4000, dstBytesLeftIn );

		if ( hdr.Uncompressed )
		{
			if ( srcEnd - src < dstBytesLeft )
				return true;
			Memmove( dstStart + offset, src, dstBytesLeft );
			srcUsed = (src - srcIn) + dstBytesLeft;
			dstUsed = dstBytesLeft;
			return true;
		}

		if ( !isKrakenDecoder )
			throw new NotSupportedException( $"Oodle decoder type {hdr.DecoderType} is not supported (only Leviathan, Kraken and Mermaid)." );

		src = ParseQuantumHeader( ref qhdr, src, hdr.UseChecksums );
		if ( src < 0 || src > srcEnd )
			return false;

		if ( (uint)(srcEnd - src) < qhdr.CompressedSize )
			return true;

		if ( qhdr.CompressedSize > (uint)dstBytesLeft )
			return false;

		if ( qhdr.CompressedSize == 0 )
		{
			if ( qhdr.WholeMatchDistance != 0 )
			{
				if ( qhdr.WholeMatchDistance > (uint)offset )
					return false;
				CopyWholeMatch( dstStart + offset, (int)qhdr.WholeMatchDistance, dstBytesLeft );
			}
			else
			{
				Memset( dstStart + offset, (byte)qhdr.Checksum, dstBytesLeft );
			}
			srcUsed = src - srcIn;
			dstUsed = dstBytesLeft;
			return true;
		}

		// ooz does not implement the checksum either; it is skipped.

		if ( qhdr.CompressedSize == dstBytesLeft )
		{
			Memmove( dstStart + offset, src, dstBytesLeft );
			srcUsed = (src - srcIn) + dstBytesLeft;
			dstUsed = dstBytesLeft;
			return true;
		}

		int n;
		if ( hdr.DecoderType == 12 )
			n = Leviathan_DecodeQuantum( dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + (int)qhdr.CompressedSize, scratchBase, scratchEnd );
		else if ( hdr.DecoderType == 6 )
			n = Kraken_DecodeQuantum( dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + (int)qhdr.CompressedSize, scratchBase, scratchEnd );
		else if ( hdr.DecoderType == 10 )
			n = Mermaid_DecodeQuantum( dstStart + offset, dstStart + offset + dstBytesLeft, dstStart, src, src + (int)qhdr.CompressedSize, scratchBase, scratchEnd );
		else
			throw new NotSupportedException( $"Oodle decoder type {hdr.DecoderType} is not supported (only Leviathan, Kraken and Mermaid)." );

		if ( n != qhdr.CompressedSize )
			return false;

		srcUsed = (src - srcIn) + n;
		dstUsed = dstBytesLeft;
		return true;
	}

	private void CopyWholeMatch( int dst, int offset, int length )
	{
		var i = 0;
		var src = dst - offset;
		if ( offset >= 8 )
		{
			for ( ; i + 8 <= length; i += 8 )
				Copy64( m, dst + i, src + i );
		}
		for ( ; i < length; i++ )
			m[dst + i] = m[src + i];
	}
}
