// Oodle Kraken LZ stage (decoder type 6), ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.
// Apex Legends uses Kraken for many texture mips in its .starpak files and for mesh data.

using System;

namespace ApexMount.Oodle;

public sealed partial class OodleDecoder
{
	private const int KrakenLzTableSize = 64; // sizeof(KrakenLzTable) in ooz on x64, kept so the scratch limits match.

	/// <summary>ooz's KrakenLzTable. Byte pointers are indexes into <see cref="m"/>; the int streams are <see cref="offsStream"/> and <see cref="lenStream"/>.</summary>
	private sealed class KrakenLzTable
	{
		public int CmdStream;
		public int CmdStreamSize;
		public int OffsStreamSize;
		public int LitStream;
		public int LitStreamSize;
		public int LenStreamSize;
	}

	private readonly KrakenLzTable krakenLzTable = new();

	private bool Kraken_ReadLzTable( int mode, int src, int srcEnd, int dst, int dstSize, int offset, int scratch, int scratchEnd, KrakenLzTable lztable )
	{
		int o, decodeCount, n;
		int packedOffsStream, packedLenStream;

		if ( mode > 1 )
			return false;

		if ( srcEnd - src < 13 )
			return false;

		if ( offset == 0 )
		{
			Copy64( m, dst, src );
			dst += 8;
			src += 8;
		}

		if ( (m[src] & 0x80) != 0 )
		{
			var flag = m[src++];
			if ( (flag & 0xc0) != 0x80 )
				return false; // reserved flag set

			return false; // excess bytes not supported
		}

		// Disable no copy optimization if source and dest overlap
		var forceCopy = dst <= srcEnd && src <= dst + dstSize;

		// Decode lit stream, bounded by dst_size
		o = scratch;
		n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), forceCopy, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		lztable.LitStream = o;
		lztable.LitStreamSize = decodeCount;
		scratch += decodeCount;

		// Decode command stream, bounded by dst_size
		o = scratch;
		n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), forceCopy, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		lztable.CmdStream = o;
		lztable.CmdStreamSize = decodeCount;
		scratch += decodeCount;

		// Check if to decode the multistuff crap
		if ( srcEnd - src < 3 )
			return false;

		var offsScaling = 0;
		var packedOffsStreamExtra = -1;

		if ( (m[src] & 0x80) != 0 )
		{
			// uses the mode where distances are coded with 2 tables
			offsScaling = m[src] - 127;
			src++;

			packedOffsStream = scratch;
			n = DecodeBytes( ref packedOffsStream, src, srcEnd, out lztable.OffsStreamSize,
				Math.Min( scratchEnd - scratch, lztable.CmdStreamSize ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += lztable.OffsStreamSize;

			if ( offsScaling != 1 )
			{
				packedOffsStreamExtra = scratch;
				n = DecodeBytes( ref packedOffsStreamExtra, src, srcEnd, out decodeCount,
					Math.Min( scratchEnd - scratch, lztable.OffsStreamSize ), false, scratch, scratchEnd );
				if ( n < 0 || decodeCount != lztable.OffsStreamSize )
					return false;
				src += n;
				scratch += decodeCount;
			}
		}
		else
		{
			// Decode packed offset stream, it's bounded by the command length.
			packedOffsStream = scratch;
			n = DecodeBytes( ref packedOffsStream, src, srcEnd, out lztable.OffsStreamSize,
				Math.Min( scratchEnd - scratch, lztable.CmdStreamSize ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += lztable.OffsStreamSize;
		}

		// Decode packed litlen stream. It's bounded by 1/4 of dst_size.
		packedLenStream = scratch;
		n = DecodeBytes( ref packedLenStream, src, srcEnd, out lztable.LenStreamSize,
			Math.Min( scratchEnd - scratch, dstSize >> 2 ), false, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		scratch += lztable.LenStreamSize;

		// Reserve memory for final dist stream and len stream (kept in separate int arrays here).
		scratch = Align16( scratch );
		scratch += lztable.OffsStreamSize * 4;
		scratch = Align16( scratch );
		scratch += lztable.LenStreamSize * 4;

		if ( scratch + 64 > scratchEnd )
			return false;

		// ooz cannot overflow these: offs <= cmd stream <= 128k, lens <= 32k. Checked anyway since the arrays are fixed.
		if ( lztable.OffsStreamSize > offsStream.Length || lztable.LenStreamSize > lenStream.Length )
			return false;

		return UnpackOffsets( src, srcEnd, packedOffsStream, packedOffsStreamExtra, lztable.OffsStreamSize, offsScaling,
			packedLenStream, lztable.LenStreamSize, offsStream, lenStream, false );
	}

	/// <summary>
	/// Kraken_ProcessLzRuns_Type0 (sub literals, <paramref name="sub"/> = true) and Kraken_ProcessLzRuns_Type1 (raw literals).
	/// The two functions in ooz are identical apart from the literal copies, so they share this body.
	/// </summary>
	private bool Kraken_ProcessLzRuns_Type( bool sub, KrakenLzTable lzt, int dst, int dstEnd, int dstStart )
	{
		var m = this.m;
		int[] offsStream = this.offsStream, lenStream = this.lenStream;
		var cmdStream = lzt.CmdStream;
		var cmdStreamEnd = cmdStream + lzt.CmdStreamSize;
		var lenPos = 0;
		var lenEnd = lzt.LenStreamSize;
		var litStream = lzt.LitStream;
		var litStreamEnd = lzt.LitStream + lzt.LitStreamSize;
		var offsPos = 0;
		var offsEnd = lzt.OffsStreamSize;
		int copyfrom;
		uint finalLen;
		int offset;
		Span<int> recentOffs = stackalloc int[7];
		recentOffs.Clear();
		int lastOffset;

		recentOffs[3] = -8;
		recentOffs[4] = -8;
		recentOffs[5] = -8;
		lastOffset = -8;

		while ( cmdStream < cmdStreamEnd )
		{
			uint f = m[cmdStream++];
			var litlen = f & 3;
			var offsIndex = (int)(f >> 6);
			var matchlen = (f >> 2) & 0xF;

			// ooz reads *len_stream and *offs_stream unconditionally, even at the end of the stream.
			var nextLongLength = (uint)At( lenStream, lenPos );
			if ( litlen == 3 )
			{
				if ( lenPos >= lenEnd )
					return false; // not checked by ooz: len stream exhausted
				lenPos++;
				litlen = nextLongLength;
			}
			recentOffs[6] = At( offsStream, offsPos );

			// ooz does not check these; they keep a bad stream inside the quantum and the literal stream.
			if ( litlen > (uint)(dstEnd - dst) || litlen > (uint)(litStreamEnd - litStream) )
				return false;

			if ( sub )
				Copy64Add( m, dst, litStream, dst + lastOffset );
			else
				Copy64( m, dst, litStream );
			if ( litlen > 8 )
			{
				if ( sub )
					Copy64Add( m, dst + 8, litStream + 8, dst + lastOffset + 8 );
				else
					Copy64( m, dst + 8, litStream + 8 );
				if ( litlen > 16 )
				{
					if ( sub )
						Copy64Add( m, dst + 16, litStream + 16, dst + lastOffset + 16 );
					else
						Copy64( m, dst + 16, litStream + 16 );
					if ( litlen > 24 )
					{
						do
						{
							if ( sub )
								Copy64Add( m, dst + 24, litStream + 24, dst + lastOffset + 24 );
							else
								Copy64( m, dst + 24, litStream + 24 );
							litlen -= 8;
							dst += 8;
							litStream += 8;
						} while ( litlen > 24 );
					}
				}
			}
			dst += (int)litlen;
			litStream += (int)litlen;

			offset = recentOffs[offsIndex + 3];
			recentOffs[offsIndex + 3] = recentOffs[offsIndex + 2];
			recentOffs[offsIndex + 2] = recentOffs[offsIndex + 1];
			recentOffs[offsIndex + 1] = recentOffs[offsIndex + 0];
			recentOffs[3] = offset;
			lastOffset = offset;

			offsPos += ((offsIndex + 1) & 4) >> 2;

			if ( (ulong)(long)offset < (ulong)(long)(dstStart - dst) )
				return false; // offset out of bounds

			copyfrom = dst + offset;
			if ( matchlen != 15 )
			{
				if ( matchlen + 2 > (uint)(dstEnd - dst) )
					return false; // not checked by ooz: match runs past the quantum
				Copy64( m, dst, copyfrom );
				Copy64( m, dst + 8, copyfrom + 8 );
				dst += (int)matchlen + 2;
			}
			else
			{
				if ( lenPos >= lenEnd )
					return false; // not checked by ooz: len stream exhausted
				matchlen = 14 + (uint)lenStream[lenPos++]; // why is the value not 16 here, the above case copies up to 16 bytes.
				if ( (ulong)matchlen > (ulong)(long)(dstEnd - dst) )
					return false; // copy length out of bounds
				Copy64( m, dst, copyfrom );
				Copy64( m, dst + 8, copyfrom + 8 );
				Copy64( m, dst + 16, copyfrom + 16 );
				do
				{
					Copy64( m, dst + 24, copyfrom + 24 );
					matchlen -= 8;
					dst += 8;
					copyfrom += 8;
				} while ( matchlen > 24 );
				dst += (int)matchlen;
			}
		}

		// check for incorrect input
		if ( offsPos != offsEnd || lenPos != lenEnd )
			return false;

		finalLen = (uint)(dstEnd - dst);
		if ( finalLen != (uint)(litStreamEnd - litStream) )
			return false;

		if ( sub )
		{
			if ( finalLen >= 8 )
			{
				do
				{
					Copy64Add( m, dst, litStream, dst + lastOffset );
					dst += 8; litStream += 8; finalLen -= 8;
				} while ( finalLen >= 8 );
			}
			if ( finalLen > 0 )
			{
				do
				{
					m[dst] = (byte)(m[litStream++] + m[dst + lastOffset]);
					dst++;
				} while ( --finalLen != 0 );
			}
		}
		else
		{
			if ( finalLen >= 64 )
			{
				do
				{
					Buffer.BlockCopy( m, litStream, m, dst, 64 ); // COPY_64_BYTES
					dst += 64; litStream += 64; finalLen -= 64;
				} while ( finalLen >= 64 );
			}
			if ( finalLen >= 8 )
			{
				do
				{
					Copy64( m, dst, litStream );
					dst += 8; litStream += 8; finalLen -= 8;
				} while ( finalLen >= 8 );
			}
			if ( finalLen > 0 )
			{
				do
				{
					m[dst++] = m[litStream++];
				} while ( --finalLen != 0 );
			}
		}
		return true;
	}

	private bool Kraken_ProcessLzRuns_Type0( KrakenLzTable lzt, int dst, int dstEnd, int dstStart )
		=> Kraken_ProcessLzRuns_Type( true, lzt, dst, dstEnd, dstStart );

	private bool Kraken_ProcessLzRuns_Type1( KrakenLzTable lzt, int dst, int dstEnd, int dstStart )
		=> Kraken_ProcessLzRuns_Type( false, lzt, dst, dstEnd, dstStart );

	private bool Kraken_ProcessLzRuns( int mode, int dst, int dstSize, int offset, KrakenLzTable lztable )
	{
		var dstEnd = dst + dstSize;

		if ( mode == 1 )
			return Kraken_ProcessLzRuns_Type1( lztable, dst + (offset == 0 ? 8 : 0), dstEnd, dst - offset );

		if ( mode == 0 )
			return Kraken_ProcessLzRuns_Type0( lztable, dst + (offset == 0 ? 8 : 0), dstEnd, dst - offset );

		return false;
	}

	// Decode one 256kb big quantum block. It's divided into two 128k blocks
	// internally that are compressed separately but with a shared history.
	private int Kraken_DecodeQuantum( int dst, int dstEnd, int dstStart, int src, int srcEnd, int scratch, int scratchEnd )
	{
		var srcIn = src;
		int mode, chunkhdr, dstCount, srcUsed;

		while ( dstEnd - dst != 0 )
		{
			dstCount = dstEnd - dst;
			if ( dstCount > 0x20000 ) dstCount = 0x20000;
			if ( srcEnd - src < 4 )
				return -1;
			chunkhdr = m[src + 2] | m[src + 1] << 8 | m[src] << 16;
			if ( (chunkhdr & 0x800000) == 0 )
			{
				// Stored as entropy without any match copying.
				var o = dst;
				srcUsed = DecodeBytes( ref o, src, srcEnd, out var writtenBytes, dstCount, false, scratch, scratchEnd );
				if ( srcUsed < 0 || writtenBytes != dstCount )
					return -1;
				// ooz leaves a stored block in place when output may point at it; copy it to dst here.
				if ( o != dst )
					Memmove( dst, o, dstCount );
			}
			else
			{
				src += 3;
				srcUsed = chunkhdr & 0x7FFFF;
				mode = (chunkhdr >> 19) & 0xF;
				if ( srcEnd - src < srcUsed )
					return -1;
				if ( srcUsed < dstCount )
				{
					var scratchUsage = Math.Min( Math.Min( 3 * dstCount + 32 + 0xd000, 0x6C000 ), scratchEnd - scratch );
					if ( scratchUsage < KrakenLzTableSize )
						return -1;
					if ( !Kraken_ReadLzTable( mode, src, src + srcUsed, dst, dstCount, dst - dstStart,
						scratch + KrakenLzTableSize, scratch + scratchUsage, krakenLzTable ) )
					{
						Trace?.Invoke( $"Kraken_ReadLzTable failed, mode {mode}, chunk at {dst - dstStart:X}" );
						return -1;
					}
					if ( !Kraken_ProcessLzRuns( mode, dst, dstCount, dst - dstStart, krakenLzTable ) )
					{
						Trace?.Invoke( $"Kraken_ProcessLzRuns failed, mode {mode}, chunk at {dst - dstStart:X}" );
						return -1;
					}
				}
				else if ( srcUsed > dstCount || mode != 0 )
				{
					return -1;
				}
				else
				{
					Memmove( dst, src, dstCount );
				}
			}
			src += srcUsed;
			dst += dstCount;
		}
		return src - srcIn;
	}
}
