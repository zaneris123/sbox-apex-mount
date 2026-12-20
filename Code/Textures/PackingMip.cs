using System;
using System.Buffers.Binary;
using System.IO;
using ApexMount.Formats;

namespace ApexMount.Textures;

/// <summary>One mip of a texture, as stored (block compressed or raw), with its size and format index.</summary>
public sealed record MipData( int Format, int Width, int Height, byte[] Data );

/// <summary>
/// Reads the one mip the material packer decodes: the largest no bigger than a size, reading only that mip (from the
/// pak or a starpak) rather than the whole chain. Free of s&amp;box types.
/// </summary>
public static class PackingMip
{
	/// <summary>
	/// The largest mip of a txtr asset whose width and height are at most <paramref name="maxSize"/> (else the smallest
	/// one), read alone. Matches loading the full chain the way TextureSource.Open does and picking from it: a streamed mip
	/// that can't be read (missing starpak, unported codec) falls back to the largest mip of the next smaller group.
	/// </summary>
	/// <param name="getStarPak">A starpak by the path the pak lists, or null when it isn't installed.</param>
	/// <param name="warn">Gets a message when a streamed mip is skipped.</param>
	public static MipData Read( RPak pak, RPak.Asset asset, Func<string, StarPak> getStarPak, int maxSize, Action<string> warn = null )
	{
		if ( !TextureAsset.CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: txtr v{asset.Version} ({asset.HeaderSize} byte header) is not supported." );

		var t = TextureAsset.Read( pak, asset );
		if ( t.PermanentMipCount == 0 )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: no mips are stored in the pak (streamed only)." );

		var opt = t.OptStreamedMipCount;
		var streamed = t.StreamedMipCount;
		var firstPermanent = t.FirstPermanentMip;

		// The level wanted, out of all of them.
		var level = 0;
		while ( level < t.MipCount - 1 && Math.Max( t.Mips[level].Width, t.Mips[level].Height ) > maxSize )
			level++;

		if ( level < firstPermanent && streamed + opt > 0 && t.ArraySize == 1 && getStarPak is not null )
		{
			byte[] header = null;
			// In the .opt.starpak: used only if the regular group exists (its loading is what the full read requires first).
			if ( level < opt )
			{
				header = pak.Read( asset.Header, asset.HeaderSize );
				var data = ReadStreamed( pak, asset, t, header, asset.OptStarpakOffset, pak.OptStarPaks, 0, level, getStarPak, warn );
				if ( data is not null )
					return new MipData( t.FormatIndex, t.Mips[level].Width, t.Mips[level].Height, data );
				level = opt; // the largest regular streamed mip
			}
			if ( level < firstPermanent && streamed > 0 )
			{
				header ??= pak.Read( asset.Header, asset.HeaderSize );
				var data = ReadStreamed( pak, asset, t, header, asset.StarpakOffset, pak.StarPaks, opt, level, getStarPak, warn );
				if ( data is not null )
					return new MipData( t.FormatIndex, t.Mips[level].Width, t.Mips[level].Height, data );
			}
		}

		level = Math.Max( level, firstPermanent );
		return new MipData( t.FormatIndex, t.Mips[level].Width, t.Mips[level].Height, t.ReadPermanentMip( level, 0 ) );
	}

	/// <summary>
	/// Reads streamed mip <paramref name="level"/> from the starpak group that starts at <paramref name="groupFirst"/>, or
	/// null if the starpak is missing or the data can't be decoded.
	/// </summary>
	static byte[] ReadStreamed( RPak pak, RPak.Asset asset, TextureAsset t, byte[] header, long starpakOffset, string[] paths,
		int groupFirst, int level, Func<string, StarPak> getStarPak, Action<string> warn )
	{
		if ( starpakOffset == -1 )
			return null;
		var index = StarPak.StarpakIndex( starpakOffset );
		if ( index >= paths.Length )
			return null;

		try
		{
			var starPak = getStarPak( paths[index] );
			if ( starPak is null )
				return null;

			// From +0x20, one u16 per streamed mip (largest first, opt ones included): its size in pages minus one.
			var position = StarPak.DataOffset( starpakOffset );
			for ( var l = groupFirst; l < level; l++ )
				position += Stored( header, l );
			return starPak.ReadSegment( position, t.Mips[level].Size, Stored( header, level ), out _ );
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			warn?.Invoke( $"{pak.Name} {asset.Guid:X16}: streamed mip {level} skipped: {e.Message}" );
			return null;
		}

		static long Stored( byte[] header, int level ) => ((long)BinaryPrimitives.ReadUInt16LittleEndian( header.AsSpan( 0x20 + level * 2 ) ) + 1) * StarPak.PageSize;
	}
}
