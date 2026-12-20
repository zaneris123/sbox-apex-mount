using System;
using System.Buffers.Binary;

namespace ApexMount.Textures;

/// <summary>
/// A BC7 (BPTC) block decoder, to 4 bytes per pixel RGBA. Follows the format's specification: 8 modes, up to 3
/// subsets with the standard partition and anchor tables, p-bits, and modes 4/5's channel rotation.
/// </summary>
public static class Bc7
{
	// Per mode: subsets, partition bits, rotation bits, index selection bits, colour bits, alpha bits,
	// per-endpoint p-bits, shared (per subset) p-bits, index bits, secondary index bits.
	static readonly byte[] Subsets = [3, 2, 3, 2, 1, 1, 1, 2];
	static readonly byte[] PartitionBits = [4, 6, 6, 6, 0, 0, 0, 6];
	static readonly byte[] RotationBits = [0, 0, 0, 0, 2, 2, 0, 0];
	static readonly byte[] SelectionBits = [0, 0, 0, 0, 1, 0, 0, 0];
	static readonly byte[] ColorBits = [4, 6, 5, 7, 5, 7, 7, 5];
	static readonly byte[] AlphaBits = [0, 0, 0, 0, 6, 8, 7, 5];
	static readonly byte[] EndpointPBits = [1, 0, 0, 1, 0, 0, 1, 1];
	static readonly byte[] SharedPBits = [0, 1, 0, 0, 0, 0, 0, 0];
	static readonly byte[] IndexBits = [3, 3, 2, 2, 2, 2, 4, 2];
	static readonly byte[] IndexBits2 = [0, 0, 0, 0, 3, 2, 0, 0];

	static readonly byte[] Weights2 = [0, 21, 43, 64];
	static readonly byte[] Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
	static readonly byte[] Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

	/// <summary>Two-subset partitions: bit i set means pixel i is in subset 1.</summary>
	static readonly ushort[] Partitions2 =
	[
		0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
		0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
		0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
		0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
	];

	/// <summary>Three-subset partitions, 16 pixels each (row by row).</summary>
	static readonly byte[] Partitions3 =
	[
		0,0,1,1,0,0,1,1,0,2,2,1,2,2,2,2, 0,0,0,1,0,0,1,1,2,2,1,1,2,2,2,1, 0,0,0,0,2,0,0,1,2,2,1,1,2,2,1,1, 0,2,2,2,0,0,2,2,0,0,1,1,0,1,1,1,
		0,0,0,0,0,0,0,0,1,1,2,2,1,1,2,2, 0,0,1,1,0,0,1,1,0,0,2,2,0,0,2,2, 0,0,2,2,0,0,2,2,1,1,1,1,1,1,1,1, 0,0,1,1,0,0,1,1,2,2,1,1,2,2,1,1,
		0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,2,2,2,2,2,2,2,2, 0,0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,
		0,1,1,2,0,1,1,2,0,1,1,2,0,1,1,2, 0,1,2,2,0,1,2,2,0,1,2,2,0,1,2,2, 0,0,1,1,0,1,1,2,1,1,2,2,1,2,2,2, 0,0,1,1,2,0,0,1,2,2,0,0,2,2,2,0,
		0,0,0,1,0,0,1,1,0,1,1,2,1,1,2,2, 0,1,1,1,0,0,1,1,2,0,0,1,2,2,0,0, 0,0,0,0,1,1,2,2,1,1,2,2,1,1,2,2, 0,0,2,2,0,0,2,2,0,0,2,2,1,1,1,1,
		0,1,1,1,0,1,1,1,0,2,2,2,0,2,2,2, 0,0,0,1,0,0,0,1,2,2,2,1,2,2,2,1, 0,0,0,0,0,0,1,1,0,1,2,2,0,1,2,2, 0,0,0,0,1,1,0,0,2,2,1,0,2,2,1,0,
		0,1,2,2,0,1,2,2,0,0,1,1,0,0,0,0, 0,0,1,2,0,0,1,2,1,1,2,2,2,2,2,2, 0,1,1,0,1,2,2,1,1,2,2,1,0,1,1,0, 0,0,0,0,0,1,1,0,1,2,2,1,1,2,2,1,
		0,0,2,2,1,1,0,2,1,1,0,2,0,0,2,2, 0,1,1,0,0,1,1,0,2,0,0,2,2,2,2,2, 0,0,1,1,0,1,2,2,0,1,2,2,0,0,1,1, 0,0,0,0,2,0,0,0,2,2,1,1,2,2,2,1,
		0,0,0,0,0,0,0,2,1,1,2,2,1,2,2,2, 0,2,2,2,0,0,2,2,0,0,1,2,0,0,1,1, 0,0,1,1,0,0,1,2,0,0,2,2,0,2,2,2, 0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,0,
		0,0,0,0,1,1,1,1,2,2,2,2,0,0,0,0, 0,1,2,0,1,2,0,1,2,0,1,2,0,1,2,0, 0,1,2,0,2,0,1,2,1,2,0,1,0,1,2,0, 0,0,1,1,2,2,0,0,1,1,2,2,0,0,1,1,
		0,0,1,1,1,1,2,2,2,2,0,0,0,0,1,1, 0,1,0,1,0,1,0,1,2,2,2,2,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,2,1,2,1,2,1, 0,0,2,2,1,1,2,2,0,0,2,2,1,1,2,2,
		0,0,2,2,0,0,1,1,0,0,2,2,0,0,1,1, 0,2,2,0,1,2,2,1,0,2,2,0,1,2,2,1, 0,1,0,1,2,2,2,2,2,2,2,2,0,1,0,1, 0,0,0,0,2,1,2,1,2,1,2,1,2,1,2,1,
		0,1,0,1,0,1,0,1,0,1,0,1,2,2,2,2, 0,2,2,2,0,1,1,1,0,2,2,2,0,1,1,1, 0,0,0,2,1,1,1,2,0,0,0,2,1,1,1,2, 0,0,0,0,2,1,1,2,2,1,1,2,2,1,1,2,
		0,2,2,2,0,1,1,1,0,1,1,1,0,2,2,2, 0,0,0,2,1,1,1,2,1,1,1,2,0,0,0,2, 0,1,1,0,0,1,1,0,0,1,1,0,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,1,2,2,1,1,2,
		0,1,1,0,0,1,1,0,2,2,2,2,2,2,2,2, 0,0,2,2,0,0,1,1,0,0,1,1,0,0,2,2, 0,0,2,2,1,1,2,2,1,1,2,2,0,0,2,2, 0,0,0,0,0,0,0,0,0,0,0,0,2,1,1,2,
		0,0,0,2,0,0,0,1,0,0,0,2,0,0,0,1, 0,2,2,2,1,2,2,2,0,2,2,2,1,2,2,2, 0,1,0,1,2,2,2,2,2,2,2,2,2,2,2,2, 0,1,1,1,2,0,1,1,2,2,0,1,2,2,2,0,
	];

	/// <summary>The anchor (first) pixel of subset 1 in two-subset partitions.</summary>
	static readonly byte[] Anchor2 =
	[
		15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
		15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
		15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6,
		6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
	];

	/// <summary>The anchor pixels of subsets 1 and 2 in three-subset partitions.</summary>
	static readonly byte[] Anchor3a =
	[
		3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3,
		3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
		8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15,
		3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
	];

	static readonly byte[] Anchor3b =
	[
		15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8,
		15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
		15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8,
		15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
	];

	/// <summary>Little-endian bit reader over a 16 byte block.</summary>
	ref struct Bits
	{
		ulong lo, hi;
		int pos;

		public Bits( ReadOnlySpan<byte> block )
		{
			lo = BinaryPrimitives.ReadUInt64LittleEndian( block );
			hi = BinaryPrimitives.ReadUInt64LittleEndian( block[8..] );
			pos = 0;
		}

		public int Position { readonly get => pos; set => pos = value; }

		public int Read( int count )
		{
			if ( count == 0 ) return 0;
			ulong v;
			if ( pos >= 64 ) v = hi >> (pos - 64);
			else if ( pos + count <= 64 ) v = lo >> pos;
			else v = (lo >> pos) | (hi << (64 - pos));
			pos += count;
			return (int)(v & ((1UL << count) - 1));
		}
	}

	/// <summary>
	/// Decodes a BC7 mip to 4 bytes per pixel (r, g, b, a). <paramref name="data"/> must hold every block.
	/// </summary>
	public static void Decode( byte[] data, byte[] dst, int width, int height )
	{
		Span<byte> block = stackalloc byte[64];
		var blocksWide = (width + 3) / 4;
		var blocksHigh = (height + 3) / 4;
		for ( var by = 0; by < blocksHigh; by++ )
		{
			for ( var bx = 0; bx < blocksWide; bx++ )
			{
				DecodeBlock( data.AsSpan( (by * blocksWide + bx) * 16, 16 ), block );
				int x0 = bx * 4, y0 = by * 4;
				var cols = Math.Min( 4, width - x0 );
				var rows = Math.Min( 4, height - y0 );
				for ( var r = 0; r < rows; r++ )
					block.Slice( r * 16, cols * 4 ).CopyTo( dst.AsSpan( ((y0 + r) * width + x0) * 4 ) );
			}
		}
	}

	/// <summary>Decodes one 16 byte block to 16 RGBA pixels (64 bytes, row by row).</summary>
	public static void DecodeBlock( ReadOnlySpan<byte> block, Span<byte> pixels )
	{
		var mode = 0;
		while ( mode < 8 && (block[0] & (1 << mode)) == 0 )
			mode++;
		if ( mode == 8 )
		{
			// Reserved: transparent black.
			pixels[..64].Clear();
			return;
		}

		var bits = new Bits( block );
		bits.Read( mode + 1 );

		int subsets = Subsets[mode];
		var partition = bits.Read( PartitionBits[mode] );
		var rotation = bits.Read( RotationBits[mode] );
		var selection = bits.Read( SelectionBits[mode] );
		int colorBits = ColorBits[mode], alphaBits = AlphaBits[mode];

		// Endpoints: [subset * 2 + end] * 4 + channel.
		Span<int> ep = stackalloc int[24];
		var endpoints = subsets * 2;
		for ( var c = 0; c < 3; c++ )
			for ( var e = 0; e < endpoints; e++ )
				ep[e * 4 + c] = bits.Read( colorBits );
		for ( var e = 0; e < endpoints; e++ )
			ep[e * 4 + 3] = alphaBits > 0 ? bits.Read( alphaBits ) : 255;

		int cBits = colorBits, aBits = alphaBits;
		if ( EndpointPBits[mode] != 0 )
		{
			for ( var e = 0; e < endpoints; e++ )
			{
				var p = bits.Read( 1 );
				for ( var c = 0; c < 3; c++ ) ep[e * 4 + c] = ep[e * 4 + c] << 1 | p;
				if ( alphaBits > 0 ) ep[e * 4 + 3] = ep[e * 4 + 3] << 1 | p;
			}
			cBits++;
			if ( alphaBits > 0 ) aBits++;
		}
		else if ( SharedPBits[mode] != 0 )
		{
			for ( var s = 0; s < subsets; s++ )
			{
				var p = bits.Read( 1 );
				for ( var e = s * 2; e < s * 2 + 2; e++ )
				{
					for ( var c = 0; c < 3; c++ ) ep[e * 4 + c] = ep[e * 4 + c] << 1 | p;
					if ( alphaBits > 0 ) ep[e * 4 + 3] = ep[e * 4 + 3] << 1 | p;
				}
			}
			cBits++;
			if ( alphaBits > 0 ) aBits++;
		}

		// Expand to 8 bits by replicating the high bits.
		for ( var e = 0; e < endpoints; e++ )
		{
			for ( var c = 0; c < 3; c++ )
			{
				var v = ep[e * 4 + c] << (8 - cBits);
				ep[e * 4 + c] = v | v >> cBits;
			}
			if ( alphaBits > 0 )
			{
				var v = ep[e * 4 + 3] << (8 - aBits);
				ep[e * 4 + 3] = v | v >> aBits;
			}
		}

		// Which subset each pixel is in, and the subsets' anchor pixels.
		Span<byte> subsetOf = stackalloc byte[16];
		int anchor1 = 0, anchor2 = 0;
		if ( subsets == 2 )
		{
			var mask = Partitions2[partition];
			for ( var i = 0; i < 16; i++ ) subsetOf[i] = (byte)(mask >> i & 1);
			anchor1 = Anchor2[partition];
		}
		else if ( subsets == 3 )
		{
			Partitions3.AsSpan( partition * 16, 16 ).CopyTo( subsetOf );
			anchor1 = Anchor3a[partition];
			anchor2 = Anchor3b[partition];
		}
		else
			subsetOf.Clear();

		// Primary indices, then (modes 4 and 5) secondary ones. An anchor pixel's index has one bit fewer (its top bit is 0).
		int ib = IndexBits[mode], ib2 = IndexBits2[mode];
		Span<byte> index1 = stackalloc byte[16];
		Span<byte> index2 = stackalloc byte[16];
		for ( var i = 0; i < 16; i++ )
		{
			var anchor = i == 0 || (subsets > 1 && i == anchor1) || (subsets > 2 && i == anchor2);
			index1[i] = (byte)bits.Read( anchor ? ib - 1 : ib );
		}
		if ( ib2 > 0 )
			for ( var i = 0; i < 16; i++ )
				index2[i] = (byte)bits.Read( i == 0 ? ib2 - 1 : ib2 );

		// Mode 4 with the selection bit: colour uses the secondary (3 bit) indices and alpha the primary ones.
		var colorWeights = WeightsFor( ib );
		var alphaWeights = ib2 > 0 ? WeightsFor( ib2 ) : colorWeights;
		var colorIndex = index1;
		var alphaIndex = ib2 > 0 ? index2 : index1;
		if ( selection != 0 )
		{
			colorIndex = index2;
			alphaIndex = index1;
			colorWeights = WeightsFor( ib2 );
			alphaWeights = WeightsFor( ib );
		}

		for ( var i = 0; i < 16; i++ )
		{
			var s = subsetOf[i];
			var e0 = s * 2 * 4;
			var e1 = e0 + 4;
			int cw = colorWeights[colorIndex[i]], aw = alphaWeights[alphaIndex[i]];
			int r = Mix( ep[e0], ep[e1], cw ), g = Mix( ep[e0 + 1], ep[e1 + 1], cw ), b = Mix( ep[e0 + 2], ep[e1 + 2], cw );
			var a = alphaBits > 0 ? Mix( ep[e0 + 3], ep[e1 + 3], aw ) : 255;
			switch ( rotation )
			{
				case 1: (a, r) = (r, a); break;
				case 2: (a, g) = (g, a); break;
				case 3: (a, b) = (b, a); break;
			}
			pixels[i * 4] = (byte)r;
			pixels[i * 4 + 1] = (byte)g;
			pixels[i * 4 + 2] = (byte)b;
			pixels[i * 4 + 3] = (byte)a;
		}

		static int Mix( int e0, int e1, int w ) => ((64 - w) * e0 + w * e1 + 32) >> 6;
	}

	static byte[] WeightsFor( int bits ) => bits switch { 2 => Weights2, 3 => Weights3, _ => Weights4 };
}
