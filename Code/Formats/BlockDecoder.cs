using System;
using System.Buffers.Binary;

namespace ApexMount.Formats;

/// <summary>
/// Decodes the block formats of the few textures whose pixels are needed on the CPU: the values and color ramps of particle
/// materials (<see cref="SpriteMaterial"/>). All others go to the GPU as they are.
/// </summary>
public static class BlockDecoder
{
	/// <summary>Whether <see cref="Decode"/> knows a format.</summary>
	public static bool CanDecode( TextureFormat format ) => format is TextureFormat.BC1_UNORM or TextureFormat.BC1_UNORM_SRGB or TextureFormat.BC4_UNORM
		or TextureFormat.BC7_UNORM or TextureFormat.BC7_UNORM_SRGB
		or TextureFormat.R8_UNORM or TextureFormat.R8G8B8A8_UNORM or TextureFormat.R8G8B8A8_UNORM_SRGB;

	/// <summary>A mip as RGBA bytes. One-channel formats have their value in red, with the others 0 and alpha 255.</summary>
	public static byte[] Decode( TextureFormat format, ReadOnlySpan<byte> data, int width, int height )
	{
		var pixels = new byte[width * height * 4];
		switch ( format )
		{
			case TextureFormat.R8G8B8A8_UNORM or TextureFormat.R8G8B8A8_UNORM_SRGB:
				data[..pixels.Length].CopyTo( pixels );
				return pixels;
			case TextureFormat.R8_UNORM:
				for ( var i = 0; i < width * height; i++ )
				{
					pixels[i * 4] = data[i];
					pixels[i * 4 + 3] = 255;
				}
				return pixels;
			case TextureFormat.BC7_UNORM or TextureFormat.BC7_UNORM_SRGB:
				Span<byte> decoded = stackalloc byte[64];
				for ( int y = 0, at = 0; y < height; y += 4 )
					for ( var x = 0; x < width; x += 4, at += Bc7Decoder.BlockSize )
					{
						Bc7Decoder.Decode( data.Slice( at, Bc7Decoder.BlockSize ), decoded );
						var across = Math.Min( 4, width - x ) * 4;
						for ( var row = 0; row < Math.Min( 4, height - y ); row++ )
							decoded.Slice( row * 16, across ).CopyTo( pixels.AsSpan( ((y + row) * width + x) * 4 ) );
					}
				return pixels;
		}

		var isColor = format is TextureFormat.BC1_UNORM or TextureFormat.BC1_UNORM_SRGB;
		if ( !isColor && format != TextureFormat.BC4_UNORM )
			throw new NotSupportedException( $"{format} is not decoded." );
		Span<byte> palette = stackalloc byte[8 * 4];
		for ( int y = 0, at = 0; y < height; y += 4 )
			for ( var x = 0; x < width; x += 4, at += 8 )
			{
				var block = data.Slice( at, 8 );
				palette.Clear();
				if ( isColor )
					ColorPalette( block, palette );
				else
					ValuePalette( block, palette );
				var bits = isColor ? BinaryPrimitives.ReadUInt32LittleEndian( block[4..] ) : BinaryPrimitives.ReadUInt64LittleEndian( block ) >> 16;
				var perPixel = isColor ? 2 : 3;
				for ( var i = 0; i < 16; i++ )
				{
					int px = x + (i & 3), py = y + (i >> 2);
					var index = (int)(bits >> (i * perPixel)) & ((1 << perPixel) - 1);
					if ( px < width && py < height )
						palette.Slice( index * 4, 4 ).CopyTo( pixels.AsSpan( (py * width + px) * 4 ) );
				}
			}
		return pixels;
	}

	public const int Bc1BlockSize = 8;

	/// <summary>The 16 pixels of a BC1 block as RGBA, row by row.</summary>
	public static void DecodeBc1( ReadOnlySpan<byte> block, Span<byte> pixels )
	{
		Span<byte> palette = stackalloc byte[4 * 4];
		ColorPalette( block, palette );
		var bits = BinaryPrimitives.ReadUInt32LittleEndian( block[4..] );
		for ( var i = 0; i < 16; i++ )
			palette.Slice( (int)(bits >> (i * 2) & 3) * 4, 4 ).CopyTo( pixels[(i * 4)..] );
	}

	static void ColorPalette( ReadOnlySpan<byte> block, Span<byte> palette )
	{
		int a = BinaryPrimitives.ReadUInt16LittleEndian( block ), b = BinaryPrimitives.ReadUInt16LittleEndian( block[2..] );
		for ( var c = 0; c < 3; c++ )
		{
			int bits = c == 1 ? 6 : 5, shift = c == 0 ? 11 : c == 1 ? 5 : 0, max = (1 << bits) - 1;
			int first = ((a >> shift) & max) * 255 / max, second = ((b >> shift) & max) * 255 / max;
			palette[c] = (byte)first;
			palette[4 + c] = (byte)second;
			palette[8 + c] = (byte)(a > b ? (2 * first + second) / 3 : (first + second) / 2);
			palette[12 + c] = (byte)(a > b ? (first + 2 * second) / 3 : 0);
		}
		palette[3] = palette[7] = palette[11] = 255;
		palette[15] = (byte)(a > b ? 255 : 0);
	}

	static void ValuePalette( ReadOnlySpan<byte> block, Span<byte> palette )
	{
		int first = block[0], second = block[1];
		for ( var i = 0; i < 8; i++ )
		{
			palette[i * 4] = (byte)(i switch
			{
				0 => first,
				1 => second,
				_ when first > second => ((8 - i) * first + (i - 1) * second) / 7,
				6 => 0,
				7 => 255,
				_ => ((6 - i) * first + (i - 1) * second) / 5,
			});
			palette[i * 4 + 3] = 255;
		}
	}
}
