using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a "txtr" asset, read by Code\Formats\TextureAsset.cs.

/// <summary>A "txtr" asset's header and the mip data the loader needs.</summary>
public interface ITextureSource
{
	/// <summary>Width and height of the full-size (largest) mip, including the streamed ones.</summary>
	int Width { get; }
	int Height { get; }

	/// <summary>
	/// Respawn's format index: 0/1 BC1, 2/3 BC2, 4/5 BC3, 6/7 BC4, 8/9 BC5, 10/11 BC6H, 12/13 BC7, 31/32 RGBA8.
	/// Odd values of the pairs (and 32) are the sRGB variant.
	/// </summary>
	int Format { get; }

	/// <summary>How many of the largest mips are streamed from starpaks (normal plus optional), not in the pak.</summary>
	int StreamedMipCount { get; }

	/// <summary>The mips stored in the pak itself, largest first, each exactly its size (no alignment padding).</summary>
	IReadOnlyList<byte[]> PermanentMips { get; }
}

internal static class TextureSource
{
	/// <summary>
	/// Reads a texture asset from its pak.
	/// </summary>
	public static ITextureSource Open( GameMount mount, RPak pak, RPak.Asset asset )
	{
		if ( !TextureAsset.CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: txtr v{asset.Version} ({asset.HeaderSize} byte header) is not supported." );

		var t = TextureAsset.Read( pak, asset );
		if ( t.PermanentMipCount == 0 )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: no mips are stored in the pak (streamed only)." );

		// Largest permanent mip first. Arrays and cube maps are loaded as their first layer for now.
		var permanent = new List<byte[]>( t.PermanentMipCount );
		for ( var level = t.FirstPermanentMip; level < t.MipCount; level++ )
			permanent.Add( t.ReadPermanentMip( level, 0 ) );

		// The streamed mips, largest first: levels [0, opt) are in the .opt.starpak, [opt, opt + streamed) in the
		// .starpak. Each group is used only if it loads and every smaller group did too, so the chain stays whole.
		var opt = t.OptStreamedMipCount;
		var streamed = t.StreamedMipCount;
		var mips = permanent;
		if ( streamed + opt > 0 && t.ArraySize == 1 && mount is not null )
		{
			var header = pak.Read( asset.Header, asset.HeaderSize );
			// Some textures (cosmetics especially) have only optional streamed mips: no regular group to load first.
			var regular = streamed > 0
				? ReadStreamed( mount, pak, asset, t, header, asset.StarpakOffset, pak.StarPaks, opt, streamed )
				: [];
			if ( regular is not null )
			{
				mips = [.. regular, .. permanent];
				var optional = opt > 0 ? ReadStreamed( mount, pak, asset, t, header, asset.OptStarpakOffset, pak.OptStarPaks, 0, opt ) : null;
				if ( optional is not null )
					mips = [.. optional, .. mips];
			}
		}

		return new Adapter( t.Width, t.Height, t.FormatIndex, t.MipCount - mips.Count, mips );
	}

	/// <summary>
	/// Reads only the mip the material packer decodes: the largest no bigger than <paramref name="maxSize"/> (else the
	/// smallest), from the pak or a starpak, as <see cref="Open"/> followed by picking that mip would, without reading
	/// and decompressing the rest of the chain.
	/// </summary>
	public static Textures.MipData ReadForPacking( GameMount mount, RPak pak, RPak.Asset asset, int maxSize ) =>
		Textures.PackingMip.Read( pak, asset, mount is null ? null : mount.GetStarPak, maxSize, message => Log.Warning( message ) );

	/// <summary>
	/// Reads mips [first, first + count) from a starpak, largest first, or null if the starpak is missing or the data
	/// can't be decoded (such as an Oodle codec that isn't ported).
	/// </summary>
	static List<byte[]> ReadStreamed( GameMount mount, RPak pak, RPak.Asset asset, TextureAsset t, byte[] header,
		long starpakOffset, string[] paths, int first, int count )
	{
		if ( starpakOffset == -1 )
			return null;
		var index = StarPak.StarpakIndex( starpakOffset );
		if ( index >= paths.Length )
			return null;

		try
		{
			var starPak = mount.GetStarPak( paths[index] );
			if ( starPak is null )
				return null;

			// From +0x20, one u16 per streamed mip (largest first, opt ones included): its size in pages minus one.
			var position = StarPak.DataOffset( starpakOffset );
			var result = new List<byte[]>( count );
			for ( var level = first; level < first + count; level++ )
			{
				var mip = t.Mips[level];
				var stored = ((long)BitConverter.ToUInt16( header, 0x20 + level * 2 ) + 1) * StarPak.PageSize;
				result.Add( starPak.ReadSegment( position, mip.Size, stored, out _ ) );
				position += stored;
			}
			return result;
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			Log.Warning( $"{pak.Name} {asset.Guid:X16}: streamed mips {first}-{first + count - 1} skipped: {e.Message}" );
			return null;
		}
	}

	/// <summary>A plain <see cref="ITextureSource"/> for adapting whatever TextureAsset returns.</summary>
	public sealed record Adapter( int Width, int Height, int Format, int StreamedMipCount, IReadOnlyList<byte[]> PermanentMips ) : ITextureSource;
}
