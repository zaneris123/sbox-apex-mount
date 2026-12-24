// Oodle Leviathan LZ stage, ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.

using System;
using System.Runtime.CompilerServices;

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
			Copy64( m, dst, src );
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
		return chunkType switch
		{
			0 => Leviathan_ProcessLz( new SubLiterals( lzt ), lzt, dstCur, dst, dstEnd, windowBase ),
			1 => Leviathan_ProcessLz( new RawLiterals( lzt ), lzt, dstCur, dst, dstEnd, windowBase ),
			2 => Leviathan_ProcessLz( new LamSubLiterals( lzt ), lzt, dstCur, dst, dstEnd, windowBase ),
			3 => Leviathan_ProcessLz( new SubAndLiterals( lzt, dst, 4 ), lzt, dstCur, dst, dstEnd, windowBase ),
			4 => Leviathan_ProcessLz( new O1Literals( lzt, m ), lzt, dstCur, dst, dstEnd, windowBase ),
			5 => Leviathan_ProcessLz( new SubAndLiterals( lzt, dst, 16 ), lzt, dstCur, dst, dstEnd, windowBase ),
			_ => false,
		};
	}

	/// <summary>
	/// How a chunk codes its literals: ooz's LeviathanMode* templates. They're structs, so the loop below is compiled once for
	/// each with its copies inlined, rather than asking for the mode at every command.
	/// </summary>
	private interface ILiterals
	{
		/// <summary>Copies the literals of a command. False when they don't fit.</summary>
		bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset );

		/// <summary>Copies the literals after the last command.</summary>
		void CopyFinal( byte[] m, int count, int dst, int lastOffset );
	}

	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	private bool Leviathan_ProcessLz<T>( T literals, LeviathanLzTable lzt, int dst, int dstStart, int dstEnd, int windowBase ) where T : struct, ILiterals
	{
		var m = this.m;
		int[] offs = offsStream, lens = lenStream;
		var multiCmd = lzt.CmdStream < 0;
		var cmdStream = lzt.CmdStream;
		var cmdStreamEnd = cmdStream + lzt.CmdStreamSize;
		var lenPos = 0;
		var lenEnd = lzt.LenStreamSize;
		var offsPos = 0;
		var offsEnd = lzt.OffsStreamSize;
		var matchZoneEnd = (dstEnd - dstStart >= 16) ? dstEnd - 16 : dstStart;

		// The last seven offsets, most recent first.
		Span<int> recent = stackalloc int[8];
		recent.Fill( -8 );
		var offset = -8;

		var cmdStreamLeft = 0;
		Span<int> multiCmdStream = stackalloc int[8];
		if ( multiCmd )
		{
			for ( var i = 0; i < 8; i++ )
				multiCmdStream[i] = lzt.MultiCmdPtr[(i - dstStart) & 7];
			cmdStreamLeft = lzt.CmdStreamSize;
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
				cmd = m[multiCmdStream[dst & 7]++];
			}

			var offsIndex = (int)(cmd >> 5);
			var matchlen = (int)(cmd & 7) + 2;

			if ( !literals.Copy( m, lens, cmd, ref dst, ref lenPos, matchZoneEnd, offset ) )
				return false;

			// Index 7 is a new offset, any other one of the recent ones; either way it becomes the most recent.
			if ( offsIndex == 7 )
				offset = At( offs, offsPos++ );
			else
				offset = recent[offsIndex & 7];
			for ( var i = offsIndex; i > 0; i-- )
				recent[i & 7] = recent[(i - 1) & 7];
			recent[0] = offset;

			if ( (uint)offset < (uint)(windowBase - dst) )
				return false; // offset out of bounds
			var copyfrom = dst + offset;

			Copy64( m, dst, copyfrom );
			if ( matchlen != 9 )
			{
				dst += matchlen;
				continue;
			}

			if ( lenPos >= lenEnd )
				return false; // len stream empty
			matchlen = lens[--lenEnd] + 6;
			Copy64( m, dst + 8, copyfrom + 8 );
			if ( matchlen > 16 )
			{
				if ( matchlen > dstEnd - 8 - dst )
					return false; // no space in buf
				for ( var i = 16; i < matchlen; i += 8 )
					Copy64( m, dst + i, copyfrom + i );
			}
			dst += matchlen;
		}

		// check for incorrect input
		if ( offsPos != offsEnd || lenPos != lenEnd )
			return false;

		// copy final literals
		if ( dst < dstEnd )
			literals.CopyFinal( m, dstEnd - dst, dst, offset );
		else if ( dst != dstEnd )
			return false;
		return true;
	}

	/// <summary>A stream's value, or 0 past its array: ooz reads the next one before it knows whether there is one.</summary>
	private static int At( int[] stream, int i ) => (uint)i < (uint)stream.Length ? stream[i] : 0;

	/// <summary>Literals as they are.</summary>
	private struct RawLiterals( LeviathanLzTable lzt ) : ILiterals
	{
		int lit = lzt.LitStream[0];

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
		{
			var litlen = (int)((cmd >> 3) & 3);
			Copy64( m, dst, lit );
			if ( litlen == 3 )
			{
				litlen = At( lens, lenPos++ ) & 0xffffff;
				if ( litlen > 24 && litlen > matchZoneEnd - dst )
					return false; // out of bounds
				for ( var i = 8; i < litlen; i += 8 )
					Copy64( m, dst + i, lit + i );
			}
			dst += litlen;
			lit += litlen;
			return true;
		}

		public void CopyFinal( byte[] m, int count, int dst, int lastOffset ) => Buffer.BlockCopy( m, lit, m, dst, count );
	}

	/// <summary>Literals stored as the difference from the byte the last offset points at.</summary>
	private struct SubLiterals( LeviathanLzTable lzt ) : ILiterals
	{
		int lit = lzt.LitStream[0];

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
		{
			var litlen = (int)((cmd >> 3) & 3);
			Copy64Add( m, dst, lit, dst + lastOffset );
			if ( litlen == 3 )
			{
				litlen = At( lens, lenPos++ ) & 0xffffff;
				if ( litlen > 24 && litlen > matchZoneEnd - dst )
					return false; // out of bounds
				for ( var i = 8; i < litlen; i += 8 )
					Copy64Add( m, dst + i, lit + i, dst + lastOffset + i );
			}
			dst += litlen;
			lit += litlen;
			return true;
		}

		public void CopyFinal( byte[] m, int count, int dst, int lastOffset ) => CopySub( m, dst, lit, count, lastOffset );
	}

	/// <summary>As <see cref="SubLiterals"/>, with the first literal of each run in a stream of its own.</summary>
	private struct LamSubLiterals( LeviathanLzTable lzt ) : ILiterals
	{
		int lit = lzt.LitStream[0], lamLit = lzt.LitStream[1];

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
		{
			var litlen = (int)((cmd >> 3) & 3);
			if ( litlen == 0 )
				return true;
			if ( litlen == 3 )
			{
				litlen = At( lens, lenPos++ ) & 0xffffff;
				if ( litlen == 0 )
					return false; // lamsub mode requires one literal
			}
			litlen--;

			m[dst] = (byte)(m[lamLit++] + m[dst + lastOffset]);
			dst++;

			Copy64Add( m, dst, lit, dst + lastOffset );
			if ( litlen > 8 )
			{
				if ( litlen > 24 && litlen > matchZoneEnd - dst )
					return false; // out of bounds
				for ( var i = 8; i < litlen; i += 8 )
					Copy64Add( m, dst + i, lit + i, dst + lastOffset + i );
			}
			dst += litlen;
			lit += litlen;
			return true;
		}

		public void CopyFinal( byte[] m, int count, int dst, int lastOffset )
		{
			m[dst] = (byte)(m[lamLit] + m[dst + lastOffset]);
			CopySub( m, dst + 1, lit, count - 1, lastOffset );
		}
	}

	private static void CopySub( byte[] m, int dst, int lit, int count, int lastOffset )
	{
		for ( ; count >= 8; count -= 8, dst += 8, lit += 8 )
			Copy64Add( m, dst, lit, dst + lastOffset );
		for ( ; count > 0; count--, dst++, lit++ )
			m[dst] = (byte)(m[lit] + m[dst + lastOffset]);
	}

	/// <summary>Differences as in <see cref="SubLiterals"/>, from 4 or 16 streams taking turns by position.</summary>
	private struct SubAndLiterals : ILiterals
	{
		readonly int[] lits;
		readonly int mask;

		public SubAndLiterals( LeviathanLzTable lzt, int dstStart, int streams )
		{
			mask = streams - 1;
			lits = new int[streams];
			for ( var i = 0; i < streams; i++ )
				lits[i] = lzt.LitStream[(i - dstStart) & mask];
		}

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
		{
			var litlen = (int)((cmd >> 3) & 3);
			if ( litlen == 3 )
			{
				litlen = At( lens, lenPos++ ) & 0xffffff;
				if ( litlen > matchZoneEnd - dst )
					return false;
			}
			for ( ; litlen > 0; litlen--, dst++ )
				m[dst] = (byte)(m[lits[dst & mask]++] + m[dst + lastOffset]);
			return true;
		}

		public void CopyFinal( byte[] m, int count, int dst, int lastOffset )
		{
			for ( ; count > 0; count--, dst++ )
				m[dst] = (byte)(m[lits[dst & mask]++] + m[dst + lastOffset]);
		}
	}

	/// <summary>Literals from 16 streams, chosen by the top half of the byte before.</summary>
	private struct O1Literals : ILiterals
	{
		readonly int[] lits;
		readonly byte[] next;

		public O1Literals( LeviathanLzTable lzt, byte[] m )
		{
			lits = new int[16];
			next = new byte[16];
			for ( var i = 0; i < 16; i++ )
			{
				var p = lzt.LitStream[i];
				next[i] = m[p];
				lits[i] = p + 1;
			}
		}

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Copy( byte[] m, int[] lens, uint cmd, ref int dst, ref int lenPos, int matchZoneEnd, int lastOffset )
		{
			var litlen = (int)((cmd >> 3) & 3);
			if ( litlen == 3 )
			{
				litlen = At( lens, lenPos++ );
				if ( litlen <= 0 )
					return false;
			}
			if ( litlen > 0 )
			{
				CopyFinal( m, litlen, dst, lastOffset );
				dst += litlen;
			}
			return true;
		}

		public void CopyFinal( byte[] m, int count, int dst, int lastOffset )
		{
			int context = m[dst - 1];
			for ( ; count > 0; count-- )
			{
				var slot = context >> 4;
				context = next[slot];
				m[dst++] = (byte)context;
				next[slot] = m[lits[slot]++];
			}
		}
	}
}
