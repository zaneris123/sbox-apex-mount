using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a "txtr" asset, read by Code\Formats\TextureAsset.cs.

/// <summary>A "txtr" asset's layout, and its mips to read as the engine asks for them.</summary>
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

	/// <summary>How many of the largest mips are left out, because their starpak isn't installed.</summary>
	int StreamedMipCount { get; }

	/// <summary>How many mips can be read: the whole chain but for <see cref="StreamedMipCount"/>.</summary>
	int MipCount { get; }

	/// <summary>Fills <paramref name="destination"/> with a mip, 0 being the largest of <see cref="MipCount"/>. Thread-safe.</summary>
	void ReadMip( int mip, Span<byte> destination );
}

internal static class TextureSource
{
	/// <summary>
	/// Reads a texture asset's layout and its permanent mips, the small ones stored in the pak. As in Facepunch's Titanfall 2
	/// mount, the large streamed ones stay in their starpaks until the engine wants them.
	/// </summary>
	public static ITextureSource Open( GameMount mount, RPak pak, RPak.Asset asset )
	{
		if ( !TextureAsset.CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: txtr v{asset.Version} ({asset.HeaderSize} byte header) is not supported." );

		var t = TextureAsset.Read( pak, asset );
		if ( t.PermanentMipCount == 0 )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: no mips are stored in the pak (streamed only)." );

		// Arrays and cube maps are loaded as their first layer for now.
		var permanent = new byte[t.PermanentMipCount][];
		for ( var i = 0; i < permanent.Length; i++ )
			permanent[i] = t.ReadPermanentMip( t.FirstPermanentMip + i );

		// The streamed mips: levels [0, opt) are in the .opt.starpak, [opt, opt + streamed) in the .starpak. Each group is
		// used only if its file is there and every smaller group's is too, so the chain stays whole.
		var opt = t.OptStreamedMipCount;
		var streamed = t.StreamedMipCount;
		var first = t.FirstPermanentMip;
		var segments = new Segment[first];
		if ( streamed + opt > 0 && t.ArraySize == 1 && mount is not null )
		{
			var header = pak.Read( asset.Header, asset.HeaderSize );
			// Some textures (cosmetics especially) have only optional streamed mips: no regular group to load first.
			if ( streamed == 0 || Locate( mount, header, asset.StarpakOffset, pak.StarPaks, opt, streamed, segments ) )
			{
				first -= streamed;
				if ( opt > 0 && Locate( mount, header, asset.OptStarpakOffset, pak.OptStarPaks, 0, opt, segments ) )
					first -= opt;
			}
		}

		return new Reader( mount, $"{pak.Name} {asset.Guid:X16}", t.Width, t.Height, t.FormatIndex, first, segments, permanent );
	}

	/// <summary>Where a streamed mip is: its starpak, position and stored size.</summary>
	readonly record struct Segment( string StarPak, long Position, long Stored );

	/// <summary>Locates mips [first, first + count) in a starpak. False if it isn't installed.</summary>
	static bool Locate( GameMount mount, byte[] header, long starpakOffset, string[] paths, int first, int count, Segment[] segments )
	{
		if ( starpakOffset == -1 )
			return false;
		var index = StarPak.StarpakIndex( starpakOffset );
		if ( index >= paths.Length || mount.GetStarPak( paths[index] ) is null )
			return false;

		// They're stored largest first. From +0x20, one u16 per streamed mip (largest first, opt ones included): its size in
		// pages minus one.
		var position = StarPak.DataOffset( starpakOffset );
		for ( var level = first; level < first + count; level++ )
		{
			var stored = ((long)BitConverter.ToUInt16( header, 0x20 + level * 2 ) + 1) * StarPak.PageSize;
			segments[level] = new Segment( paths[index], position, stored );
			position += stored;
		}
		return true;
	}

	/// <summary>Reads mips from the pak's (kept) and the starpaks' (on demand). Levels count from the asset's largest mip.</summary>
	sealed class Reader( GameMount mount, string name, int width, int height, int format, int first, Segment[] segments, byte[][] permanent ) : ITextureSource
	{
		public int Width => width;
		public int Height => height;
		public int Format => format;
		public int StreamedMipCount => first;
		public int MipCount => segments.Length + permanent.Length - first;

		public void ReadMip( int mip, Span<byte> destination )
		{
			var level = first + mip;
			if ( level >= segments.Length )
			{
				permanent[level - segments.Length].CopyTo( destination );
				return;
			}
			var segment = segments[level];
			// Null once the mount is gone: tells the engine to stop asking.
			var starPak = mount.GetStarPak( segment.StarPak ) ?? throw new ObjectDisposedException( segment.StarPak );
			try
			{
				starPak.ReadSegment( segment.Position, destination, segment.Stored, out _ );
			}
			catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException )
			{
				// Damaged data stays damaged, so it's left blank rather than read again and again.
				destination.Clear();
				Log.Warning( $"{name}: streamed mip {level} could not be decoded: {e.Message}" );
			}
		}
	}
}
