using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A listed "txtr" asset (see <see cref="MaterialRegistration"/>), holding only its pak and GUID until it's loaded. The
/// texture is built and cached by <see cref="GameMount.GetTexture"/>, which materials use too, so both get the same
/// instance. Block-compressed data goes to the GPU as is (<see cref="Create"/>).
/// </summary>
internal sealed class TextureLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		Host.GetPak( pakName );
		var texture = Host.GetTexture( guid );
		if ( texture is null || !texture.IsValid || texture.IsError )
			throw new InvalidDataException( $"Texture {guid:X16} in {pakName} could not be loaded." );
		return texture;
	}

	/// <summary>
	/// The s&amp;box format for a Respawn format index, with the bytes per block and the block's width in pixels.
	/// s&amp;box has no separate sRGB block formats, so both halves of each pair map to the same one (as the
	/// Titanfall 2 mount does).
	/// </summary>
	internal static (ImageFormat Format, int BlockBytes, int BlockSize) GetFormat( int format ) => format switch
	{
		0 or 1 => (ImageFormat.DXT1, 8, 4),
		2 or 3 => (ImageFormat.DXT3, 16, 4),
		4 or 5 => (ImageFormat.DXT5, 16, 4),
		6 or 7 => (ImageFormat.ATI1N, 8, 4),
		8 or 9 => (ImageFormat.ATI2N, 16, 4),
		10 or 11 => (ImageFormat.BC6H, 16, 4),
		12 or 13 => (ImageFormat.BC7, 16, 4),
		31 or 32 => (ImageFormat.RGBA8888, 4, 1),
		53 => (ImageFormat.I8, 1, 1),
		_ => (ImageFormat.None, 0, 0),
	};

	internal static Texture Create( ITextureSource source, string name )
	{
		var format = GetFormat( source.Format ).Format;
		if ( format == ImageFormat.None )
		{
			Log.Warning( $"{name}: texture format {source.Format} is not supported." );
			return null;
		}

		// StreamedMipCount is how many of the largest mips aren't installed (see TextureSource.Open).
		var first = Math.Max( 0, source.StreamedMipCount );
		if ( source.MipCount == 0 )
		{
			Log.Warning( $"{name}: texture has no permanent mips." );
			return null;
		}

		var width = Math.Max( 1, source.Width >> first );
		var height = Math.Max( 1, source.Height >> first );
		if ( width > short.MaxValue || height > short.MaxValue )
			throw new InvalidDataException( $"{name}: {width}x{height} exceeds the texture builder's limits." );

		return new Texture2DBuilder()
			.WithName( name )
			.WithFormat( format )
			.WithSize( width, height )
			.WithMipSource( source.MipCount, ReadMips )
			.WithStaticUsage()
			.Finish();

		// Called when the engine wants these mips, on any thread: the small ones at first, larger ones once something close
		// to the camera uses the texture.
		void ReadMips( TextureMipRequest request )
		{
			foreach ( var mip in request.Mips )
				source.ReadMip( mip.Level, mip.Data );
		}
	}
}
