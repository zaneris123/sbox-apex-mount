using System;
using System.Buffers.Binary;
using System.IO;

namespace ApexMount.Textures;

/// <summary>
/// A decoded mip: pixels interleaved, <see cref="Stride"/> bytes each, of which the first <see cref="Channels"/> are
/// the format's channels (r, g, b, a as far as it has them).
/// </summary>
public sealed class DecodedImage
{
	public DecodedImage( int width, int height, int channels, int stride, byte[] pixels )
	{
		Width = width;
		Height = height;
		Channels = channels;
		Stride = stride;
		Pixels = pixels;
	}

	public int Width { get; }
	public int Height { get; }
	public int Channels { get; }
	public int Stride { get; }
	public byte[] Pixels { get; }
}

/// <summary>
/// CPU texture work for materials, free of s&amp;box types (so it can be tested offline): decoding BC1/BC4/BC5/RGBA8/I8,
/// packing normal + roughness for complex.shader, spec-to-metal conversion and box-filtered RGBA8 mip chains.
/// </summary>
public static class TextureDecode
{
	/// <summary>Whether BC7 is decoded (else it's a format not handled, as before the decoder existed).</summary>
	public static bool DecodeBc7 { get; set; } = true;

	/// <summary>Decodes one mip, or null for formats not handled (BC2, BC3, BC6H, ...).</summary>
	public static DecodedImage Decode( int format, int width, int height, byte[] data )
	{
		var count = width * height;
		switch ( format )
		{
			case 0 or 1: // BC1: rgb, stored as 4 bytes per pixel (alpha 255)
			{
				var pixels = new byte[count * 4];
				CheckBlocks( width, height, data, 8 );
				DecodeBc1( data, pixels, width, height );
				return new DecodedImage( width, height, 3, 4, pixels );
			}
			case 6 or 7: // BC4
			{
				var pixels = new byte[count];
				CheckBlocks( width, height, data, 8 );
				DecodeBc4( data, 0, 8, pixels, 1, width, height );
				return new DecodedImage( width, height, 1, 1, pixels );
			}
			case 8 or 9: // BC5
			{
				var pixels = new byte[count * 2];
				CheckBlocks( width, height, data, 16 );
				DecodeBc4( data, 0, 16, pixels, 2, width, height );
				DecodeBc4( data, 8, 16, pixels.AsSpan( 1 ), 2, width, height );
				return new DecodedImage( width, height, 2, 2, pixels );
			}
			case 12 or 13: // BC7
			{
				if ( !DecodeBc7 ) return null;
				var pixels = new byte[count * 4];
				CheckBlocks( width, height, data, 16 );
				Bc7.Decode( data, pixels, width, height );
				return new DecodedImage( width, height, 4, 4, pixels );
			}
			case 31 or 32: // RGBA8
			{
				if ( data.Length < count * 4 ) return null;
				var pixels = new byte[count * 4];
				Buffer.BlockCopy( data, 0, pixels, 0, count * 4 );
				return new DecodedImage( width, height, 4, 4, pixels );
			}
			case 53: // I8
			{
				if ( data.Length < count ) return null;
				var pixels = new byte[count];
				Buffer.BlockCopy( data, 0, pixels, 0, count );
				return new DecodedImage( width, height, 1, 1, pixels );
			}
			default:
				return null;
		}
	}

	static void CheckBlocks( int width, int height, byte[] data, int blockBytes )
	{
		var blocksWide = (width + 3) / 4;
		var blocksHigh = (height + 3) / 4;
		if ( data.Length < blocksWide * blocksHigh * blockBytes )
			throw new InvalidDataException( $"{width}x{height} mip has {data.Length} bytes, expected {blocksWide * blocksHigh * blockBytes}." );
	}

	/// <summary>
	/// Decodes BC4 blocks (or one half of BC5 ones: <paramref name="first"/> is the half's offset in the block,
	/// <paramref name="blockBytes"/> the block size) into every <paramref name="stride"/>th byte of <paramref name="dst"/>.
	/// </summary>
	static void DecodeBc4( byte[] data, int first, int blockBytes, Span<byte> dst, int stride, int width, int height )
	{
		Span<byte> palette = stackalloc byte[8];
		var blocksWide = (width + 3) / 4;
		var blocksHigh = (height + 3) / 4;
		var rowPitch = width * stride;
		for ( var by = 0; by < blocksHigh; by++ )
		{
			var y0 = by * 4;
			var rows = Math.Min( 4, height - y0 );
			for ( var bx = 0; bx < blocksWide; bx++ )
			{
				var s = (by * blocksWide + bx) * blockBytes + first;
				int a = data[s], b = data[s + 1];
				palette[0] = (byte)a;
				palette[1] = (byte)b;
				if ( a > b )
				{
					palette[2] = (byte)((6 * a + 1 * b + 3) / 7);
					palette[3] = (byte)((5 * a + 2 * b + 3) / 7);
					palette[4] = (byte)((4 * a + 3 * b + 3) / 7);
					palette[5] = (byte)((3 * a + 4 * b + 3) / 7);
					palette[6] = (byte)((2 * a + 5 * b + 3) / 7);
					palette[7] = (byte)((1 * a + 6 * b + 3) / 7);
				}
				else
				{
					palette[2] = (byte)((4 * a + 1 * b + 2) / 5);
					palette[3] = (byte)((3 * a + 2 * b + 2) / 5);
					palette[4] = (byte)((2 * a + 3 * b + 2) / 5);
					palette[5] = (byte)((1 * a + 4 * b + 2) / 5);
					palette[6] = 0;
					palette[7] = 255;
				}
				var bits = (ulong)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( s + 2 ) ) | (ulong)BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( s + 6 ) ) << 32;
				var x0 = bx * 4;
				var o = y0 * rowPitch + x0 * stride;
				if ( x0 + 4 <= width )
				{
					for ( var r = 0; r < rows; r++ )
					{
						var row = bits >> (12 * r);
						var p = o + r * rowPitch;
						dst[p] = palette[(int)(row & 7)];
						dst[p + stride] = palette[(int)((row >> 3) & 7)];
						dst[p + 2 * stride] = palette[(int)((row >> 6) & 7)];
						dst[p + 3 * stride] = palette[(int)((row >> 9) & 7)];
					}
				}
				else
				{
					var cols = width - x0;
					for ( var r = 0; r < rows; r++ )
						for ( var c = 0; c < cols; c++ )
							dst[o + r * rowPitch + c * stride] = palette[(int)((bits >> (3 * (r * 4 + c))) & 7)];
				}
			}
		}
	}

	/// <summary>Decodes BC1 blocks to 4 bytes per pixel (rgb, alpha 255), rounding as the old per-plane decoder did.</summary>
	static void DecodeBc1( byte[] data, byte[] dst, int width, int height )
	{
		Span<uint> colors = stackalloc uint[4];
		var blocksWide = (width + 3) / 4;
		var blocksHigh = (height + 3) / 4;
		var rowPitch = width * 4;
		for ( var by = 0; by < blocksHigh; by++ )
		{
			var y0 = by * 4;
			var rows = Math.Min( 4, height - y0 );
			for ( var bx = 0; bx < blocksWide; bx++ )
			{
				var s = (by * blocksWide + bx) * 8;
				int c0 = data[s] | data[s + 1] << 8, c1 = data[s + 2] | data[s + 3] << 8;
				int r0 = (c0 >> 11 & 31) * 255 / 31, g0 = (c0 >> 5 & 63) * 255 / 63, b0 = (c0 & 31) * 255 / 31;
				int r1 = (c1 >> 11 & 31) * 255 / 31, g1 = (c1 >> 5 & 63) * 255 / 63, b1 = (c1 & 31) * 255 / 31;
				colors[0] = Pack( r0, g0, b0 );
				colors[1] = Pack( r1, g1, b1 );
				if ( c0 > c1 )
				{
					colors[2] = Pack( (2 * r0 + r1 + 1) / 3, (2 * g0 + g1 + 1) / 3, (2 * b0 + b1 + 1) / 3 );
					colors[3] = Pack( (r0 + 2 * r1 + 1) / 3, (g0 + 2 * g1 + 1) / 3, (b0 + 2 * b1 + 1) / 3 );
				}
				else
				{
					colors[2] = Pack( (r0 + r1) / 2, (g0 + g1) / 2, (b0 + b1) / 2 );
					colors[3] = Pack( 0, 0, 0 );
				}
				var bits = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( s + 4 ) );
				var x0 = bx * 4;
				var cols = Math.Min( 4, width - x0 );
				var o = y0 * rowPitch + x0 * 4;
				for ( var r = 0; r < rows; r++ )
				{
					var row = dst.AsSpan( o + r * rowPitch, cols * 4 );
					var rb = bits >> (8 * r);
					for ( var c = 0; c < cols; c++ )
						BinaryPrimitives.WriteUInt32LittleEndian( row[(c * 4)..], colors[(int)((rb >> (2 * c)) & 3)] );
				}
			}
		}

		static uint Pack( int r, int g, int b ) => (uint)r | (uint)g << 8 | (uint)b << 16 | 0xFF000000u;
	}

	// ---------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// Hemi-octahedral encodes of every (x, y) byte pair of a tangent-space normal map: low byte r, high byte g of
	/// complex.shader's g_tNormal. Computed with exactly the float math the per-pixel encoder used.
	/// </summary>
	static readonly ushort[] HemiOct = BuildHemiOct( false ), HemiOctFlipped = BuildHemiOct( true );

	static ushort[] BuildHemiOct( bool flipGreen )
	{
		var table = new ushort[65536];
		for ( var gy = 0; gy < 256; gy++ )
		{
			for ( var rx = 0; rx < 256; rx++ )
			{
				var nx = rx / 127.5f - 1;
				var ny = gy / 127.5f - 1;
				if ( flipGreen ) ny = -ny;
				var nz = MathF.Sqrt( Math.Max( 0, 1 - nx * nx - ny * ny ) );
				// Inverse of complex.shader's DecodeHemiOctahedronNormal (its bias is 1 + 1/255, so 128 is exactly 0).
				var sum = MathF.Abs( nx ) + MathF.Abs( ny ) + nz;
				var px = sum > 0 ? nx / sum : 0;
				var py = sum > 0 ? ny / sum : 0;
				table[gy << 8 | rx] = (ushort)(ToByte( (px + py + 1.00392163f) * 0.5f ) | ToByte( (px - py + 1.00392163f) * 0.5f ) << 8);
			}
		}
		return table;
	}

	static byte ToByte( float v ) => (byte)Math.Clamp( (int)Math.Round( v * 255 ), 0, 255 );

	/// <summary>
	/// complex.shader's g_tNormal from a decoded normal map (first two channels; a one channel map is used for both) and
	/// roughness/gloss map (first channel), sampled nearest at the normal map's size, with its full mip chain (smallest
	/// first). Either may be null, not both.
	/// </summary>
	public static byte[] PackNormalRoughness( DecodedImage normal, DecodedImage rough, bool isGloss, bool flipGreen, byte defaultRough,
		out int width, out int height, out int mips )
	{
		(width, height) = normal is not null ? (normal.Width, normal.Height) : (rough.Width, rough.Height);
		var data = AllocateChain( width, height, out mips, out var topOffset );
		var w = width;
		var top = data.AsSpan( topOffset, width * height * 4 );
		var table = flipGreen ? HemiOctFlipped : HemiOct;

		int[] roughColumns = null;
		if ( rough is not null && rough.Width != width )
		{
			roughColumns = new int[width];
			for ( var x = 0; x < width; x++ ) roughColumns[x] = x * rough.Width / width * rough.Stride;
		}
		var flip = isGloss ? 255 : 0;

		for ( var y = 0; y < height; y++ )
		{
			var row = top.Slice( y * w * 4, w * 4 );
			if ( normal is not null )
			{
				var ns = normal.Stride;
				var gOff = normal.Channels > 1 ? 1 : 0;
				var src = normal.Pixels.AsSpan( y * w * ns, w * ns );
				for ( var x = 0; x < w; x++ )
				{
					var e = table[src[x * ns + gOff] << 8 | src[x * ns]];
					row[x * 4] = (byte)e;
					row[x * 4 + 1] = (byte)(e >> 8);
				}
			}
			else
			{
				for ( var x = 0; x < w; x++ )
				{
					row[x * 4] = 128;
					row[x * 4 + 1] = 128;
				}
			}

			if ( rough is null )
			{
				for ( var x = 0; x < w; x++ )
				{
					row[x * 4 + 2] = defaultRough;
					row[x * 4 + 3] = 255;
				}
			}
			else
			{
				var ry = y * rough.Height / height;
				var rs = rough.Stride;
				var src = rough.Pixels.AsSpan( ry * rough.Width * rs, rough.Width * rs );
				if ( roughColumns is null )
				{
					for ( var x = 0; x < w; x++ )
					{
						row[x * 4 + 2] = (byte)(src[x * rs] ^ flip);
						row[x * 4 + 3] = 255;
					}
				}
				else
				{
					for ( var x = 0; x < w; x++ )
					{
						row[x * 4 + 2] = (byte)(src[roughColumns[x]] ^ flip);
						row[x * 4 + 3] = 255;
					}
				}
			}
		}

		FillChain( data, width, height, topOffset );
		return data;
	}

	/// <summary>Spec values (sRGB bytes, brightest channel) at or below this are dielectric; at <see cref="MetalFull"/> fully metal.</summary>
	public const int MetalStart = 90, MetalFull = 160;

	static readonly float[] MetalByMax = BuildMetal();

	static float[] BuildMetal()
	{
		var t = new float[256];
		for ( var max = 0; max < 256; max++ )
			t[max] = Math.Clamp( (max - MetalStart) / (float)(MetalFull - MetalStart), 0, 1 );
		return t;
	}

	/// <summary>
	/// The material's average metal amount from a decoded spec map (3+ channels): the mean of each pixel's metal estimate.
	/// Also returns each pixel's brightest channel, for <see cref="BlendSpecular"/>.
	/// </summary>
	public static double SpecularMetal( DecodedImage spec, out byte[] maxima )
	{
		var count = spec.Width * spec.Height;
		var s = spec.Pixels;
		var st = spec.Stride;
		maxima = new byte[count];
		Span<int> histogram = stackalloc int[256];
		for ( int i = 0, p = 0; i < count; i++, p += st )
		{
			var max = Math.Max( s[p], Math.Max( s[p + 1], s[p + 2] ) );
			maxima[i] = max;
			histogram[max]++;
		}
		// Each metal value is a float in [0, 1] no finer than 2^-30 and there are under 2^22 of them, so this double sum
		// is exact, whatever the order: the same as summing pixel by pixel.
		double total = 0;
		for ( var v = 0; v < 256; v++ )
			if ( histogram[v] != 0 )
				total += histogram[v] * (double)MetalByMax[v];
		return total;
	}

	/// <summary>
	/// The base colour for a spec/gloss material: albedo (3+ channels, or null for black) sampled nearest at the spec
	/// map's size, blended toward the spec colour by each pixel's metal estimate; RGBA8 with its full mip chain.
	/// </summary>
	public static byte[] BlendSpecular( DecodedImage spec, byte[] maxima, DecodedImage albedo, out int mips )
	{
		var (width, height) = (spec.Width, spec.Height);
		var data = AllocateChain( width, height, out mips, out var topOffset );
		var top = data.AsSpan( topOffset, width * height * 4 );
		var s = spec.Pixels;
		var st = spec.Stride;

		int[] albedoColumns = null;
		if ( albedo is not null )
		{
			albedoColumns = new int[width];
			for ( var x = 0; x < width; x++ ) albedoColumns[x] = x * albedo.Width / width * albedo.Stride;
		}

		for ( var y = 0; y < height; y++ )
		{
			var aRow = albedo is null ? 0 : (y * albedo.Height / height) * albedo.Width * albedo.Stride;
			for ( var x = 0; x < width; x++ )
			{
				var i = y * width + x;
				var p = i * st;
				var o = i * 4;
				var metal = MetalByMax[maxima[i]];
				if ( albedo is null )
				{
					for ( var c = 0; c < 3; c++ )
						top[o + c] = metal == 0 ? (byte)0 : (byte)Math.Round( 0 + (s[p + c] - 0) * metal );
				}
				else
				{
					var a = aRow + albedoColumns[x];
					var ap = albedo.Pixels;
					if ( metal == 0 )
					{
						top[o] = ap[a];
						top[o + 1] = ap[a + 1];
						top[o + 2] = ap[a + 2];
					}
					else if ( metal == 1 )
					{
						top[o] = s[p];
						top[o + 1] = s[p + 1];
						top[o + 2] = s[p + 2];
					}
					else
					{
						for ( var c = 0; c < 3; c++ )
						{
							int baseColor = ap[a + c];
							top[o + c] = (byte)Math.Round( baseColor + (s[p + c] - baseColor) * metal );
						}
					}
				}
				// Keep the albedo's alpha: on cut-out materials it's the mask.
				top[o + 3] = albedo is { Channels: >= 4 } ? albedo.Pixels[aRow + albedoColumns[x] + 3] : (byte)255;
			}
		}

		FillChain( data, width, height, topOffset );
		return data;
	}

	// ---------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// An RGBA8 mip chain (smallest first) at <paramref name="color"/>'s size: its RGB, and the first channel of
	/// <paramref name="alpha"/> (sampled nearest, any size) as alpha.
	/// </summary>
	public static byte[] WithAlphaFrom( DecodedImage color, DecodedImage alpha, out int mips )
	{
		var (width, height) = (color.Width, color.Height);
		var data = AllocateChain( width, height, out mips, out var topOffset );
		var top = data.AsSpan( topOffset, width * height * 4 );
		for ( var y = 0; y < height; y++ )
		{
			var ay = y * alpha.Height / height;
			for ( var x = 0; x < width; x++ )
			{
				var i = y * width + x;
				var c = i * color.Stride;
				var a = (ay * alpha.Width + x * alpha.Width / width) * alpha.Stride;
				top[i * 4] = color.Pixels[c];
				top[i * 4 + 1] = color.Pixels[c + 1];
				top[i * 4 + 2] = color.Pixels[c + 2];
				top[i * 4 + 3] = alpha.Pixels[a];
			}
		}
		FillChain( data, width, height, topOffset );
		return data;
	}

	/// <summary>A buffer for an RGBA8 mip chain, smallest mip first, with where the top mip goes.</summary>
	static byte[] AllocateChain( int width, int height, out int mips, out int topOffset )
	{
		long total = 0;
		mips = 0;
		int w = width, h = height;
		while ( true )
		{
			total += (long)w * h * 4;
			mips++;
			if ( w == 1 && h == 1 ) break;
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}
		topOffset = (int)(total - (long)width * height * 4);
		return new byte[total];
	}

	/// <summary>Box-filters the chain down from the top mip, each mip written just before the one it's made from.</summary>
	static void FillChain( byte[] data, int width, int height, int topOffset )
	{
		var src = topOffset;
		int w = width, h = height;
		while ( w > 1 || h > 1 )
		{
			var nw = Math.Max( 1, w / 2 );
			var nh = Math.Max( 1, h / 2 );
			var dst = src - nw * nh * 4;
			Downsample( data, src, w, h, dst, nw, nh );
			src = dst;
			w = nw;
			h = nh;
		}
	}

	/// <summary>
	/// One 2x2 box-filter step, (a + b + c + d + 2) / 4 per channel, with the source edge clamped (which only matters
	/// for a 1 pixel wide or high source). Four channels at once, in two 16 bit lanes pairs.
	/// </summary>
	public static void Downsample( byte[] data, int src, int width, int height, int dst, int w, int h )
	{
		var dx = width > 1 ? 4 : 0;
		var dy = height > 1 ? width * 4 : 0;
		var span = data.AsSpan();
		for ( var y = 0; y < h; y++ )
		{
			var r0 = src + y * 2 * width * 4;
			var d = dst + y * w * 4;
			for ( var x = 0; x < w; x++ )
			{
				var p = r0 + x * 8;
				var a = BinaryPrimitives.ReadUInt32LittleEndian( span[p..] );
				var b = BinaryPrimitives.ReadUInt32LittleEndian( span[(p + dx)..] );
				var c = BinaryPrimitives.ReadUInt32LittleEndian( span[(p + dy)..] );
				var e = BinaryPrimitives.ReadUInt32LittleEndian( span[(p + dy + dx)..] );
				var lo = (a & 0x00FF00FFu) + (b & 0x00FF00FFu) + (c & 0x00FF00FFu) + (e & 0x00FF00FFu) + 0x00020002u;
				var hi = ((a >> 8) & 0x00FF00FFu) + ((b >> 8) & 0x00FF00FFu) + ((c >> 8) & 0x00FF00FFu) + ((e >> 8) & 0x00FF00FFu) + 0x00020002u;
				BinaryPrimitives.WriteUInt32LittleEndian( span[(d + x * 4)..], ((lo >> 2) & 0x00FF00FFu) | (((hi >> 2) & 0x00FF00FFu) << 8) );
			}
		}
	}
}
