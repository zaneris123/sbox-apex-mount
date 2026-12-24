using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The picture a particle material draws, as the texture s&amp;box's sprites want: the layers of Apex's texture array side by
/// side in one atlas, with its animations as sequences, and the colors of its ramp put in. Found by the material's GUID
/// (<see cref="EffectFolder"/>), as effects refer to it by path.
/// </summary>
/// <param name="material">The material's GUID.</param>
/// <param name="firstLayerOnly">Leaves the other layers out, for ropes: they repeat the whole texture.</param>
internal sealed class EffectSpriteLoader( ulong material, bool firstLayerOnly ) : ResourceLoader<GameMount>
{
	/// <summary>The most pixels an atlas has: the largest mips are left out of ones that would have more.</summary>
	const int MaxPixels = 2048 * 2048;
	/// <summary>The same for atlases whose colors are put in here, which aren't compressed.</summary>
	const int MaxColoredPixels = 1536 * 1536;

	protected override object Load()
	{
		try
		{
			return Host.GetEffectMaterial( material ) is { } sprite && Read( Host, sprite, firstLayerOnly ) is { } atlas ? Create( atlas, sprite ) : null;
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{Path}: {e.Message}" );
			return null;
		}
	}

	/// <summary>Whether a material has a picture that can be made. A blended one needs its opacity, which isn't decoded from every format.</summary>
	public static bool CanCreate( GameMount mount, SpriteMaterial sprite ) =>
		Find( mount, sprite.TextureGuid ) is { } texture && (TextureLoader.GetFormat( texture.FormatIndex ) != ImageFormat.None || BlockDecoder.CanDecode( texture.Format ))
		&& (sprite.IsAdditive || !NeedsColor( sprite, texture ) || BlockDecoder.CanDecode( texture.Format ));

	static TextureAsset Find( GameMount mount, ulong guid ) =>
		mount.TryFindAsset( guid, out var pak, out var asset ) && TextureAsset.CanRead( asset ) && TextureAsset.Read( mount.GetPak( pak ), asset ) is { PermanentMipCount: > 0 } texture ? texture : null;

	/// <summary>The texture has only values: the opacity, and where in the ramp the color is.</summary>
	static bool NeedsColor( SpriteMaterial sprite, TextureAsset texture ) =>
		sprite.RampGuid != 0 || texture.Format is TextureFormat.R8_UNORM or TextureFormat.BC4_UNORM;

	/// <summary>An atlas's pixels, its smallest mip first as s&amp;box takes them.</summary>
	internal sealed record Atlas( byte[] Data, ImageFormat Format, int Width, int Height, int MipCount, int Layers, int Columns, int Rows );

	/// <summary>Puts the layers of a material's texture together. Null when it has none that can be used.</summary>
	internal static Atlas Read( GameMount mount, SpriteMaterial sprite, bool firstLayerOnly )
	{
		if ( Find( mount, sprite.TextureGuid ) is not { } texture || !CanCreate( mount, sprite ) )
			return null;

		var colors = NeedsColor( sprite, texture ) && BlockDecoder.CanDecode( texture.Format ) ? ReadRamp( mount, sprite.RampGuid ) : null;
		var layers = firstLayerOnly ? 1 : texture.ArraySize;
		var columns = (int)MathF.Ceiling( MathF.Sqrt( layers ) );
		var rows = (layers + columns - 1) / columns;

		// Every mip whose layers are whole blocks and fit together in the mip of the atlas.
		var maxPixels = colors is null ? MaxPixels : MaxColoredPixels;
		var first = texture.FirstPermanentMip;
		while ( first < texture.MipCount - 1 && texture.Mips[first].Width * columns * texture.Mips[first].Height * rows > maxPixels )
			first++;
		var (width, height) = (texture.Mips[first].Width, texture.Mips[first].Height);
		var block = colors is null ? texture.BlockSize : 1;
		var count = 1;
		while ( first + count < texture.MipCount && (width >> count) << count == width && (height >> count) << count == height
			&& (width >> count) % block == 0 && (height >> count) % block == 0 && (width >> count) > 0 && (height >> count) > 0 )
			count++;

		var blockBytes = colors is null ? texture.BytesPerBlock : 4;
		var data = new byte[Enumerable.Range( 0, count ).Sum( i => (width * columns >> i) / block * ((height * rows >> i) / block) * blockBytes )];
		var at = 0;
		for ( var mip = count - 1; mip >= 0; mip-- )
		{
			int cellWidth = (width >> mip) / block * blockBytes, cellHeight = (height >> mip) / block, stride = cellWidth * columns;
			for ( var layer = 0; layer < layers; layer++ )
			{
				var pixels = texture.ReadPermanentMip( first + mip, layer );
				if ( colors is not null )
					pixels = PutColorsIn( BlockDecoder.Decode( texture.Format, pixels, width >> mip, height >> mip ), colors, texture, sprite );
				var corner = at + layer / columns * cellHeight * stride + layer % columns * cellWidth;
				for ( var row = 0; row < cellHeight; row++ )
					pixels.AsSpan( row * cellWidth, cellWidth ).CopyTo( data.AsSpan( corner + row * stride ) );
			}
			at += stride * cellHeight * rows;
		}

		return new Atlas( data, colors is null ? TextureLoader.GetFormat( texture.FormatIndex ) : ImageFormat.RGBA8888, width * columns, height * rows, count, layers, columns, rows );
	}

	Texture Create( Atlas atlas, SpriteMaterial sprite )
	{
		var builder = new Texture2DBuilder().WithName( Path );
		if ( atlas.Layers > 1 )
			foreach ( var sequence in sprite.Sequences )
			{
				var frames = sequence.Layers.Select( l => Math.Min( l, atlas.Layers - 1 ) )
					.Select( l => new Rect( l % atlas.Columns / (float)atlas.Columns, l / atlas.Columns / (float)atlas.Rows, 1f / atlas.Columns, 1f / atlas.Rows ) ).ToArray();
				// A second for each: how fast they play is up to the effect.
				builder = builder.AddSequence( frames, frames.Length, sequence.Loops );
			}
		return builder.WithFormat( atlas.Format ).WithSize( atlas.Width, atlas.Height ).WithData( atlas.Data ).WithMips( atlas.MipCount ).WithStaticUsage().Finish();
	}

	/// <summary>A color for each value, as RGB bytes. White without a ramp, or with one that can't be read.</summary>
	static byte[] ReadRamp( GameMount mount, ulong guid )
	{
		const int size = 256;
		var colors = new byte[size * 3];
		Array.Fill( colors, (byte)255 );
		if ( Find( mount, guid ) is not { } ramp || !BlockDecoder.CanDecode( ramp.Format ) )
			return colors;
		var mip = ramp.Mips[ramp.FirstPermanentMip];
		var pixels = BlockDecoder.Decode( ramp.Format, ramp.ReadPermanentMip( mip.Level ), mip.Width, mip.Height );
		for ( var i = 0; i < size; i++ )
			// The shader looks the value up both across and down.
			pixels.AsSpan( ((i * (mip.Height - 1) / (size - 1)) * mip.Width + i * (mip.Width - 1) / (size - 1)) * 4, 3 ).CopyTo( colors.AsSpan( i * 3 ) );
		return colors;
	}

	/// <summary>Colors the values of a texture and gives them their opacity, as the shader does (<see cref="SpriteMaterial.RampChannels"/>).</summary>
	static byte[] PutColorsIn( byte[] pixels, byte[] colors, TextureAsset texture, SpriteMaterial sprite )
	{
		var channels = sprite.RampChannels;
		var byAlpha = channels == SpriteMaterial.AlphaChannel;
		var isOpaque = (channels & SpriteMaterial.AlphaChannel) == 0;
		// A blended one without an opacity would hide what's behind its whole square: its value is used.
		var isOneChannel = texture.Format is TextureFormat.R8_UNORM or TextureFormat.BC4_UNORM || channels == 0 || (isOpaque && !sprite.IsAdditive);
		var isSrgb = TextureAsset.IsSrgb( texture.FormatIndex );
		for ( var i = 0; i < pixels.Length; i += 4 )
		{
			var alpha = isOneChannel ? pixels[i] : isOpaque ? (byte)255 : pixels[i + 3];
			// The GPU makes sRGB colors linear before the shader looks them up in the ramp. Alpha already is.
			var value = isOneChannel ? alpha : byAlpha ? pixels[i + 3] : isSrgb ? Linear[pixels[i]] : pixels[i];
			colors.AsSpan( value * 3, 3 ).CopyTo( pixels.AsSpan( i ) );
			pixels[i + 3] = alpha;
		}
		return pixels;
	}

	/// <summary>sRGB bytes as linear ones.</summary>
	static readonly byte[] Linear = [.. Enumerable.Range( 0, 256 ).Select( i => i / 255f ).Select( v => (byte)MathF.Round( (v <= 0.04045f ? v / 12.92f : MathF.Pow( (v + 0.055f) / 1.055f, 2.4f )) * 255 ) )];
}
