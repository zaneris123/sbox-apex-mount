using System;
using System.Buffers.Binary;

namespace ApexMount.Formats;

/// <summary>
/// Decodes BC7 blocks as Microsoft's and Khronos's format descriptions define them: 16 bytes for 4x4 pixels, in one of eight
/// modes that differ in how many pairs of colors they have, how precise those are, and how finely pixels pick between them.
/// </summary>
static class Bc7Decoder
{
	public const int BlockSize = 16;

	/// <param name="Subsets">Pairs of colors, each for a part of the block.</param>
	/// <param name="Partition">Bits of the number of the pattern those parts make.</param>
	/// <param name="Rotation">Bits that say which channel is swapped with alpha.</param>
	/// <param name="Selector">Bits that say whether color or alpha gets the finer indices.</param>
	/// <param name="Shared">Lowest bits: 0 none, 1 one for each pair, 2 one for each color.</param>
	readonly record struct Mode( int Subsets, int Partition, int Rotation, int Selector, int Color, int Alpha, int Shared, int Index, int Index2 );

	static readonly Mode[] Modes =
	[
		new( 3, 4, 0, 0, 4, 0, 2, 3, 0 ),
		new( 2, 6, 0, 0, 6, 0, 1, 3, 0 ),
		new( 3, 6, 0, 0, 5, 0, 0, 2, 0 ),
		new( 2, 6, 0, 0, 7, 0, 2, 2, 0 ),
		new( 1, 0, 2, 1, 5, 6, 0, 2, 3 ),
		new( 1, 0, 2, 0, 7, 8, 0, 2, 2 ),
		new( 1, 0, 0, 0, 7, 7, 2, 4, 0 ),
		new( 2, 6, 0, 0, 5, 5, 2, 2, 0 ),
	];

	/// <summary>The patterns of two parts, a bit for each pixel.</summary>
	static readonly ushort[] TwoParts =
	[
		0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
		0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
		0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
		0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
	];

	/// <summary>The patterns of three parts, two bits for each pixel.</summary>
	static readonly uint[] ThreeParts =
	[
		0xAA685050, 0x6A5A5040, 0x5A5A4200, 0x5450A0A8, 0xA5A50000, 0xA0A05050, 0x5555A0A0, 0x5A5A5050,
		0xAA550000, 0xAA555500, 0xAAAA5500, 0x90909090, 0x94949494, 0xA4A4A4A4, 0xA9A59450, 0x2A0A4250,
		0xA5945040, 0x0A425054, 0xA5A5A500, 0x55A0A0A0, 0xA8A85454, 0x6A6A4040, 0xA4A45000, 0x1A1A0500,
		0x0050A4A4, 0xAAA59090, 0x14696914, 0x69691400, 0xA08585A0, 0xAA821414, 0x50A4A450, 0x6A5A0200,
		0xA9A58000, 0x5090A0A8, 0xA8A09050, 0x24242424, 0x00AA5500, 0x24924924, 0x24499224, 0x50A50A50,
		0x500AA550, 0xAAAA4444, 0x66660000, 0xA5A0A5A0, 0x50A050A0, 0x69286928, 0x44AAAA44, 0x66666600,
		0xAA444444, 0x54A854A8, 0x95809580, 0x96969600, 0xA85454A8, 0x80959580, 0xAA141414, 0x96960000,
		0xAAAA1414, 0xA05050A0, 0xA0A5A5A0, 0x96000000, 0x40804080, 0xA9A8A9A8, 0xAAAAAA44, 0x2A4A5254,
	];

	// The pixel of each part whose index has a bit less, as its highest is always 0. The first part's is pixel 0.
	static readonly byte[] SecondOfTwo =
	[
		15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
		15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
	];
	static readonly byte[] SecondOfThree =
	[
		3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
		8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
	];
	static readonly byte[] ThirdOfThree =
	[
		15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
		15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
	];

	/// <summary>How much of the second color each index means, of 64.</summary>
	static readonly byte[][] Weights = [[0, 21, 43, 64], [0, 9, 18, 27, 37, 46, 55, 64], [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64]];

	ref struct Bits( ReadOnlySpan<byte> block )
	{
		ulong _low = BinaryPrimitives.ReadUInt64LittleEndian( block ), _high = BinaryPrimitives.ReadUInt64LittleEndian( block[8..] );

		public int Read( int count )
		{
			if ( count == 0 )
				return 0;
			var value = (int)(_low & ((1ul << count) - 1));
			_low = _low >> count | _high << (64 - count);
			_high >>= count;
			return value;
		}
	}

	/// <summary>The 16 pixels of a block as RGBA, row by row.</summary>
	public static void Decode( ReadOnlySpan<byte> block, Span<byte> pixels )
	{
		pixels[..64].Clear();
		// The number of zeros before the first one is the mode. All zeros is reserved, and black.
		if ( block[0] == 0 )
			return;
		var bits = new Bits( block );
		var number = 0;
		while ( bits.Read( 1 ) == 0 )
			number++;
		var mode = Modes[number];

		int partition = bits.Read( mode.Partition ), rotation = bits.Read( mode.Rotation ), selector = bits.Read( mode.Selector );

		// Channel by channel, the two colors of each part after one another.
		var count = mode.Subsets * 2;
		Span<int> ends = stackalloc int[6 * 4];
		for ( var c = 0; c < 4; c++ )
			for ( var i = 0; i < count; i++ )
				ends[i * 4 + c] = bits.Read( c < 3 ? mode.Color : mode.Alpha );
		Span<int> shared = stackalloc int[6];
		if ( mode.Shared == 2 )
			for ( var i = 0; i < count; i++ )
				shared[i] = bits.Read( 1 );
		else if ( mode.Shared == 1 )
			for ( var i = 0; i < count; i += 2 )
				shared[i] = shared[i + 1] = bits.Read( 1 );
		for ( var i = 0; i < count; i++ )
			for ( var c = 0; c < 4; c++ )
			{
				var size = c < 3 ? mode.Color : mode.Alpha;
				var value = ends[i * 4 + c];
				if ( size == 0 )
					value = 255;
				else
				{
					if ( mode.Shared > 0 )
						(value, size) = (value << 1 | shared[i], size + 1);
					value <<= 8 - size;
					value |= value >> size;
				}
				ends[i * 4 + c] = value;
			}

		Span<int> parts = stackalloc int[16], first = stackalloc int[16], second = stackalloc int[16];
		for ( var i = 0; i < 16; i++ )
		{
			parts[i] = mode.Subsets switch { 2 => TwoParts[partition] >> i & 1, 3 => (int)(ThreeParts[partition] >> (i * 2) & 3), _ => 0 };
			var isShort = i == 0 || (mode.Subsets == 2 && i == SecondOfTwo[partition]) || (mode.Subsets == 3 && (i == SecondOfThree[partition] || i == ThirdOfThree[partition]));
			first[i] = bits.Read( isShort ? mode.Index - 1 : mode.Index );
		}
		if ( mode.Index2 > 0 )
			for ( var i = 0; i < 16; i++ )
				second[i] = bits.Read( i == 0 ? mode.Index2 - 1 : mode.Index2 );

		for ( var i = 0; i < 16; i++ )
		{
			int color = Weights[mode.Index - 2][first[i]], alpha = mode.Index2 > 0 ? Weights[mode.Index2 - 2][second[i]] : color;
			if ( selector == 1 )
				(color, alpha) = (alpha, color);
			var pixel = pixels.Slice( i * 4, 4 );
			for ( var c = 0; c < 4; c++ )
			{
				int a = ends[parts[i] * 8 + c], b = ends[parts[i] * 8 + 4 + c], weight = c < 3 ? color : alpha;
				pixel[c] = (byte)((a * (64 - weight) + b * weight + 32) >> 6);
			}
			if ( rotation > 0 )
				(pixel[rotation - 1], pixel[3]) = (pixel[3], pixel[rotation - 1]);
		}
	}
}
