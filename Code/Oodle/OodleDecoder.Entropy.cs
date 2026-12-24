// Oodle entropy decoders, ported to safe C# from ooz (https://github.com/powzix/ooz).
// Copyright (C) 2016, Powzix. Licensed under the GNU General Public License v3 or later.

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ApexMount.Oodle;

public sealed partial class OodleDecoder
{
	// ---------------------------------------------------------------- Kraken_DecodeBytes

	/// <summary>
	/// Decodes one entropy coded block. <paramref name="output"/> is where to write, and on return where the data is:
	/// a stored block is left in place in the input unless <paramref name="forceMemmove"/> is set.
	/// Returns the number of source bytes used, or -1.
	/// </summary>
	private int DecodeBytes( ref int output, int src, int srcEnd, out int decodedSize, int outputSize, bool forceMemmove, int scratch, int scratchEnd )
	{
		var srcOrg = src;
		int srcSize, dstSize;
		decodedSize = 0;

		if ( srcEnd - src < 2 )
			return -1;

		var chunkType = (m[src] >> 4) & 0x7;
		if ( chunkType == 0 )
		{
			if ( m[src] >= 0x80 )
			{
				srcSize = ((m[src] << 8) | m[src + 1]) & 0xFFF;
				src += 2;
			}
			else
			{
				if ( srcEnd - src < 3 )
					return -1;
				srcSize = (m[src] << 16) | (m[src + 1] << 8) | m[src + 2];
				if ( (srcSize & ~0x3ffff) != 0 )
					return -1;
				src += 3;
			}
			if ( srcSize > outputSize || srcEnd - src < srcSize )
				return -1;
			decodedSize = srcSize;
			if ( forceMemmove )
				Memmove( output, src, srcSize );
			else
				output = src;
			return src + srcSize - srcOrg;
		}

		if ( m[src] >= 0x80 )
		{
			if ( srcEnd - src < 3 )
				return -1;
			var bits = (uint)((m[src] << 16) | (m[src + 1] << 8) | m[src + 2]);
			srcSize = (int)(bits & 0x3ff);
			dstSize = srcSize + (int)((bits >> 10) & 0x3ff) + 1;
			src += 3;
		}
		else
		{
			if ( srcEnd - src < 5 )
				return -1;
			var bits = (uint)((m[src + 1] << 24) | (m[src + 2] << 16) | (m[src + 3] << 8) | m[src + 4]);
			srcSize = (int)(bits & 0x3ffff);
			dstSize = (int)((((bits >> 18) | ((uint)m[src] << 14)) & 0x3FFFF) + 1);
			if ( srcSize >= dstSize )
				return -1;
			src += 5;
		}
		if ( srcEnd - src < srcSize || dstSize > outputSize )
			return -1;

		var dst = output;
		if ( dst == scratch )
		{
			if ( scratchEnd - scratch < dstSize )
				return -1;
			scratch += dstSize;
		}

		var srcUsed = -1;
		switch ( chunkType )
		{
			case 2:
			case 4:
				srcUsed = DecodeBytesType12( src, srcSize, dst, dstSize, chunkType >> 1 );
				break;
			case 5:
				srcUsed = DecodeRecursive( src, srcSize, dst, dstSize, scratch, scratchEnd );
				break;
			case 3:
				srcUsed = DecodeRLE( src, srcSize, dst, dstSize, scratch, scratchEnd );
				break;
			case 1:
				srcUsed = DecodeTans( src, srcSize, dst, dstSize, scratch, scratchEnd );
				break;
		}
		if ( srcUsed != srcSize )
			return -1;
		decodedSize = dstSize;
		return src + srcSize - srcOrg;
	}

	private int GetBlockSize( int src, int srcEnd, out int destSize, int destCapacity )
	{
		var srcOrg = src;
		int srcSize, dstSize;
		destSize = 0;

		if ( srcEnd - src < 2 )
			return -1;

		var chunkType = (m[src] >> 4) & 0x7;
		if ( chunkType == 0 )
		{
			if ( m[src] >= 0x80 )
			{
				srcSize = ((m[src] << 8) | m[src + 1]) & 0xFFF;
				src += 2;
			}
			else
			{
				if ( srcEnd - src < 3 )
					return -1;
				srcSize = (m[src] << 16) | (m[src + 1] << 8) | m[src + 2];
				if ( (srcSize & ~0x3ffff) != 0 )
					return -1;
				src += 3;
			}
			if ( srcSize > destCapacity || srcEnd - src < srcSize )
				return -1;
			destSize = srcSize;
			return src + srcSize - srcOrg;
		}

		if ( chunkType >= 6 )
			return -1;

		if ( m[src] >= 0x80 )
		{
			if ( srcEnd - src < 3 )
				return -1;
			var bits = (uint)((m[src] << 16) | (m[src + 1] << 8) | m[src + 2]);
			srcSize = (int)(bits & 0x3ff);
			dstSize = srcSize + (int)((bits >> 10) & 0x3ff) + 1;
			src += 3;
		}
		else
		{
			if ( srcEnd - src < 5 )
				return -1;
			var bits = (uint)((m[src + 1] << 24) | (m[src + 2] << 16) | (m[src + 3] << 8) | m[src + 4]);
			srcSize = (int)(bits & 0x3ffff);
			dstSize = (int)((((bits >> 18) | ((uint)m[src] << 14)) & 0x3FFFF) + 1);
			if ( srcSize >= dstSize )
				return -1;
			src += 5;
		}
		if ( srcEnd - src < srcSize || dstSize > destCapacity )
			return -1;
		destSize = dstSize;
		return srcSize;
	}

	// ---------------------------------------------------------------- Huffman

	private static readonly uint[] CodePrefixOrg = { 0x0, 0x0, 0x2, 0x6, 0xE, 0x1E, 0x3E, 0x7E, 0xFE, 0x1FE, 0x2FE, 0x3FE };

	// DecodeBytesType12's tables, filled anew for every block it decodes.
	private readonly uint[] codePrefix = new uint[12];
	private readonly byte[] syms = new byte[1280];
	private readonly byte[] lenLut = new byte[2048 + 16];
	private readonly byte[] symLut = new byte[2048 + 16];
	private readonly ushort[] codeLut = new ushort[2048];

	private int DecodeBytesType12( int src, int srcSize, int output, int outputSize, int type )
	{
		var srcEnd = src + srcSize;
		var bits = new BitReader { BitPos = 24, Bits = 0, P = src, PEnd = srcEnd };
		Refill( ref bits );

		Array.Copy( CodePrefixOrg, codePrefix, CodePrefixOrg.Length );
		int numSyms;
		if ( ReadBitNoRefill( ref bits ) == 0 )
			numSyms = HuffReadCodeLengthsOld( ref bits, syms, codePrefix );
		else if ( ReadBitNoRefill( ref bits ) == 0 )
			numSyms = HuffReadCodeLengthsNew( ref bits, syms, codePrefix );
		else
			return -1;

		if ( numSyms < 1 )
			return -1;
		src = bits.P - ((24 - bits.BitPos) / 8);

		if ( numSyms == 1 )
		{
			Memset( output, syms[0], outputSize );
			return src - srcEnd;
		}

		if ( !HuffMakeLut( CodePrefixOrg, codePrefix, lenLut, symLut, syms ) )
			return -1;

		MakeCodeLut( lenLut, symLut, codeLut );

		if ( type == 1 )
		{
			if ( src + 3 > srcEnd )
				return -1;
			var splitMid = (int)U16( src );
			src += 2;
			if ( !DecodeBytesCore( output, output + outputSize, src, src + splitMid, srcEnd, codeLut ) )
				return -1;
		}
		else
		{
			if ( src + 6 > srcEnd )
				return -1;
			var halfOutputSize = (outputSize + 1) >> 1;
			var splitMid = (int)(U32( src ) & 0xFFFFFF);
			src += 3;
			if ( splitMid > srcEnd - src )
				return -1;
			var srcMid = src + splitMid;
			var splitLeft = (int)U16( src );
			src += 2;
			if ( srcMid - src < splitLeft + 2 || srcEnd - srcMid < 3 )
				return -1;
			var splitRight = (int)U16( srcMid );
			if ( srcEnd - (srcMid + 2) < splitRight + 2 )
				return -1;

			if ( !DecodeBytesCore( output, output + halfOutputSize, src, src + splitLeft, srcMid, codeLut ) )
				return -1;
			if ( !DecodeBytesCore( output + halfOutputSize, output + outputSize, srcMid + 2, srcMid + 2 + splitRight, srcEnd, codeLut ) )
				return -1;
		}
		return srcSize;
	}

	/// <summary>
	/// Joins the two tables into one, a code's symbol in the low byte and its length above. They are indexed by MSB-first codes;
	/// the decoder reads LSB-first, so index i maps to reverse11(i).
	/// </summary>
	private static void MakeCodeLut( byte[] lengths, byte[] symbols, ushort[] output )
	{
		var reversed = Reversed11;
		for ( var i = 0; i < reversed.Length && i < output.Length; i++ )
		{
			var code = reversed[i];
			output[i] = (ushort)(lengths[code] << 8 | symbols[code]);
		}
	}

	private static readonly ushort[] Reversed11 = Enumerable.Range( 0, 2048 ).Select( i => (ushort)(BitReverse32( (uint)i ) >> 21) ).ToArray();

	private static uint BitReverse32( uint v )
	{
		v = ((v >> 1) & 0x55555555) | ((v & 0x55555555) << 1);
		v = ((v >> 2) & 0x33333333) | ((v & 0x33333333) << 2);
		v = ((v >> 4) & 0x0F0F0F0F) | ((v & 0x0F0F0F0F) << 4);
		return BinaryPrimitives.ReverseEndianness( v );
	}

	/// <summary>
	/// Decodes three interleaved streams: one from <paramref name="src"/> up, one from <paramref name="srcEndOrg"/> down and one
	/// from <paramref name="srcMidOrg"/> up, that the first ends at and the second meets.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	private bool DecodeBytesCore( int dst, int dstEnd, int src, int srcMidOrg, int srcEndOrg, ushort[] codes )
	{
		var m = this.m;
		int srcMid = srcMidOrg, srcEnd = srcEndOrg;
		uint srcBits = 0, srcMidBits = 0, srcEndBits = 0;
		int srcBitpos = 0, srcMidBitpos = 0, srcEndBitpos = 0;
		int k, n;

		if ( src > srcMid )
			return false;

		// ooz reads 32 bits at a time, enough for two codes; 64 bits are enough for five (of 11 bits at most).
		if ( srcEndOrg - srcMid >= 8 && dstEnd - dst >= 15 && codes.Length == 2048 )
		{
			ulong a = 0, b = 0, c = 0;
			int aBits = 0, bBits = 0, cBits = 0;
			dstEnd -= 14;
			srcEnd -= 8;

			while ( dst < dstEnd && src <= srcMid && srcMid <= srcEnd )
			{
				a |= U64( m, src ) << aBits;
				src += (63 - aBits) >> 3;
				aBits |= 56;

				b |= U64BE( m, srcEnd ) << bBits;
				srcEnd -= (63 - bBits) >> 3;
				bBits |= 56;

				c |= U64( m, srcMid ) << cBits;
				srcMid += (63 - cBits) >> 3;
				cBits |= 56;

				var output = m.AsSpan( dst, 15 );
				for ( var i = 0; i < 15; i += 3 )
				{
					int code = codes[(int)a & 0x7FF];
					output[i] = (byte)code;
					code >>= 8;
					a >>= code;
					aBits -= code;

					code = codes[(int)b & 0x7FF];
					output[i + 1] = (byte)code;
					code >>= 8;
					b >>= code;
					bBits -= code;

					code = codes[(int)c & 0x7FF];
					output[i + 2] = (byte)code;
					code >>= 8;
					c >>= code;
					cBits -= code;
				}
				dst += 15;
			}
			dstEnd += 14;

			// Give back the whole bytes that weren't used; the loop below reads them again.
			src -= aBits >> 3;
			srcBitpos = aBits & 7;
			srcBits = (uint)a & 0xFF;

			srcEnd += 8 + (bBits >> 3);
			srcEndBitpos = bBits & 7;
			srcEndBits = (uint)b & 0xFF;

			srcMid -= cBits >> 3;
			srcMidBitpos = cBits & 7;
			srcMidBits = (uint)c & 0xFF;
		}
		for ( ; ; )
		{
			if ( dst >= dstEnd )
				break;

			if ( srcMid - src <= 1 )
			{
				if ( srcMid - src == 1 )
					srcBits |= (uint)m[src] << srcBitpos;
			}
			else
			{
				srcBits |= U16( m, src ) << srcBitpos;
			}
			k = codes[(int)srcBits & 0x7FF];
			n = k >> 8;
			srcBitpos -= n;
			srcBits >>= n;
			m[dst++] = (byte)k;
			src += (7 - srcBitpos) >> 3;
			srcBitpos &= 7;

			if ( dst < dstEnd )
			{
				if ( srcEnd - srcMid <= 1 )
				{
					if ( srcEnd - srcMid == 1 )
					{
						srcEndBits |= (uint)m[srcMid] << srcEndBitpos;
						srcMidBits |= (uint)m[srcMid] << srcMidBitpos;
					}
				}
				else
				{
					var v = U16( m, srcEnd - 2 );
					srcEndBits |= (((v >> 8) | (v << 8)) & 0xffff) << srcEndBitpos;
					srcMidBits |= U16( m, srcMid ) << srcMidBitpos;
				}
				k = codes[(int)srcEndBits & 0x7FF];
				n = k >> 8;
				m[dst++] = (byte)k;
				srcEndBitpos -= n;
				srcEndBits >>= n;
				srcEnd -= (7 - srcEndBitpos) >> 3;
				srcEndBitpos &= 7;
				if ( dst < dstEnd )
				{
					k = codes[(int)srcMidBits & 0x7FF];
					n = k >> 8;
					m[dst++] = (byte)k;
					srcMidBitpos -= n;
					srcMidBits >>= n;
					srcMid += (7 - srcMidBitpos) >> 3;
					srcMidBitpos &= 7;
				}
			}
			if ( src > srcMid || srcMid > srcEnd )
				return false;
		}
		if ( src != srcMidOrg || srcEnd != srcMid )
			return false;
		return true;
	}

	private int HuffReadCodeLengthsOld( ref BitReader bits, byte[] syms, uint[] codePrefix )
	{
		if ( ReadBitNoRefill( ref bits ) != 0 )
		{
			int n, sym = 0, codelen, numSymbols = 0;
			var avgBitsX4 = 32;
			var forcedBits = ReadBitsNoRefill( ref bits, 2 );

			var thresForValidGammaBits = 1u << (31 - (int)(20u >> forcedBits));
			var skipInitialZeros = ReadBit( ref bits ) != 0;
			do
			{
				if ( !skipInitialZeros )
				{
					// Run of zeros
					if ( (bits.Bits & 0xff000000) == 0 )
						return -1;
					sym += ReadBitsNoRefill( ref bits, 2 * (CountLeadingZeros( bits.Bits ) + 1) ) - 2 + 1;
					if ( sym >= 256 )
						break;
				}
				skipInitialZeros = false;
				Refill( ref bits );
				// Read out the gamma value for the # of symbols
				if ( (bits.Bits & 0xff000000) == 0 )
					return -1;
				n = ReadBitsNoRefill( ref bits, 2 * (CountLeadingZeros( bits.Bits ) + 1) ) - 2 + 1;
				if ( sym + n > 256 )
					return -1;
				Refill( ref bits );
				numSymbols += n;
				do
				{
					if ( bits.Bits < thresForValidGammaBits )
						return -1;

					var lz = CountLeadingZeros( bits.Bits );
					var v = ReadBitsNoRefill( ref bits, lz + forcedBits + 1 ) + ((lz - 1) << forcedBits);
					codelen = (-(v & 1) ^ (v >> 1)) + ((avgBitsX4 + 2) >> 2);
					if ( codelen < 1 || codelen > 11 )
						return -1;
					avgBitsX4 = codelen + ((3 * avgBitsX4 + 2) >> 2);
					Refill( ref bits );
					syms[codePrefix[codelen]++] = (byte)sym++;
				} while ( --n != 0 );
			} while ( sym != 256 );
			return (sym == 256) && (numSymbols >= 2) ? numSymbols : -1;
		}
		else
		{
			// Sparse symbol encoding
			var numSymbols = ReadBitsNoRefill( ref bits, 8 );
			if ( numSymbols == 0 )
				return -1;
			if ( numSymbols == 1 )
			{
				syms[0] = (byte)ReadBitsNoRefill( ref bits, 8 );
			}
			else
			{
				var codelenBits = ReadBitsNoRefill( ref bits, 3 );
				if ( codelenBits > 4 )
					return -1;
				for ( var i = 0; i < numSymbols; i++ )
				{
					Refill( ref bits );
					var sym = ReadBitsNoRefill( ref bits, 8 );
					var codelen = ReadBitsNoRefillZero( ref bits, codelenBits ) + 1;
					if ( codelen > 11 )
						return -1;
					syms[codePrefix[codelen]++] = (byte)sym;
				}
			}
			return numSymbols;
		}
	}

	private static int ReadFluff( ref BitReader bits, int numSymbols )
	{
		if ( numSymbols == 256 )
			return 0;

		var x = 257 - numSymbols;
		if ( x > numSymbols )
			x = numSymbols;

		x *= 2;

		var y = (int)Bsr( (uint)(x - 1) ) + 1;

		var v = bits.Bits >> (32 - y);
		var z = (1u << y) - (uint)x;

		if ( (v >> 1) >= z )
		{
			bits.Bits <<= y;
			bits.BitPos += y;
			return (int)(v - z);
		}
		bits.Bits <<= (y - 1);
		bits.BitPos += (y - 1);
		return (int)(v >> 1);
	}

	private struct BitReader2
	{
		public int P, PEnd;
		public uint BitPos;
	}

	private bool DecodeGolombRiceLengths( byte[] dst, int size, ref BitReader2 br )
	{
		int p = br.P, pEnd = br.PEnd;
		var d = 0;
		var dEnd = size;
		if ( p >= pEnd )
			return false;

		var count = -(int)br.BitPos;
		var v = (uint)(m[p++] & (255 >> (int)br.BitPos));
		for ( ; ; )
		{
			if ( v == 0 )
			{
				count += 8;
			}
			else
			{
				var x = RiceCodeBits2Value[v];
				BinaryPrimitives.WriteUInt32LittleEndian( dst.AsSpan( d ), (uint)count + (x & 0x0f0f0f0f) );
				BinaryPrimitives.WriteUInt32LittleEndian( dst.AsSpan( d + 4 ), (x >> 4) & 0x0f0f0f0f );
				d += RiceCodeBits2Len[v];
				if ( d >= dEnd )
					break;
				count = (int)(x >> 28);
			}
			if ( p >= pEnd )
				return false;
			v = m[p++];
		}
		// went too far, step back
		if ( d > dEnd )
		{
			var n = d - dEnd;
			do v &= (v - 1); while ( --n != 0 );
		}
		// step back if byte not finished
		uint bitpos = 0;
		if ( (v & 1) == 0 )
		{
			p--;
			var q = Bsf( v );
			bitpos = 8 - q;
		}
		br.P = p;
		br.BitPos = bitpos;
		return true;
	}

	private bool DecodeGolombRiceBits( byte[] dst, int size, int bitcount, ref BitReader2 br )
	{
		if ( bitcount == 0 )
			return true;
		var d = 0;
		var dEnd = size;
		var p = br.P;
		var bitpos = (int)br.BitPos;

		var bitsRequired = (uint)(bitpos + bitcount * size);
		var bytesRequired = (bitsRequired + 7) >> 3;
		if ( bytesRequired > br.PEnd - p )
			return false;

		br.P = p + (int)(bitsRequired >> 3);
		br.BitPos = bitsRequired & 7;

		var bak = BinaryPrimitives.ReadUInt64LittleEndian( dst.AsSpan( dEnd ) );

		if ( bitcount < 2 )
		{
			do
			{
				ulong bits = (byte)(U32BE( p ) >> (24 - bitpos));
				p += 1;
				bits = (bits | (bits << 28)) & 0xF0000000FUL;
				bits = (bits | (bits << 14)) & 0x3000300030003UL;
				bits = (bits | (bits << 7)) & 0x0101010101010101UL;
				var cur = BinaryPrimitives.ReadUInt64LittleEndian( dst.AsSpan( d ) );
				BinaryPrimitives.WriteUInt64LittleEndian( dst.AsSpan( d ), cur * 2 + BinaryPrimitives.ReverseEndianness( bits ) );
				d += 8;
			} while ( d < dEnd );
		}
		else if ( bitcount == 2 )
		{
			do
			{
				ulong bits = (ushort)(U32BE( p ) >> (16 - bitpos));
				p += 2;
				bits = (bits | (bits << 24)) & 0xFF000000FFUL;
				bits = (bits | (bits << 12)) & 0xF000F000F000FUL;
				bits = (bits | (bits << 6)) & 0x0303030303030303UL;
				var cur = BinaryPrimitives.ReadUInt64LittleEndian( dst.AsSpan( d ) );
				BinaryPrimitives.WriteUInt64LittleEndian( dst.AsSpan( d ), cur * 4 + BinaryPrimitives.ReverseEndianness( bits ) );
				d += 8;
			} while ( d < dEnd );
		}
		else
		{
			do
			{
				ulong bits = (U32BE( p ) >> (8 - bitpos)) & 0xffffff;
				p += 3;
				bits = (bits | (bits << 20)) & 0xFFF00000FFFUL;
				bits = (bits | (bits << 10)) & 0x3F003F003F003FUL;
				bits = (bits | (bits << 5)) & 0x0707070707070707UL;
				var cur = BinaryPrimitives.ReadUInt64LittleEndian( dst.AsSpan( d ) );
				BinaryPrimitives.WriteUInt64LittleEndian( dst.AsSpan( d ), cur * 8 + BinaryPrimitives.ReverseEndianness( bits ) );
				d += 8;
			} while ( d < dEnd );
		}
		BinaryPrimitives.WriteUInt64LittleEndian( dst.AsSpan( dEnd ), bak );
		return true;
	}

	private struct HuffRange
	{
		public int Symbol, Num;
	}

	private int HuffConvertToRanges( HuffRange[] range, int numSymbols, int P, byte[] symlenArr, int symlen, ref BitReader bits )
	{
		int numRanges = P >> 1, v, symIdx = 0;

		if ( (P & 1) != 0 )
		{
			Refill( ref bits );
			v = symlenArr[symlen++];
			if ( v >= 8 )
				return -1;
			symIdx = ReadBitsNoRefill( ref bits, v + 1 ) + (1 << (v + 1)) - 1;
		}
		var symsUsed = 0;

		for ( var i = 0; i < numRanges; i++ )
		{
			Refill( ref bits );
			v = symlenArr[symlen];
			if ( v >= 9 )
				return -1;
			var num = ReadBitsNoRefillZero( ref bits, v ) + (1 << v);
			v = symlenArr[symlen + 1];
			if ( v >= 8 )
				return -1;
			var space = ReadBitsNoRefill( ref bits, v + 1 ) + (1 << (v + 1)) - 1;
			range[i].Symbol = symIdx;
			range[i].Num = num;
			symsUsed += num;
			symIdx += num + space;
			symlen += 2;
		}

		if ( symIdx >= 256 || symsUsed >= numSymbols || symIdx + numSymbols - symsUsed > 256 )
			return -1;

		range[numRanges].Symbol = symIdx;
		range[numRanges].Num = numSymbols - symsUsed;

		return numRanges + 1;
	}

	private int HuffReadCodeLengthsNew( ref BitReader bits, byte[] syms, uint[] codePrefix )
	{
		var forcedBits = ReadBitsNoRefill( ref bits, 2 );
		var numSymbols = ReadBitsNoRefill( ref bits, 8 ) + 1;
		var fluff = ReadFluff( ref bits, numSymbols );

		var codeLen = new byte[512 + 32];
		var br2 = new BitReader2
		{
			BitPos = (uint)((bits.BitPos - 24) & 7),
			PEnd = bits.PEnd,
			P = bits.P - (int)((uint)(24 - bits.BitPos + 7) >> 3),
		};

		if ( !DecodeGolombRiceLengths( codeLen, numSymbols + fluff, ref br2 ) )
			return -1;
		Array.Clear( codeLen, numSymbols + fluff, 16 );
		if ( !DecodeGolombRiceBits( codeLen, numSymbols, forcedBits, ref br2 ) )
			return -1;

		// Reset the bits decoder.
		bits.BitPos = 24;
		bits.P = br2.P;
		bits.Bits = 0;
		Refill( ref bits );
		bits.Bits <<= (int)br2.BitPos;
		bits.BitPos += (int)br2.BitPos;

		uint runningSum = 0x1e;
		for ( var i = 0; i < numSymbols; i++ )
		{
			int v = codeLen[i];
			v = -(v & 1) ^ (v >> 1);
			codeLen[i] = (byte)(v + (int)(runningSum >> 2) + 1);
			if ( codeLen[i] < 1 || codeLen[i] > 11 )
				return -1;
			runningSum += (uint)v;
		}

		var range = new HuffRange[128];
		var ranges = HuffConvertToRanges( range, numSymbols, fluff, codeLen, numSymbols, ref bits );
		if ( ranges <= 0 )
			return -1;

		var cp = 0;
		for ( var i = 0; i < ranges; i++ )
		{
			var sym = range[i].Symbol;
			var n = range[i].Num;
			do
			{
				syms[codePrefix[codeLen[cp++]]++] = (byte)sym++;
			} while ( --n != 0 );
		}

		return numSymbols;
	}

	private static bool HuffMakeLut( uint[] prefixOrg, uint[] prefixCur, byte[] bits2len, byte[] bits2sym, byte[] syms )
	{
		uint currslot = 0;
		for ( uint i = 1; i < 11; i++ )
		{
			var start = prefixOrg[i];
			var count = prefixCur[i] - start;
			if ( count != 0 )
			{
				var stepsize = 1u << (int)(11 - i);
				var numToSet = count << (int)(11 - i);
				if ( currslot + numToSet > 2048 )
					return false;
				bits2len.AsSpan( (int)currslot, (int)numToSet ).Fill( (byte)i );

				var p = currslot;
				for ( uint j = 0; j != count; j++, p += stepsize )
					bits2sym.AsSpan( (int)p, (int)stepsize ).Fill( syms[start + j] );
				currslot += numToSet;
			}
		}
		if ( prefixCur[11] - prefixOrg[11] != 0 )
		{
			var numToSet = prefixCur[11] - prefixOrg[11];
			if ( currslot + numToSet > 2048 )
				return false;
			bits2len.AsSpan( (int)currslot, (int)numToSet ).Fill( 11 );
			Array.Copy( syms, (int)prefixOrg[11], bits2sym, (int)currslot, (int)numToSet );
			currslot += numToSet;
		}
		return currslot == 2048;
	}

	// ---------------------------------------------------------------- multi array, recursive, RLE

	private int DecodeMultiArray( int src, int srcEnd, int dst, int dstEnd, int[] arrayData, int[] arrayLens, int arrayCount,
		out int totalSizeOut, bool forceMemmove, int scratch, int scratchEnd )
	{
		var srcOrg = src;
		totalSizeOut = 0;

		if ( srcEnd - src < 4 )
			return -1;

		int decodedSize;
		int numArraysInFile = m[src++];
		if ( (numArraysInFile & 0x80) == 0 )
			return -1;
		numArraysInFile &= 0x3f;

		if ( dst == scratch )
		{
			scratch += (scratchEnd - scratch - 0xc000) >> 1;
			dstEnd = scratch;
		}

		var totalSize = 0;

		if ( numArraysInFile == 0 )
		{
			for ( var i = 0; i < arrayCount; i++ )
			{
				var chunkDst = dst;
				var dec = DecodeBytes( ref chunkDst, src, srcEnd, out decodedSize, dstEnd - dst, forceMemmove, scratch, scratchEnd );
				if ( dec < 0 )
					return -1;
				dst += decodedSize;
				arrayLens[i] = decodedSize;
				arrayData[i] = chunkDst;
				src += dec;
				totalSize += decodedSize;
			}
			totalSizeOut = totalSize;
			return src - srcOrg;
		}

		var entropyArrayData = new int[32];
		var entropyArraySize = new int[32];

		var scratchCur = scratch;

		for ( var i = 0; i < numArraysInFile; i++ )
		{
			var chunkDst = scratchCur;
			var dec = DecodeBytes( ref chunkDst, src, srcEnd, out decodedSize, scratchEnd - scratchCur, forceMemmove, scratchCur, scratchEnd );
			if ( dec < 0 )
				return -1;
			entropyArrayData[i] = chunkDst;
			entropyArraySize[i] = decodedSize;
			scratchCur += decodedSize;
			totalSize += decodedSize;
			src += dec;
		}
		totalSizeOut = totalSize;

		if ( srcEnd - src < 3 )
			return -1;

		var Q = (int)U16( src );
		src += 2;

		if ( GetBlockSize( src, srcEnd, out var outSize, totalSize ) < 0 )
			return -1;
		var numIndexes = outSize;

		var numLens = numIndexes - arrayCount;
		if ( numLens < 1 )
			return -1;

		if ( scratchEnd - scratchCur < numIndexes )
			return -1;
		var intervalLenlog2 = scratchCur;
		scratchCur += numIndexes;

		if ( scratchEnd - scratchCur < numIndexes )
			return -1;
		var intervalIndexes = scratchCur;
		scratchCur += numIndexes;

		if ( (Q & 0x8000) != 0 )
		{
			var n = DecodeBytes( ref intervalIndexes, src, srcEnd, out var sizeOut, numIndexes, false, scratchCur, scratchEnd );
			if ( n < 0 || sizeOut != numIndexes )
				return -1;
			src += n;

			for ( var i = 0; i < numIndexes; i++ )
			{
				int t = m[intervalIndexes + i];
				m[intervalLenlog2 + i] = (byte)(t >> 4);
				m[intervalIndexes + i] = (byte)(t & 0xF);
			}

			numLens = numIndexes;
		}
		else
		{
			var lenlog2Chunksize = numIndexes - arrayCount;

			var n = DecodeBytes( ref intervalIndexes, src, srcEnd, out var sizeOut, numIndexes, false, scratchCur, scratchEnd );
			if ( n < 0 || sizeOut != numIndexes )
				return -1;
			src += n;

			n = DecodeBytes( ref intervalLenlog2, src, srcEnd, out sizeOut, lenlog2Chunksize, false, scratchCur, scratchEnd );
			if ( n < 0 || sizeOut != lenlog2Chunksize )
				return -1;
			src += n;

			for ( var i = 0; i < lenlog2Chunksize; i++ )
				if ( m[intervalLenlog2 + i] > 16 )
					return -1;
		}

		if ( scratchEnd - scratchCur < 4 )
			return -1;

		scratchCur = (scratchCur + 3) & ~3;
		if ( scratchEnd - scratchCur < numLens * 4 )
			return -1;
		var decodedIntervals = new int[numLens + 1];

		var varbitsComplen = Q & 0x3FFF;
		if ( srcEnd - src < varbitsComplen )
			return -1;

		var f = src;
		uint bitsF = 0;
		var bitposF = 24;

		var srcEndActual = src + varbitsComplen;

		var b = srcEndActual;
		uint bitsB = 0;
		var bitposB = 24;

		int ii;
		for ( ii = 0; ii + 2 <= numLens; ii += 2 )
		{
			bitsF |= U32BE( f ) >> (24 - bitposF);
			f += (bitposF + 7) >> 3;

			bitsB |= U32( b - 4 ) >> (24 - bitposB);
			b -= (bitposB + 7) >> 3;

			int numbitsF = m[intervalLenlog2 + ii + 0];
			int numbitsB = m[intervalLenlog2 + ii + 1];

			bitsF = BitOperations.RotateLeft( bitsF | 1, numbitsF );
			bitposF += numbitsF - 8 * ((bitposF + 7) >> 3);

			bitsB = BitOperations.RotateLeft( bitsB | 1, numbitsB );
			bitposB += numbitsB - 8 * ((bitposB + 7) >> 3);

			var valueF = (int)(bitsF & BitMask( numbitsF ));
			bitsF &= ~BitMask( numbitsF );

			var valueB = (int)(bitsB & BitMask( numbitsB ));
			bitsB &= ~BitMask( numbitsB );

			decodedIntervals[ii + 0] = valueF;
			decodedIntervals[ii + 1] = valueB;
		}

		// read final one since above loop reads 2
		if ( ii < numLens )
		{
			bitsF |= U32BE( f ) >> (24 - bitposF);
			int numbitsF = m[intervalLenlog2 + ii];
			bitsF = BitOperations.RotateLeft( bitsF | 1, numbitsF );
			var valueF = (int)(bitsF & BitMask( numbitsF ));
			decodedIntervals[ii + 0] = valueF;
		}

		if ( m[intervalIndexes + numIndexes - 1] != 0 )
			return -1;

		int indi = 0, leni = 0, source;
		var incrementLeni = (Q & 0x8000) != 0 ? 1 : 0;

		for ( var arri = 0; arri < arrayCount; arri++ )
		{
			arrayData[arri] = dst;
			if ( indi >= numIndexes )
				return -1;

			while ( (source = m[intervalIndexes + indi++]) != 0 )
			{
				if ( source > numArraysInFile )
					return -1;
				if ( leni >= numLens )
					return -1;
				var curLen = decodedIntervals[leni++];
				var bytesLeft = entropyArraySize[source - 1];
				if ( curLen > bytesLeft || curLen > dstEnd - dst )
					return -1;
				var blksrc = entropyArrayData[source - 1];
				entropyArraySize[source - 1] -= curLen;
				entropyArrayData[source - 1] += curLen;
				var dstx = dst;
				dst += curLen;
				Memmove( dstx, blksrc, curLen );
			}
			leni += incrementLeni;
			arrayLens[arri] = dst - arrayData[arri];
		}

		if ( indi != numIndexes || leni != numLens )
			return -1;

		for ( var i = 0; i < numArraysInFile; i++ )
		{
			if ( entropyArraySize[i] != 0 )
				return -1;
		}
		return srcEndActual - srcOrg;
	}

	private static uint BitMask( int n ) => (uint)((2UL << n) - 1);

	private int DecodeRecursive( int src, int srcSize, int output, int outputSize, int scratch, int scratchEnd )
	{
		var srcOrg = src;
		var outputEnd = output + outputSize;
		var srcEnd = src + srcSize;

		if ( srcSize < 6 )
			return -1;

		var n = m[src] & 0x7f;
		if ( n < 2 )
			return -1;

		if ( (m[src] & 0x80) == 0 )
		{
			src++;
			do
			{
				var dec = DecodeBytes( ref output, src, srcEnd, out var decodedSize, outputEnd - output, true, scratch, scratchEnd );
				if ( dec < 0 )
					return -1;
				output += decodedSize;
				src += dec;
			} while ( --n != 0 );
			if ( output != outputEnd )
				return -1;
			return src - srcOrg;
		}
		else
		{
			var arrayData = new int[1];
			var arrayLen = new int[1];
			var dec = DecodeMultiArray( src, srcEnd, output, outputEnd, arrayData, arrayLen, 1, out var decodedSize, true, scratch, scratchEnd );
			if ( dec < 0 )
				return -1;
			output += decodedSize;
			if ( output != outputEnd )
				return -1;
			return dec;
		}
	}

	private int DecodeRLE( int src, int srcSize, int dst, int dstSize, int scratch, int scratchEnd )
	{
		if ( srcSize <= 1 )
		{
			if ( srcSize != 1 )
				return -1;
			Memset( dst, m[src], dstSize );
			return 1;
		}
		var dstEnd = dst + dstSize;
		int cmdPtr = src + 1, cmdPtrEnd = src + srcSize;
		if ( m[src] != 0 )
		{
			var dstPtr = scratch;
			var n = DecodeBytes( ref dstPtr, src, src + srcSize, out var decSize, scratchEnd - scratch, true, scratch, scratchEnd );
			if ( n <= 0 )
				return -1;
			var cmdLen = srcSize - n + decSize;
			if ( cmdLen > scratchEnd - scratch )
				return -1;
			Memmove( dstPtr + decSize, src + n, srcSize - n );
			cmdPtr = dstPtr;
			cmdPtrEnd = dstPtr + cmdLen;
		}

		byte rleByte = 0;

		while ( cmdPtr < cmdPtrEnd )
		{
			uint cmd = m[cmdPtrEnd - 1];
			if ( cmd - 1 >= 0x2f )
			{
				cmdPtrEnd--;
				var bytesToCopy = (int)((uint.MaxValue - cmd) & 0xF);
				var bytesToRle = (int)(cmd >> 4);
				if ( dstEnd - dst < bytesToCopy + bytesToRle || cmdPtrEnd - cmdPtr < bytesToCopy )
					return -1;
				Memmove( dst, cmdPtr, bytesToCopy );
				cmdPtr += bytesToCopy;
				dst += bytesToCopy;
				Memset( dst, rleByte, bytesToRle );
				dst += bytesToRle;
			}
			else if ( cmd >= 0x10 )
			{
				var data = U16( cmdPtrEnd - 2 ) - 4096;
				cmdPtrEnd -= 2;
				var bytesToCopy = (int)(data & 0x3F);
				var bytesToRle = (int)(data >> 6);
				if ( dstEnd - dst < bytesToCopy + bytesToRle || cmdPtrEnd - cmdPtr < bytesToCopy )
					return -1;
				Memmove( dst, cmdPtr, bytesToCopy );
				cmdPtr += bytesToCopy;
				dst += bytesToCopy;
				Memset( dst, rleByte, bytesToRle );
				dst += bytesToRle;
			}
			else if ( cmd == 1 )
			{
				rleByte = m[cmdPtr++];
				cmdPtrEnd--;
			}
			else if ( cmd >= 9 )
			{
				var bytesToRle = (int)((U16( cmdPtrEnd - 2 ) - 0x8ff) * 128);
				cmdPtrEnd -= 2;
				if ( dstEnd - dst < bytesToRle )
					return -1;
				Memset( dst, rleByte, bytesToRle );
				dst += bytesToRle;
			}
			else
			{
				var bytesToCopy = (int)((U16( cmdPtrEnd - 2 ) - 511) * 64);
				cmdPtrEnd -= 2;
				if ( cmdPtrEnd - cmdPtr < bytesToCopy || dstEnd - dst < bytesToCopy )
					return -1;
				Memmove( dst, cmdPtr, bytesToCopy );
				dst += bytesToCopy;
				cmdPtr += bytesToCopy;
			}
		}
		if ( cmdPtrEnd != cmdPtr )
			return -1;

		if ( dst != dstEnd )
			return -1;

		return srcSize;
	}

	// ---------------------------------------------------------------- tANS

	private sealed class TansData
	{
		public int AUsed, BUsed;
		public readonly byte[] A = new byte[257];
		public readonly uint[] B = new uint[257];
	}

	private struct TansLutEnt
	{
		public uint X;
		public byte BitsX;
		public byte Symbol;
		public ushort W;
	}

	private bool TansDecodeTable( ref BitReader bits, int lBits, TansData tansData )
	{
		Refill( ref bits );
		if ( ReadBitNoRefill( ref bits ) != 0 )
		{
			var Q = ReadBitsNoRefill( ref bits, 3 );
			var numSymbols = ReadBitsNoRefill( ref bits, 8 ) + 1;
			if ( numSymbols < 2 )
				return false;
			var fluff = ReadFluff( ref bits, numSymbols );
			var totalRiceValues = fluff + numSymbols;
			var rice = new byte[512 + 32];

			var br2 = new BitReader2
			{
				P = bits.P - (int)((uint)(24 - bits.BitPos + 7) >> 3),
				PEnd = bits.PEnd,
				BitPos = (uint)((bits.BitPos - 24) & 7),
			};

			if ( !DecodeGolombRiceLengths( rice, totalRiceValues, ref br2 ) )
				return false;
			Array.Clear( rice, totalRiceValues, 16 );

			bits.BitPos = 24;
			bits.P = br2.P;
			bits.Bits = 0;
			Refill( ref bits );
			bits.Bits <<= (int)br2.BitPos;
			bits.BitPos += (int)br2.BitPos;

			var range = new HuffRange[133];
			fluff = HuffConvertToRanges( range, numSymbols, fluff, rice, numSymbols, ref bits );
			if ( fluff < 0 )
				return false;

			Refill( ref bits );

			var L = 1u << lBits;
			var curRice = 0;
			var average = 6;
			var somesum = 0;
			int a = 0, b = 0;

			for ( var ri = 0; ri < fluff; ri++ )
			{
				var symbol = range[ri].Symbol;
				var num = range[ri].Num;
				do
				{
					Refill( ref bits );

					var nextra = Q + rice[curRice++];
					if ( nextra > 15 )
						return false;
					var v = ReadBitsNoRefillZero( ref bits, nextra ) + (1 << nextra) - (1 << Q);

					var averageDiv4 = average >> 2;
					var limit = 2 * averageDiv4;
					if ( v <= limit )
						v = averageDiv4 + (-(v & 1) ^ (int)((uint)v >> 1));
					if ( limit > v )
						limit = v;
					v += 1;
					average += limit - averageDiv4;
					tansData.A[a] = (byte)symbol;
					tansData.B[b] = (uint)((symbol << 16) + v);
					a += v == 1 ? 1 : 0;
					b += v >= 2 ? 1 : 0;
					somesum += v;
					symbol += 1;
				} while ( --num != 0 );
			}
			tansData.AUsed = a;
			tansData.BUsed = b;
			if ( somesum != L )
				return false;

			return true;
		}
		else
		{
			var seen = new bool[256];
			var L = 1u << lBits;

			var count = ReadBitsNoRefill( ref bits, 3 ) + 1;

			var bitsPerSym = (int)Bsr( (uint)lBits ) + 1;
			var maxDeltaBits = ReadBitsNoRefill( ref bits, bitsPerSym );

			if ( maxDeltaBits == 0 || maxDeltaBits > lBits )
				return false;

			int a = 0, b = 0;
			var weight = 0;
			var totalWeights = 0;

			do
			{
				Refill( ref bits );

				var sym = ReadBitsNoRefill( ref bits, 8 );
				if ( seen[sym] )
					return false;

				var delta = ReadBitsNoRefill( ref bits, maxDeltaBits );

				weight += delta;

				if ( weight == 0 )
					return false;

				seen[sym] = true;
				if ( weight == 1 )
					tansData.A[a++] = (byte)sym;
				else
					tansData.B[b++] = (uint)((sym << 16) + weight);

				totalWeights += weight;
			} while ( --count != 0 );

			Refill( ref bits );

			var lastSym = ReadBitsNoRefill( ref bits, 8 );
			if ( seen[lastSym] )
				return false;

			if ( L - totalWeights < weight || L - totalWeights <= 1 )
				return false;

			tansData.B[b++] = (uint)((lastSym << 16) + (int)(L - totalWeights));

			tansData.AUsed = a;
			tansData.BUsed = b;

			Array.Sort( tansData.A, 0, a );
			Array.Sort( tansData.B, 0, b );
			return true;
		}
	}

	private static void TansInitLut( TansData tansData, int lBits, TansLutEnt[] lut )
	{
		var pointers = new int[4];

		var L = 1 << lBits;
		var aUsed = tansData.AUsed;

		var slotsLeftToAlloc = (uint)(L - aUsed);

		var sa = slotsLeftToAlloc >> 2;
		pointers[0] = 0;
		var sb = sa + ((slotsLeftToAlloc & 3) > 0 ? 1u : 0u);
		pointers[1] = (int)sb;
		sb += sa + ((slotsLeftToAlloc & 3) > 1 ? 1u : 0u);
		pointers[2] = (int)sb;
		sb += sa + ((slotsLeftToAlloc & 3) > 2 ? 1u : 0u);
		pointers[3] = (int)sb;

		// Setup the single entrys with weight=1
		{
			var singles = (int)slotsLeftToAlloc;
			var le = new TansLutEnt { W = 0, BitsX = (byte)lBits, X = (1u << lBits) - 1 };
			for ( var i = 0; i < aUsed; i++ )
			{
				lut[singles + i] = le;
				lut[singles + i].Symbol = tansData.A[i];
			}
		}

		// Setup the entrys with weight >= 2
		var weightsSum = 0;
		for ( var i = 0; i < tansData.BUsed; i++ )
		{
			var weight = (int)(tansData.B[i] & 0xffff);
			var symbol = (int)(tansData.B[i] >> 16);
			if ( weight > 4 )
			{
				var symBits = (int)Bsr( (uint)weight );
				var Z = lBits - symBits;
				var le = new TansLutEnt
				{
					Symbol = (byte)symbol,
					BitsX = (byte)Z,
					X = (1u << Z) - 1,
					W = (ushort)((L - 1) & (weight << Z)),
				};
				var whatToAdd = 1 << Z;
				var X = (1 << (symBits + 1)) - weight;

				for ( var j = 0; j < 4; j++ )
				{
					var dst = pointers[j];

					var Y = (weight + ((weightsSum - j - 1) & 3)) >> 2;
					if ( X >= Y )
					{
						for ( var n = Y; n != 0; n-- )
						{
							lut[dst++] = le;
							le.W = (ushort)(le.W + whatToAdd);
						}
						X -= Y;
					}
					else
					{
						for ( var n = X; n != 0; n-- )
						{
							lut[dst++] = le;
							le.W = (ushort)(le.W + whatToAdd);
						}
						Z--;

						whatToAdd >>= 1;
						le.BitsX = (byte)Z;
						le.W = 0;
						le.X >>= 1;
						for ( var n = Y - X; n != 0; n-- )
						{
							lut[dst++] = le;
							le.W = (ushort)(le.W + whatToAdd);
						}
						X = weight;
					}
					pointers[j] = dst;
				}
			}
			else
			{
				var bitsMask = (uint)(((1 << weight) - 1) << (weightsSum & 3));
				bitsMask |= bitsMask >> 4;
				int n = weight, ww = weight;
				do
				{
					var idx = (int)Bsf( bitsMask );
					bitsMask &= bitsMask - 1;
					var dst = pointers[idx]++;
					lut[dst].Symbol = (byte)symbol;
					var weightBits = (int)Bsr( (uint)ww );
					lut[dst].BitsX = (byte)(lBits - weightBits);
					lut[dst].X = (1u << (lBits - weightBits)) - 1;
					lut[dst].W = (ushort)((L - 1) & (ww++ << (lBits - weightBits)));
				} while ( --n != 0 );
			}
			weightsSum += weight;
		}
	}

	private int DecodeTans( int src, int srcSize, int dst, int dstSize, int scratch, int scratchEnd )
	{
		if ( srcSize < 8 || dstSize < 5 )
			return -1;

		var srcEnd = src + srcSize;

		var br = new BitReader { BitPos = 24, Bits = 0, P = src, PEnd = srcEnd };
		Refill( ref br );

		// reserved bit
		if ( ReadBitNoRefill( ref br ) != 0 )
			return -1;

		var lBits = ReadBitsNoRefill( ref br, 2 ) + 8;

		var tansData = new TansData();
		if ( !TansDecodeTable( ref br, lBits, tansData ) )
			return -1;

		src = br.P - (24 - br.BitPos) / 8;

		if ( src >= srcEnd )
			return -1;

		var lutSpaceRequired = ((8 << lBits) + 15) & ~15;
		if ( lutSpaceRequired > scratchEnd - scratch )
			return -1;

		var lut = new TansLutEnt[1 << lBits];
		TansInitLut( tansData, lBits, lut );

		var dstEnd = dst + dstSize - 5;

		// Read out the initial state
		var lMask = (1u << lBits) - 1;
		var bitsF = U32( src );
		src += 4;
		var bitsB = U32BE( srcEnd - 4 );
		srcEnd -= 4;
		int bitposF = 32, bitposB = 32;

		var state0 = bitsF & lMask;
		var state1 = bitsB & lMask;
		bitsF >>= lBits; bitposF -= lBits;
		bitsB >>= lBits; bitposB -= lBits;

		var state2 = bitsF & lMask;
		var state3 = bitsB & lMask;
		bitsF >>= lBits; bitposF -= lBits;
		bitsB >>= lBits; bitposB -= lBits;

		bitsF |= U32( src ) << bitposF;
		src += (31 - bitposF) >> 3;
		bitposF |= 24;

		var state4 = bitsF & lMask;
		bitsF >>= lBits; bitposF -= lBits;

		var ptrF = src - (bitposF >> 3);
		bitposF &= 7;
		var ptrB = srcEnd + (bitposB >> 3);
		bitposB &= 7;

		if ( ptrF > ptrB )
			return -1;

		if ( dst < dstEnd )
		{
			for ( ; ; )
			{
				TansLutEnt e;
				bitsF |= U32( ptrF ) << bitposF; ptrF += (31 - bitposF) >> 3; bitposF |= 24;
				e = lut[state0]; m[dst++] = e.Symbol; bitposF -= e.BitsX; state0 = (bitsF & e.X) + e.W; bitsF >>= e.BitsX; if ( dst >= dstEnd ) break;
				e = lut[state1]; m[dst++] = e.Symbol; bitposF -= e.BitsX; state1 = (bitsF & e.X) + e.W; bitsF >>= e.BitsX; if ( dst >= dstEnd ) break;
				bitsF |= U32( ptrF ) << bitposF; ptrF += (31 - bitposF) >> 3; bitposF |= 24;
				e = lut[state2]; m[dst++] = e.Symbol; bitposF -= e.BitsX; state2 = (bitsF & e.X) + e.W; bitsF >>= e.BitsX; if ( dst >= dstEnd ) break;
				e = lut[state3]; m[dst++] = e.Symbol; bitposF -= e.BitsX; state3 = (bitsF & e.X) + e.W; bitsF >>= e.BitsX; if ( dst >= dstEnd ) break;
				bitsF |= U32( ptrF ) << bitposF; ptrF += (31 - bitposF) >> 3; bitposF |= 24;
				e = lut[state4]; m[dst++] = e.Symbol; bitposF -= e.BitsX; state4 = (bitsF & e.X) + e.W; bitsF >>= e.BitsX; if ( dst >= dstEnd ) break;

				bitsB |= U32BE( ptrB - 4 ) << bitposB; ptrB -= (31 - bitposB) >> 3; bitposB |= 24;
				e = lut[state0]; m[dst++] = e.Symbol; bitposB -= e.BitsX; state0 = (bitsB & e.X) + e.W; bitsB >>= e.BitsX; if ( dst >= dstEnd ) break;
				e = lut[state1]; m[dst++] = e.Symbol; bitposB -= e.BitsX; state1 = (bitsB & e.X) + e.W; bitsB >>= e.BitsX; if ( dst >= dstEnd ) break;
				bitsB |= U32BE( ptrB - 4 ) << bitposB; ptrB -= (31 - bitposB) >> 3; bitposB |= 24;
				e = lut[state2]; m[dst++] = e.Symbol; bitposB -= e.BitsX; state2 = (bitsB & e.X) + e.W; bitsB >>= e.BitsX; if ( dst >= dstEnd ) break;
				e = lut[state3]; m[dst++] = e.Symbol; bitposB -= e.BitsX; state3 = (bitsB & e.X) + e.W; bitsB >>= e.BitsX; if ( dst >= dstEnd ) break;
				bitsB |= U32BE( ptrB - 4 ) << bitposB; ptrB -= (31 - bitposB) >> 3; bitposB |= 24;
				e = lut[state4]; m[dst++] = e.Symbol; bitposB -= e.BitsX; state4 = (bitsB & e.X) + e.W; bitsB >>= e.BitsX; if ( dst >= dstEnd ) break;
			}
		}

		if ( ptrB - ptrF + (bitposF >> 3) + (bitposB >> 3) != 0 )
			return -1;

		var statesOr = state0 | state1 | state2 | state3 | state4;
		if ( (statesOr & ~0xFFu) != 0 )
			return -1;

		m[dstEnd + 0] = (byte)state0;
		m[dstEnd + 1] = (byte)state1;
		m[dstEnd + 2] = (byte)state2;
		m[dstEnd + 3] = (byte)state3;
		m[dstEnd + 4] = (byte)state4;
		return srcSize;
	}

	// ---------------------------------------------------------------- tables

	private static readonly uint[] RiceCodeBits2Value =
	{
		0x80000000, 0x00000007, 0x10000006, 0x00000006, 0x20000005, 0x00000105, 0x10000005, 0x00000005,
		0x30000004, 0x00000204, 0x10000104, 0x00000104, 0x20000004, 0x00010004, 0x10000004, 0x00000004,
		0x40000003, 0x00000303, 0x10000203, 0x00000203, 0x20000103, 0x00010103, 0x10000103, 0x00000103,
		0x30000003, 0x00020003, 0x10010003, 0x00010003, 0x20000003, 0x01000003, 0x10000003, 0x00000003,
		0x50000002, 0x00000402, 0x10000302, 0x00000302, 0x20000202, 0x00010202, 0x10000202, 0x00000202,
		0x30000102, 0x00020102, 0x10010102, 0x00010102, 0x20000102, 0x01000102, 0x10000102, 0x00000102,
		0x40000002, 0x00030002, 0x10020002, 0x00020002, 0x20010002, 0x01010002, 0x10010002, 0x00010002,
		0x30000002, 0x02000002, 0x11000002, 0x01000002, 0x20000002, 0x00000012, 0x10000002, 0x00000002,
		0x60000001, 0x00000501, 0x10000401, 0x00000401, 0x20000301, 0x00010301, 0x10000301, 0x00000301,
		0x30000201, 0x00020201, 0x10010201, 0x00010201, 0x20000201, 0x01000201, 0x10000201, 0x00000201,
		0x40000101, 0x00030101, 0x10020101, 0x00020101, 0x20010101, 0x01010101, 0x10010101, 0x00010101,
		0x30000101, 0x02000101, 0x11000101, 0x01000101, 0x20000101, 0x00000111, 0x10000101, 0x00000101,
		0x50000001, 0x00040001, 0x10030001, 0x00030001, 0x20020001, 0x01020001, 0x10020001, 0x00020001,
		0x30010001, 0x02010001, 0x11010001, 0x01010001, 0x20010001, 0x00010011, 0x10010001, 0x00010001,
		0x40000001, 0x03000001, 0x12000001, 0x02000001, 0x21000001, 0x01000011, 0x11000001, 0x01000001,
		0x30000001, 0x00000021, 0x10000011, 0x00000011, 0x20000001, 0x00001001, 0x10000001, 0x00000001,
		0x70000000, 0x00000600, 0x10000500, 0x00000500, 0x20000400, 0x00010400, 0x10000400, 0x00000400,
		0x30000300, 0x00020300, 0x10010300, 0x00010300, 0x20000300, 0x01000300, 0x10000300, 0x00000300,
		0x40000200, 0x00030200, 0x10020200, 0x00020200, 0x20010200, 0x01010200, 0x10010200, 0x00010200,
		0x30000200, 0x02000200, 0x11000200, 0x01000200, 0x20000200, 0x00000210, 0x10000200, 0x00000200,
		0x50000100, 0x00040100, 0x10030100, 0x00030100, 0x20020100, 0x01020100, 0x10020100, 0x00020100,
		0x30010100, 0x02010100, 0x11010100, 0x01010100, 0x20010100, 0x00010110, 0x10010100, 0x00010100,
		0x40000100, 0x03000100, 0x12000100, 0x02000100, 0x21000100, 0x01000110, 0x11000100, 0x01000100,
		0x30000100, 0x00000120, 0x10000110, 0x00000110, 0x20000100, 0x00001100, 0x10000100, 0x00000100,
		0x60000000, 0x00050000, 0x10040000, 0x00040000, 0x20030000, 0x01030000, 0x10030000, 0x00030000,
		0x30020000, 0x02020000, 0x11020000, 0x01020000, 0x20020000, 0x00020010, 0x10020000, 0x00020000,
		0x40010000, 0x03010000, 0x12010000, 0x02010000, 0x21010000, 0x01010010, 0x11010000, 0x01010000,
		0x30010000, 0x00010020, 0x10010010, 0x00010010, 0x20010000, 0x00011000, 0x10010000, 0x00010000,
		0x50000000, 0x04000000, 0x13000000, 0x03000000, 0x22000000, 0x02000010, 0x12000000, 0x02000000,
		0x31000000, 0x01000020, 0x11000010, 0x01000010, 0x21000000, 0x01001000, 0x11000000, 0x01000000,
		0x40000000, 0x00000030, 0x10000020, 0x00000020, 0x20000010, 0x00001010, 0x10000010, 0x00000010,
		0x30000000, 0x00002000, 0x10001000, 0x00001000, 0x20000000, 0x00100000, 0x10000000, 0x00000000,
	};

	private static readonly byte[] RiceCodeBits2Len =
	{
		0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4, 1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5,
		1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
		1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
		2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
		1, 2, 2, 3, 2, 3, 3, 4, 2, 3, 3, 4, 3, 4, 4, 5, 2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6,
		2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
		2, 3, 3, 4, 3, 4, 4, 5, 3, 4, 4, 5, 4, 5, 5, 6, 3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7,
		3, 4, 4, 5, 4, 5, 5, 6, 4, 5, 5, 6, 5, 6, 6, 7, 4, 5, 5, 6, 5, 6, 6, 7, 5, 6, 6, 7, 6, 7, 7, 8,
	};
}
