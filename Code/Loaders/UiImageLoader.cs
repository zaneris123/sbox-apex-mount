using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// An interface image (<see cref="UiImageAsset"/>), holding only its pak and GUID until it's loaded. Its tiles overlap and mix two
/// block formats, which no texture can, so it's decoded here: the whole image, transparent where the game leaves it out.
/// </summary>
internal sealed class UiImageLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		try
		{
			var pak = Host.GetPak( pakName );
			var asset = pak.Assets.FirstOrDefault( a => a.Guid == guid && UiImageAsset.CanRead( a ) );
			if ( asset.Guid != guid )
				throw new InvalidDataException( $"{pakName} has no image {guid:X16}." );
			var image = new UiImageAsset( pak, asset );
			var pixels = image.Decode( ReadStreamed( Host, pak, asset, image ) );
			return Texture.Create( image.Width, image.Height ).WithName( Path ).WithData( pixels ).WithMips().Finish();
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{Path}: {e.Message}" );
			return null;
		}
	}

	/// <summary>What the starpak has for an image. Null when it has nothing there or isn't installed: the small version is in the pak.</summary>
	static byte[] ReadStreamed( GameMount mount, RPak pak, RPak.Asset asset, UiImageAsset image )
	{
		if ( !image.IsStreamed || asset.StarpakOffset == -1 || asset.StarpakIndex >= pak.StarPaks.Length
			|| mount.GetStarPak( pak.StarPaks[asset.StarpakIndex] ) is not { } starPak )
			return null;
		var data = new byte[image.StreamedSize + UiImageAsset.Slack];
		starPak.ReadAt( StarPak.DataOffset( asset.StarpakOffset ), data.AsSpan( 0, image.StreamedSize ) );
		return data;
	}
}
