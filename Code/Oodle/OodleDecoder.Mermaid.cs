// Oodle Mermaid/Selkie LZ stage (decoder type 10), ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.
// Apex Legends uses Mermaid for the texture data in its .starpak files.

using System;

namespace ApexMount.Oodle;

public sealed partial class OodleDecoder
{
	private const int MermaidLzTableSize = 104; // sizeof(MermaidLzTable) in ooz on x64, kept so the scratch limits match.

	/// <summary>ooz's MermaidLzTable. Every pointer is an index into <see cref="m"/>.</summary>
	private sealed class MermaidLzTable
	{
		public int CmdStream, CmdStreamEnd;
		public int LengthStream;
		public int LitStream, LitStreamEnd;
		public int Off16Stream, Off16StreamEnd; // uint16 elements
		public int Off32Stream, Off32StreamEnd; // uint32 elements
		public int Off32Stream1, Off32Stream2;
		public int Off32Size1, Off32Size2;
		public int CmdStream2Offs, CmdStream2OffsEnd;
	}

	private readonly MermaidLzTable mermaidLzTable = new();

	private int Mermaid_DecodeFarOffsets( int src, int srcEnd, int output, int outputSize, long offset )
	{
		var srcCur = src;
		uint off;

		if ( offset < (0xC00000 - 1) )
		{
			for ( var i = 0; i != outputSize; i++ )
			{
				if ( srcEnd - srcCur < 3 )
					return -1;
				off = (uint)(m[srcCur] | m[srcCur + 1] << 8 | m[srcCur + 2] << 16);
				srcCur += 3;
				W32( output + i * 4, off );
				if ( off > offset )
					return -1;
			}
			return srcCur - src;
		}

		for ( var i = 0; i != outputSize; i++ )
		{
			if ( srcEnd - srcCur < 3 )
				return -1;
			off = (uint)(m[srcCur] | m[srcCur + 1] << 8 | m[srcCur + 2] << 16);
			srcCur += 3;

			if ( off >= 0xc00000 )
			{
				if ( srcCur == srcEnd )
					return -1;
				off += (uint)m[srcCur++] << 22;
			}
			W32( output + i * 4, off );
			if ( off > offset )
				return -1;
		}
		return srcCur - src;
	}

	private void Mermaid_CombineOffs16( int dst, int size, int lo, int hi )
	{
		for ( var i = 0; i != size; i++ )
		{
			var v = m[lo + i] + m[hi + i] * 256;
			m[dst + i * 2] = (byte)v;
			m[dst + i * 2 + 1] = (byte)(v >> 8);
		}
	}

	private void W32( int p, uint v ) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian( m.AsSpan( p, 4 ), v );

	private void ZeroDummy32( int p ) => m.AsSpan( p, 32 ).Clear();

	private bool Mermaid_ReadLzTable( int mode, int src, int srcEnd, int dst, int dstSize, long offset, int scratch, int scratchEnd, MermaidLzTable lz )
	{
		int o, decodeCount, n;
		uint tmp, off32Size2, off32Size1;

		if ( mode > 1 )
			return false;

		if ( srcEnd - src < 10 )
			return false;

		if ( offset == 0 )
		{
			Copy64( m, dst, src );
			dst += 8;
			src += 8;
		}

		// Decode lit stream
		o = scratch;
		n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), false, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		lz.LitStream = o;
		lz.LitStreamEnd = o + decodeCount;
		scratch += decodeCount;

		// Decode flag stream
		o = scratch;
		n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), false, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		lz.CmdStream = o;
		lz.CmdStreamEnd = o + decodeCount;
		scratch += decodeCount;

		lz.CmdStream2OffsEnd = decodeCount;
		if ( dstSize <= 0x10000 )
		{
			lz.CmdStream2Offs = decodeCount;
		}
		else
		{
			if ( srcEnd - src < 2 )
				return false;
			lz.CmdStream2Offs = (int)U16( src );
			src += 2;
			if ( lz.CmdStream2Offs > lz.CmdStream2OffsEnd )
				return false;
		}

		if ( srcEnd - src < 2 )
			return false;

		var off16Count = (int)U16( src );
		if ( off16Count == 0xffff )
		{
			// off16 is entropy coded
			int off16Lo, off16Hi;
			int off16LoCount, off16HiCount;
			src += 2;
			off16Hi = scratch;
			n = DecodeBytes( ref off16Hi, src, srcEnd, out off16HiCount, Math.Min( scratchEnd - scratch, dstSize >> 1 ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += off16HiCount;

			off16Lo = scratch;
			n = DecodeBytes( ref off16Lo, src, srcEnd, out off16LoCount, Math.Min( scratchEnd - scratch, dstSize >> 1 ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += off16LoCount;

			if ( off16LoCount != off16HiCount )
				return false;
			scratch = (scratch + 1) & ~1; // ALIGN_POINTER(scratch, 2); m starts 16 byte aligned relative to ooz's alignment needs
			lz.Off16Stream = scratch;
			if ( scratch + off16LoCount * 2 > scratchEnd )
				return false;
			scratch += off16LoCount * 2;
			lz.Off16StreamEnd = scratch;
			Mermaid_CombineOffs16( lz.Off16Stream, off16LoCount, off16Lo, off16Hi );
		}
		else
		{
			lz.Off16Stream = src + 2;
			src += 2 + off16Count * 2;
			lz.Off16StreamEnd = src;
		}

		if ( srcEnd - src < 3 )
			return false;
		tmp = (uint)(m[src] | m[src + 1] << 8 | m[src + 2] << 16);
		src += 3;

		if ( tmp != 0 )
		{
			off32Size1 = tmp >> 12;
			off32Size2 = tmp & 0xFFF;
			if ( off32Size1 == 4095 )
			{
				if ( srcEnd - src < 2 )
					return false;
				off32Size1 = U16( src );
				src += 2;
			}
			if ( off32Size2 == 4095 )
			{
				if ( srcEnd - src < 2 )
					return false;
				off32Size2 = U16( src );
				src += 2;
			}
			lz.Off32Size1 = (int)off32Size1;
			lz.Off32Size2 = (int)off32Size2;

			if ( scratch + 4 * (long)(off32Size2 + off32Size1) + 64 > scratchEnd )
				return false;

			scratch = (scratch + 3) & ~3; // ALIGN_POINTER(scratch, 4)

			lz.Off32Stream1 = scratch;
			scratch += (int)off32Size1 * 4;
			// store dummy bytes after for prefetcher.
			ZeroDummy32( scratch );
			scratch += 32;

			lz.Off32Stream2 = scratch;
			scratch += (int)off32Size2 * 4;
			// store dummy bytes after for prefetcher.
			ZeroDummy32( scratch );
			scratch += 32;

			n = Mermaid_DecodeFarOffsets( src, srcEnd, lz.Off32Stream1, lz.Off32Size1, offset );
			if ( n < 0 )
				return false;
			src += n;

			n = Mermaid_DecodeFarOffsets( src, srcEnd, lz.Off32Stream2, lz.Off32Size2, offset + 0x10000 );
			if ( n < 0 )
				return false;
			src += n;
		}
		else
		{
			if ( scratchEnd - scratch < 32 )
				return false;
			lz.Off32Size1 = 0;
			lz.Off32Size2 = 0;
			lz.Off32Stream1 = scratch;
			lz.Off32Stream2 = scratch;
			// store dummy bytes after for prefetcher.
			ZeroDummy32( scratch );
		}
		lz.LengthStream = src;
		return true;
	}

	/// <summary>
	/// Reads a Mermaid long length: one byte, and if it is over 251 a u16 that adds four times its value.
	/// Returns false where ooz returns NULL.
	/// </summary>
	private bool Mermaid_ReadLength( ref int lengthStream, int srcEnd, out long length )
	{
		length = 0;
		if ( srcEnd - lengthStream == 0 )
			return false;
		length = m[lengthStream];
		if ( length > 251 )
		{
			if ( srcEnd - lengthStream < 3 )
				return false;
			length += (long)U16( lengthStream + 1 ) * 4;
			lengthStream += 2;
		}
		lengthStream += 1;
		return true;
	}

	/// <summary>
	/// Mermaid_Mode0 (sub literals, <paramref name="sub"/> = true) and Mermaid_Mode1 (raw literals). The two functions
	/// in ooz are identical apart from the literal copies, so they share this body.
	/// Returns the new length stream position, or -1 where ooz returns NULL.
	/// </summary>
	private int Mermaid_Mode( bool sub, int dst, int dstSize, int dstPtrEnd, int dstStart, int srcEnd, MermaidLzTable lz, ref int savedDist, int startoff )
	{
		var m = this.m;
		var dstEnd = dst + dstSize;
		var cmdStream = lz.CmdStream;
		var cmdStreamEnd = lz.CmdStreamEnd;
		var lengthStream = lz.LengthStream;
		var litStream = lz.LitStream;
		var litStreamEnd = lz.LitStreamEnd;
		var off16Stream = lz.Off16Stream;
		var off16StreamEnd = lz.Off16StreamEnd;
		var off32Stream = lz.Off32Stream;
		var off32StreamEnd = lz.Off32StreamEnd;
		long recentOffs = savedDist;
		int match;
		long length;
		var dstBegin = dst;

		dst += startoff;

		while ( cmdStream < cmdStreamEnd )
		{
			uint cmd = m[cmdStream++];
			if ( cmd >= 24 )
			{
				// ooz reads *off16_stream unconditionally, even at the end of the stream. m is padded, so that is harmless.
				long newDist = U16( m, off16Stream );
				var useDistance = (cmd >> 7) == 0; // ((cmd >> 7) - 1) is an all-ones mask when bit 7 is clear
				var litlen = (int)(cmd & 7);
				if ( sub )
					Copy64Add( m, dst, litStream, (int)(dst + recentOffs) );
				else
					Copy64( m, dst, litStream );
				dst += litlen;
				litStream += litlen;
				if ( useDistance )
				{
					recentOffs = -newDist;
					off16Stream += 2;
				}
				match = (int)(dst + recentOffs);
				if ( match < dstStart )
					return -1; // ooz does not check this; it keeps a bad stream from reading outside the window.
				Copy64( m, dst, match );
				Copy64( m, dst + 8, match + 8 );
				dst += (int)((cmd >> 3) & 0xF);
			}
			else if ( cmd > 2 )
			{
				length = cmd + 5;

				if ( off32Stream == off32StreamEnd )
					return -1;
				match = dstBegin - (int)U32( m, off32Stream );
				off32Stream += 4;
				recentOffs = match - dst;

				if ( dstEnd - dst < length )
					return -1;
				Copy64( m, dst, match );
				Copy64( m, dst + 8, match + 8 );
				Copy64( m, dst + 16, match + 16 );
				Copy64( m, dst + 24, match + 24 );
				dst += (int)length;
			}
			else if ( cmd == 0 )
			{
				if ( !Mermaid_ReadLength( ref lengthStream, srcEnd, out length ) )
					return -1;

				length += 64;
				if ( dstEnd - dst < length || litStreamEnd - litStream < length )
					return -1;

				do
				{
					if ( sub )
					{
						Copy64Add( m, dst, litStream, (int)(dst + recentOffs) );
						Copy64Add( m, dst + 8, litStream + 8, (int)(dst + recentOffs + 8) );
					}
					else
					{
						Copy64( m, dst, litStream );
						Copy64( m, dst + 8, litStream + 8 );
					}
					dst += 16;
					litStream += 16;
					length -= 16;
				} while ( length > 0 );
				dst += (int)length;
				litStream += (int)length;
			}
			else if ( cmd == 1 )
			{
				if ( !Mermaid_ReadLength( ref lengthStream, srcEnd, out length ) )
					return -1;
				length += 91;

				if ( off16Stream == off16StreamEnd )
					return -1;
				match = dst - (int)U16( m, off16Stream );
				off16Stream += 2;
				recentOffs = match - dst;
				// ooz does not check these; they keep a bad stream inside the window and the quantum.
				if ( match < dstStart || dstPtrEnd - dst < length )
					return -1;
				do
				{
					Copy64( m, dst, match );
					Copy64( m, dst + 8, match + 8 );
					dst += 16;
					match += 16;
					length -= 16;
				} while ( length > 0 );
				dst += (int)length;
			}
			else /* cmd == 2 */
			{
				if ( !Mermaid_ReadLength( ref lengthStream, srcEnd, out length ) )
					return -1;
				length += 29;
				if ( off32Stream == off32StreamEnd )
					return -1;
				match = dstBegin - (int)U32( m, off32Stream );
				off32Stream += 4;
				recentOffs = match - dst;
				if ( dstPtrEnd - dst < length )
					return -1; // not checked by ooz
				do
				{
					Copy64( m, dst, match );
					Copy64( m, dst + 8, match + 8 );
					dst += 16;
					match += 16;
					length -= 16;
				} while ( length > 0 );
				dst += (int)length;
			}
		}

		length = dstEnd - dst;
		if ( length > 0 && litStreamEnd - litStream < length )
			return -1; // ooz does not check this; it would copy garbage literals.
		if ( length >= 8 )
		{
			do
			{
				if ( sub )
					Copy64Add( m, dst, litStream, (int)(dst + recentOffs) );
				else
					Copy64( m, dst, litStream );
				dst += 8;
				litStream += 8;
				length -= 8;
			} while ( length >= 8 );
		}
		if ( length > 0 )
		{
			do
			{
				m[dst] = sub ? (byte)(m[litStream++] + m[dst + recentOffs]) : m[litStream++];
				dst++;
			} while ( --length != 0 );
		}

		savedDist = (int)recentOffs;
		lz.LengthStream = lengthStream;
		lz.Off16Stream = off16Stream;
		lz.LitStream = litStream;
		return lengthStream;
	}

	private int Mermaid_Mode0( int dst, int dstSize, int dstPtrEnd, int dstStart, int srcEnd, MermaidLzTable lz, ref int savedDist, int startoff )
		=> Mermaid_Mode( true, dst, dstSize, dstPtrEnd, dstStart, srcEnd, lz, ref savedDist, startoff );

	private int Mermaid_Mode1( int dst, int dstSize, int dstPtrEnd, int dstStart, int srcEnd, MermaidLzTable lz, ref int savedDist, int startoff )
		=> Mermaid_Mode( false, dst, dstSize, dstPtrEnd, dstStart, srcEnd, lz, ref savedDist, startoff );

	private bool Mermaid_ProcessLzRuns( int mode, int src, int srcEnd, int dst, int dstSize, long offset, int dstEnd, MermaidLzTable lz )
	{
		var dstStart = (int)(dst - offset);
		var savedDist = -8;
		var srcCur = -1;

		for ( var iteration = 0; iteration != 2; iteration++ )
		{
			var dstSizeCur = dstSize;
			if ( dstSizeCur > 0x10000 ) dstSizeCur = 0x10000;

			if ( iteration == 0 )
			{
				lz.Off32Stream = lz.Off32Stream1;
				// ooz writes off32_stream_1 + off32_size_1 * 4 on a uint32 pointer, which overshoots; the byte end is used here.
				lz.Off32StreamEnd = lz.Off32Stream1 + lz.Off32Size1 * 4;
				lz.CmdStreamEnd = lz.CmdStream + lz.CmdStream2Offs;
			}
			else
			{
				lz.Off32Stream = lz.Off32Stream2;
				lz.Off32StreamEnd = lz.Off32Stream2 + lz.Off32Size2 * 4;
				lz.CmdStreamEnd = lz.CmdStream + lz.CmdStream2OffsEnd;
				lz.CmdStream += lz.CmdStream2Offs;
			}

			var startoff = (offset == 0) && (iteration == 0) ? 8 : 0;
			if ( mode == 0 )
				srcCur = Mermaid_Mode0( dst, dstSizeCur, dstEnd, dstStart, srcEnd, lz, ref savedDist, startoff );
			else
				srcCur = Mermaid_Mode1( dst, dstSizeCur, dstEnd, dstStart, srcEnd, lz, ref savedDist, startoff );
			if ( srcCur < 0 )
				return false;

			dst += dstSizeCur;
			dstSize -= dstSizeCur;
			if ( dstSize == 0 )
				break;
		}

		if ( srcCur != srcEnd )
			return false;

		return true;
	}

	private int Mermaid_DecodeQuantum( int dst, int dstEnd, int dstStart, int src, int srcEnd, int temp, int tempEnd )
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
				// Stored without any match copying.
				var o = dst;
				srcUsed = DecodeBytes( ref o, src, srcEnd, out var writtenBytes, dstCount, false, temp, tempEnd );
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
					var tempUsage = 2 * dstCount + 32;
					if ( tempUsage > 0x40000 ) tempUsage = 0x40000;
					tempUsage = Math.Min( tempUsage, tempEnd - temp );
					if ( tempUsage < MermaidLzTableSize )
						return -1;
					if ( !Mermaid_ReadLzTable( mode, src, src + srcUsed, dst, dstCount, dst - dstStart,
						temp + MermaidLzTableSize, temp + tempUsage, mermaidLzTable ) )
					{
						Trace?.Invoke( $"Mermaid_ReadLzTable failed, mode {mode}, chunk at {dst - dstStart:X}" );
						return -1;
					}
					if ( !Mermaid_ProcessLzRuns( mode, src, src + srcUsed, dst, dstCount, dst - dstStart, dstEnd, mermaidLzTable ) )
					{
						Trace?.Invoke( $"Mermaid_ProcessLzRuns failed, mode {mode}, chunk at {dst - dstStart:X}" );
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
