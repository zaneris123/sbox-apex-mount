// Oodle Leviathan LZ stage, ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.

using System;

namespace ApexMount.Oodle;

public sealed partial class OodleDecoder
{
	private sealed class LeviathanLzTable
	{
		public int OffsStreamSize;
		public int LenStreamSize;
		public readonly int[] LitStream = new int[16];
		public readonly int[] LitStreamSize = new int[16];
		public int LitStreamTotal;
		public readonly int[] MultiCmdPtr = new int[8];
		public readonly int[] MultiCmdEnd = new int[8];
		public int CmdStream = -1; // -1 is ooz's NULL: multi command mode
		public int CmdStreamSize;
	}

	private readonly LeviathanLzTable lzTable = new();

	private int Leviathan_DecodeQuantum( int dst, int dstEnd, int dstStart, int src, int srcEnd, int scratch, int scratchEnd )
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
					if ( scratchUsage < LzTableSize )
						return -1;
					if ( !Leviathan_ReadLzTable( mode, src, src + srcUsed, dst, dstCount, dst - dstStart,
						scratch + LzTableSize, scratch + scratchUsage, lzTable ) )
					{
						Trace?.Invoke( $"ReadLzTable failed, mode {mode}, chunk at {dst - dstStart:X}" );
						return -1;
					}
					if ( !Leviathan_ProcessLzRuns( mode, dst, dstCount, dst - dstStart, lzTable ) )
					{
						Trace?.Invoke( $"ProcessLzRuns failed, mode {mode}, multi {lzTable.CmdStream < 0}, chunk at {dst - dstStart:X}" );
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

	private bool Leviathan_ReadLzTable( int chunkType, int src, int srcEnd, int dst, int dstSize, int offset, int scratch, int scratchEnd, LeviathanLzTable lzt )
	{
		int packedOffsStream, packedLenStream, o;
		int decodeCount, n;

		if ( chunkType > 5 )
			return false;

		if ( srcEnd - src < 13 )
			return false;

		if ( offset == 0 )
		{
			Copy64( dst, src );
			dst += 8;
			src += 8;
		}

		var offsScaling = 0;
		var packedOffsStreamExtra = -1;

		var offsStreamLimit = dstSize / 3;

		if ( (m[src] & 0x80) == 0 )
		{
			packedOffsStream = scratch;
			n = DecodeBytes( ref packedOffsStream, src, srcEnd, out lzt.OffsStreamSize, Math.Min( scratchEnd - scratch, offsStreamLimit ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += lzt.OffsStreamSize;
		}
		else
		{
			offsScaling = m[src] - 127;
			src++;

			packedOffsStream = scratch;
			n = DecodeBytes( ref packedOffsStream, src, srcEnd, out lzt.OffsStreamSize, Math.Min( scratchEnd - scratch, offsStreamLimit ), false, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			scratch += lzt.OffsStreamSize;

			if ( offsScaling != 1 )
			{
				packedOffsStreamExtra = scratch;
				n = DecodeBytes( ref packedOffsStreamExtra, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, offsStreamLimit ), false, scratch, scratchEnd );
				if ( n < 0 || decodeCount != lzt.OffsStreamSize )
					return false;
				src += n;
				scratch += decodeCount;
			}
		}

		// Decode packed litlen stream. It's bounded by 1/5 of dst_size.
		packedLenStream = scratch;
		n = DecodeBytes( ref packedLenStream, src, srcEnd, out lzt.LenStreamSize, Math.Min( scratchEnd - scratch, dstSize / 5 ), false, scratch, scratchEnd );
		if ( n < 0 )
			return false;
		src += n;
		scratch += lzt.LenStreamSize;

		// Reserve memory for final dist stream and len stream (kept in separate int arrays here).
		scratch = Align16( scratch );
		scratch += lzt.OffsStreamSize * 4;
		scratch = Align16( scratch );
		scratch += lzt.LenStreamSize * 4;

		if ( scratch > scratchEnd )
			return false;

		if ( chunkType <= 1 )
		{
			o = scratch;
			n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), true, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			lzt.LitStream[0] = o;
			lzt.LitStreamSize[0] = decodeCount;
		}
		else
		{
			var arrayCount = (chunkType == 2) ? 2 : (chunkType == 3) ? 4 : 16;
			n = DecodeMultiArray( src, srcEnd, scratch, scratchEnd, lzt.LitStream, lzt.LitStreamSize, arrayCount, out decodeCount, true, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
		}
		scratch += decodeCount;
		lzt.LitStreamTotal = decodeCount;

		if ( src >= srcEnd )
			return false;

		if ( (m[src] & 0x80) == 0 )
		{
			o = scratch;
			n = DecodeBytes( ref o, src, srcEnd, out decodeCount, Math.Min( scratchEnd - scratch, dstSize ), true, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			lzt.CmdStream = o;
			lzt.CmdStreamSize = decodeCount;
			scratch += decodeCount;
		}
		else
		{
			if ( m[src] != 0x83 )
				return false;
			src++;
			var multiCmdLens = new int[8];
			n = DecodeMultiArray( src, srcEnd, scratch, scratchEnd, lzt.MultiCmdPtr, multiCmdLens, 8, out decodeCount, true, scratch, scratchEnd );
			if ( n < 0 )
				return false;
			src += n;
			for ( var i = 0; i < 8; i++ )
				lzt.MultiCmdEnd[i] = lzt.MultiCmdPtr[i] + multiCmdLens[i];

			lzt.CmdStream = -1;
			lzt.CmdStreamSize = decodeCount;
			scratch += decodeCount;
		}

		if ( dstSize > scratchEnd - scratch )
			return false;

		return UnpackOffsets( src, srcEnd, packedOffsStream, packedOffsStreamExtra, lzt.OffsStreamSize, offsScaling,
			packedLenStream, lzt.LenStreamSize, offsStream, lenStream, false );
	}

	/// <summary>Unpacks the packed 8 bit offsets and lengths into 32 bit.</summary>
	private bool UnpackOffsets( int src, int srcEnd, int packedOffsStream, int packedOffsStreamExtra, int packedOffsStreamSize,
		int multiDistScale, int packedLitlenStream, int packedLitlenStreamSize, int[] offs, int[] lens, bool excessFlag )
	{
		var bitsA = new BitReader { BitPos = 24, Bits = 0, P = src, PEnd = srcEnd };
		Refill( ref bitsA );

		var bitsB = new BitReader { BitPos = 24, Bits = 0, P = srcEnd, PEnd = src };
		RefillBackwards( ref bitsB );

		var u32LenStreamSize = 0;
		if ( !excessFlag )
		{
			if ( bitsB.Bits < 0x2000 )
				return false;
			var n = 31 - (int)Bsr( bitsB.Bits );
			bitsB.BitPos += n;
			bitsB.Bits <<= n;
			RefillBackwards( ref bitsB );
			n++;
			u32LenStreamSize = (int)(bitsB.Bits >> (32 - n)) - 1;
			bitsB.BitPos += n;
			bitsB.Bits <<= n;
			RefillBackwards( ref bitsB );
		}

		var o = 0;
		var p = packedOffsStream;
		var pEnd = packedOffsStream + packedOffsStreamSize;
		if ( multiDistScale == 0 )
		{
			// Traditional way of coding offsets
			while ( p != pEnd )
			{
				offs[o++] = -(int)ReadDistance( ref bitsA, m[p++], false );
				if ( p == pEnd )
					break;
				offs[o++] = -(int)ReadDistance( ref bitsB, m[p++], true );
			}
		}
		else
		{
			// New way of coding offsets
			uint cmd, offsValue;
			while ( p != pEnd )
			{
				cmd = m[p++];
				if ( (cmd >> 3) > 26 )
					return false;
				offsValue = ((8 + (cmd & 7)) << (int)(cmd >> 3)) | ReadMoreThan24Bits( ref bitsA, (int)(cmd >> 3) );
				offs[o++] = 8 - (int)offsValue;
				if ( p == pEnd )
					break;
				cmd = m[p++];
				if ( (cmd >> 3) > 26 )
					return false;
				offsValue = ((8 + (cmd & 7)) << (int)(cmd >> 3)) | ReadMoreThan24BitsB( ref bitsB, (int)(cmd >> 3) );
				offs[o++] = 8 - (int)offsValue;
			}
			if ( multiDistScale != 1 )
			{
				for ( var i = 0; i < o; i++ )
					offs[i] = multiDistScale * offs[i] - m[packedOffsStreamExtra + i];
			}
		}

		if ( u32LenStreamSize > 512 )
			return false;
		var u32LenStream = new uint[512];

		int k;
		for ( k = 0; k + 1 < u32LenStreamSize; k += 2 )
		{
			if ( !ReadLength( ref bitsA, out u32LenStream[k + 0], false ) )
				return false;
			if ( !ReadLength( ref bitsB, out u32LenStream[k + 1], true ) )
				return false;
		}
		if ( k < u32LenStreamSize )
		{
			if ( !ReadLength( ref bitsA, out u32LenStream[k + 0], false ) )
				return false;
		}

		bitsA.P -= (24 - bitsA.BitPos) >> 3;
		bitsB.P += (24 - bitsB.BitPos) >> 3;

		if ( bitsA.P != bitsB.P )
			return false;

		var u = 0;
		for ( var i = 0; i < packedLitlenStreamSize; i++ )
		{
			uint v = m[packedLitlenStream + i];
			if ( v == 255 )
			{
				if ( u >= u32LenStreamSize )
					return false;
				v = u32LenStream[u++] + 255;
			}
			lens[i] = (int)(v + 3);
		}
		if ( u != u32LenStreamSize )
			return false;

		return true;
	}

	private bool Leviathan_ProcessLzRuns( int chunkType, int dst, int dstSize, int offset, LeviathanLzTable lzt )
	{
		var dstCur = dst + (offset == 0 ? 8 : 0);
		var dstEnd = dst + dstSize;
		var windowBase = dst - offset;
		if ( chunkType > 5 )
			return false;
		return Leviathan_ProcessLz( lzt, chunkType, lzt.CmdStream < 0, dstCur, dst, dstEnd, windowBase );
	}

	// Literal modes, as ooz's LeviathanMode* structs.
	private const int ModeSub = 0, ModeRaw = 1, ModeLamSub = 2, ModeSubAnd3 = 3, ModeO1 = 4, ModeSubAndF = 5;

	private sealed class LitState
	{
		public int Mode;
		public int Lit, LamLit;
		public readonly int[] Lits = new int[16];
		public readonly byte[] NextLit = new byte[16];
	}

	private bool Leviathan_ProcessLz( LeviathanLzTable lzt, int mode, bool multiCmd, int dst, int dstStart, int dstEnd, int windowBase )
	{
		var cmdStream = lzt.CmdStream;
		var cmdStreamEnd = cmdStream + lzt.CmdStreamSize;
		var lenPos = 0;
		var lenEnd = lzt.LenStreamSize;
		var offsPos = 0;
		var offsEnd = lzt.OffsStreamSize;
		var matchZoneEnd = (dstEnd - dstStart >= 16) ? dstEnd - 16 : dstStart;

		var recentOffs = new int[16];
		recentOffs[8] = recentOffs[9] = recentOffs[10] = recentOffs[11] = -8;
		recentOffs[12] = recentOffs[13] = recentOffs[14] = -8;

		var offset = -8;

		var st = new LitState { Mode = mode };
		switch ( mode )
		{
			case ModeSub:
			case ModeRaw:
				st.Lit = lzt.LitStream[0];
				break;
			case ModeLamSub:
				st.Lit = lzt.LitStream[0];
				st.LamLit = lzt.LitStream[1];
				break;
			case ModeSubAnd3:
				for ( var i = 0; i < 4; i++ )
					st.Lits[i] = lzt.LitStream[(-dstStart + i) & 3];
				break;
			case ModeSubAndF:
				for ( var i = 0; i < 16; i++ )
					st.Lits[i] = lzt.LitStream[(-dstStart + i) & 15];
				break;
			case ModeO1:
				for ( var i = 0; i < 16; i++ )
				{
					var p = lzt.LitStream[i];
					st.NextLit[i] = m[p];
					st.Lits[i] = p + 1;
				}
				break;
		}

		var cmdStreamLeft = 0;
		var multiCmdStream = new int[8];
		var cmdSlot = 0;
		if ( multiCmd )
		{
			for ( var i = 0; i < 8; i++ )
				multiCmdStream[i] = lzt.MultiCmdPtr[(i - dstStart) & 7];
			cmdStreamLeft = lzt.CmdStreamSize;
			cmdSlot = dst & 7;
			cmdStream = multiCmdStream[cmdSlot];
		}

		for ( ; ; )
		{
			uint cmd;

			if ( !multiCmd )
			{
				if ( cmdStream >= cmdStreamEnd )
					break;
				cmd = m[cmdStream++];
			}
			else
			{
				if ( cmdStreamLeft == 0 )
					break;
				cmdStreamLeft--;
				cmd = m[cmdStream];
				multiCmdStream[cmdSlot] = cmdStream + 1;
			}

			var offsIndex = (int)(cmd >> 5);
			var matchlen = (int)(cmd & 7) + 2;

			recentOffs[15] = offsPos < offsStream.Length ? offsStream[offsPos] : 0;

			if ( !CopyLiterals( st, cmd, ref dst, ref lenPos, matchZoneEnd, offset ) )
				return false;

			offset = recentOffs[offsIndex + 8];

			// Permute the recent offsets table
			Array.Copy( recentOffs, offsIndex, recentOffs, offsIndex + 1, 8 );
			recentOffs[8] = offset;
			offsPos += offsIndex == 7 ? 1 : 0;

			if ( (ulong)(long)offset < (ulong)(long)(windowBase - dst) )
				return false; // offset out of bounds
			var copyfrom = dst + offset;

			if ( matchlen == 9 )
			{
				if ( lenPos >= lenEnd )
					return false; // len stream empty
				matchlen = lenStream[--lenEnd] + 6;
				Copy64( dst, copyfrom );
				Copy64( dst + 8, copyfrom + 8 );
				var nextDst = dst + matchlen;
				if ( multiCmd )
				{
					cmdSlot = nextDst & 7;
					cmdStream = multiCmdStream[cmdSlot];
				}
				if ( matchlen > 16 )
				{
					if ( (ulong)(uint)matchlen > (ulong)(long)(dstEnd - 8 - dst) )
						return false; // no space in buf
					Copy64( dst + 16, copyfrom + 16 );
					do
					{
						Copy64( dst + 24, copyfrom + 24 );
						matchlen -= 8;
						dst += 8;
						copyfrom += 8;
					} while ( matchlen > 24 );
				}
				dst = nextDst;
			}
			else
			{
				Copy64( dst, copyfrom );
				dst += matchlen;
				if ( multiCmd )
				{
					cmdSlot = dst & 7;
					cmdStream = multiCmdStream[cmdSlot];
				}
			}
		}

		// check for incorrect input
		if ( offsPos != offsEnd || lenPos != lenEnd )
			return false;

		// copy final literals
		if ( dst < dstEnd )
			CopyFinalLiterals( st, dstEnd - dst, ref dst, offset );
		else if ( dst != dstEnd )
			return false;
		return true;
	}

	private int LenAt( int i ) => i < lenStream.Length ? lenStream[i] : 0;

	private bool CopyLiterals( LitState st, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
	{
		switch ( st.Mode )
		{
			case ModeRaw:
			case ModeSub:
			{
				var sub = st.Mode == ModeSub;
				var litlen = (int)((cmd >> 3) & 3);
				if ( litlen == 3 )
					litlen = LenAt( lenPos++ ) & 0xffffff;
				var lit = st.Lit;
				CopyLit( sub, dst, lit, lastOffset );
				if ( litlen > 8 )
				{
					CopyLit( sub, dst + 8, lit + 8, lastOffset );
					if ( litlen > 16 )
					{
						CopyLit( sub, dst + 16, lit + 16, lastOffset );
						if ( litlen > 24 )
						{
							if ( litlen > matchZoneEnd - dst )
								return false; // out of bounds
							do
							{
								CopyLit( sub, dst + 24, lit + 24, lastOffset );
								litlen -= 8; dst += 8; lit += 8;
							} while ( litlen > 24 );
						}
					}
				}
				dst += litlen;
				st.Lit = lit + litlen;
				return true;
			}
			case ModeLamSub:
			{
				var litCmd = cmd & 0x18;
				if ( litCmd == 0 )
					return true;

				var litlen = (int)(litCmd >> 3);
				if ( litlen == 3 )
					litlen = LenAt( lenPos++ ) & 0xffffff;

				if ( litlen-- == 0 )
					return false; // lamsub mode requires one literal

				m[dst] = (byte)(m[st.LamLit++] + m[dst + lastOffset]);
				dst++;

				var lit = st.Lit;
				Copy64Add( dst, lit, dst + lastOffset );
				if ( litlen > 8 )
				{
					Copy64Add( dst + 8, lit + 8, dst + lastOffset + 8 );
					if ( litlen > 16 )
					{
						Copy64Add( dst + 16, lit + 16, dst + lastOffset + 16 );
						if ( litlen > 24 )
						{
							if ( litlen > matchZoneEnd - dst )
								return false; // out of bounds
							do
							{
								Copy64Add( dst + 24, lit + 24, dst + lastOffset + 24 );
								litlen -= 8; dst += 8; lit += 8;
							} while ( litlen > 24 );
						}
					}
				}
				dst += litlen;
				st.Lit = lit + litlen;
				return true;
			}
			case ModeSubAnd3:
			case ModeSubAndF:
			{
				var mask = st.Mode == ModeSubAnd3 ? 3 : 15;
				var litCmd = cmd & 0x18;
				if ( litCmd == 0x18 )
				{
					var litlen = LenAt( lenPos++ ) & 0xffffff;
					if ( litlen > matchZoneEnd - dst )
						return false;
					while ( litlen != 0 )
					{
						m[dst] = (byte)(m[st.Lits[dst & mask]++] + m[dst + lastOffset]);
						dst++; litlen--;
					}
				}
				else if ( litCmd != 0 )
				{
					m[dst] = (byte)(m[st.Lits[dst & mask]++] + m[dst + lastOffset]);
					dst++;
					if ( litCmd == 0x10 )
					{
						m[dst] = (byte)(m[st.Lits[dst & mask]++] + m[dst + lastOffset]);
						dst++;
					}
				}
				return true;
			}
			case ModeO1:
			{
				var litCmd = cmd & 0x18;
				if ( litCmd == 0x18 )
				{
					var litlen = LenAt( lenPos++ );
					if ( litlen <= 0 )
						return false;
					int context = m[dst - 1];
					do
					{
						var slot = context >> 4;
						m[dst++] = (byte)(context = st.NextLit[slot]);
						st.NextLit[slot] = m[st.Lits[slot]++];
					} while ( --litlen != 0 );
				}
				else if ( litCmd != 0 )
				{
					int context = m[dst - 1];
					var slot = context >> 4;
					m[dst++] = (byte)(context = st.NextLit[slot]);
					st.NextLit[slot] = m[st.Lits[slot]++];
					if ( litCmd == 0x10 )
					{
						slot = context >> 4;
						m[dst++] = (byte)(context = st.NextLit[slot]);
						st.NextLit[slot] = m[st.Lits[slot]++];
					}
				}
				return true;
			}
		}
		return false;
	}

	private void CopyLit( bool sub, int d, int s, int lastOffset )
	{
		if ( sub )
			Copy64Add( d, s, d + lastOffset );
		else
			Copy64( d, s );
	}

	private void CopyFinalLiterals( LitState st, int finalLen, ref int dst, int lastOffset )
	{
		switch ( st.Mode )
		{
			case ModeRaw:
			{
				var lit = st.Lit;
				Memmove( dst, lit, finalLen );
				dst += finalLen;
				st.Lit = lit + finalLen;
				return;
			}
			case ModeSub:
			{
				var lit = st.Lit;
				while ( finalLen >= 8 )
				{
					Copy64Add( dst, lit, dst + lastOffset );
					dst += 8; lit += 8; finalLen -= 8;
				}
				while ( finalLen > 0 )
				{
					m[dst] = (byte)(m[lit++] + m[dst + lastOffset]);
					dst++; finalLen--;
				}
				st.Lit = lit;
				return;
			}
			case ModeLamSub:
			{
				m[dst] = (byte)(m[st.LamLit++] + m[dst + lastOffset]);
				dst++;
				finalLen -= 1;
				var lit = st.Lit;
				while ( finalLen >= 8 )
				{
					Copy64Add( dst, lit, dst + lastOffset );
					dst += 8; lit += 8; finalLen -= 8;
				}
				while ( finalLen > 0 )
				{
					m[dst] = (byte)(m[lit++] + m[dst + lastOffset]);
					dst++; finalLen--;
				}
				st.Lit = lit;
				return;
			}
			case ModeSubAnd3:
			case ModeSubAndF:
			{
				var mask = st.Mode == ModeSubAnd3 ? 3 : 15;
				while ( finalLen > 0 )
				{
					m[dst] = (byte)(m[st.Lits[dst & mask]++] + m[dst + lastOffset]);
					dst++; finalLen--;
				}
				return;
			}
			case ModeO1:
			{
				int context = m[dst - 1];
				while ( finalLen != 0 )
				{
					var slot = context >> 4;
					m[dst++] = (byte)(context = st.NextLit[slot]);
					st.NextLit[slot] = m[st.Lits[slot]++];
					finalLen--;
				}
				return;
			}
		}
	}
}
