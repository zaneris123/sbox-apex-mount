using System;
using System.Buffers.Binary;
using System.IO;
using ApexMount.RTech;

namespace ApexMount.Formats;

/// <summary>
/// An interface image: a uiia asset (version 2, header size 0x40). It has no name, only its GUID.
/// <para>
/// Header layout:
/// <code>
/// 0x00 u64     name pointer (zero in retail)
/// 0x08 i64     -1
/// 0x10 u16     size in the starpak in 4 KiB pages
/// 0x12 u8      bits 0-1 the small version's tiles, bits 2-3 the full one's: 0 none, 1 all BC1, 2 all BC7, 3 a table says;
///              bits 4-5 the full one's compression: 0 none, 1 RTech, 2 Snowflake; bits 6 and 7 clear: it repeats across, down
/// 0x18 u16     width and height of the whole image
/// 0x20 f32[4]  the part of it that has pixels: minus left, minus top, right, bottom, as fractions of it
/// 0x30 f32[4]  the same the other way round, for the shader
/// </code>
/// The data has at 0x20 the u16 width and height of the part with pixels, at 0x24 those of its small version (32 pixels
/// or less on the short side), at 0x28 the pointer to that one's tiles, at 0x40. The full version is in the starpak, or is
/// left out when the small one is just as big.
/// </para>
/// <para>
/// Tiles are 32x32 pixels, 31 apart: each shares its last pixels with the next one. An image that repeats has one more pixel
/// before its first and after its last. A tile's 4x4 blocks are in Z order. A table has a u32 for each tile: 0x40 BC1
/// or 0x41 BC7 in the top byte and where its blocks start (from the table's start) in the rest, 0x80 for an empty one, or 0xC0 and
/// the number of the tile it's a copy of.
/// </para>
/// </summary>
public sealed class UiImageAsset
{
	public const int SupportedVersion = 2;
	const int HeaderSize = 0x40, DataSize = 0x40;

	/// <summary>The widest and highest a texture can be.</summary>
	const int MaxSize = 16384;
	const int TileSize = 32, TileStep = TileSize - 1, TileBlocks = 64;
	const int Bc1Tile = 0x40, Bc7Tile = 0x41, CopiedTile = 0xC0;

	static readonly uint Uiia = RPak.FourCC( "uiia" );

	enum Tiles { None, Bc1, Bc7, Table }
	enum Compression { None, RTech, Snowflake }

	/// <summary>The whole image's size, with the empty edges that are left out of its pixels.</summary>
	public int Width { get; }
	public int Height { get; }

	/// <summary>Whether the full version is in a starpak, at <see cref="RPak.Asset.StarpakOffset"/>.</summary>
	public bool IsStreamed => _tiles != Tiles.None;
	/// <summary>The bytes it takes there.</summary>
	public int StreamedSize { get; }

	readonly RPak _pak;
	readonly RPak.Asset _asset;
	readonly Tiles _smallTiles, _tiles;
	readonly Compression _compression;
	readonly bool _repeatsAcross, _repeatsDown;
	readonly int _left, _top, _partWidth, _partHeight, _smallWidth, _smallHeight;

	public static bool CanRead( RPak.Asset asset ) => asset.Type == Uiia && asset.Version == SupportedVersion && asset.HeaderSize >= HeaderSize;

	public UiImageAsset( RPak pak, RPak.Asset asset )
	{
		if ( !CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: uiia v{asset.Version} ({asset.HeaderSize} byte header) is not supported." );
		(_pak, _asset) = (pak, asset);
		var header = pak.Read( asset.Header, HeaderSize ).AsSpan();
		var data = pak.Read( asset.Data, DataSize ).AsSpan();

		StreamedSize = BinaryPrimitives.ReadUInt16LittleEndian( header[0x10..] ) * StarPak.PageSize;
		var flags = header[0x12];
		_smallTiles = (Tiles)(flags & 3);
		_tiles = (Tiles)(flags >> 2 & 3);
		_compression = (Compression)(flags >> 4 & 3);
		_repeatsAcross = (flags & 0x40) == 0;
		_repeatsDown = (flags & 0x80) == 0;
		Width = BinaryPrimitives.ReadUInt16LittleEndian( header[0x18..] );
		Height = BinaryPrimitives.ReadUInt16LittleEndian( header[0x1A..] );
		_partWidth = BinaryPrimitives.ReadUInt16LittleEndian( data[0x20..] );
		_partHeight = BinaryPrimitives.ReadUInt16LittleEndian( data[0x22..] );
		_smallWidth = BinaryPrimitives.ReadUInt16LittleEndian( data[0x24..] );
		_smallHeight = BinaryPrimitives.ReadUInt16LittleEndian( data[0x26..] );
		var (left, top) = (-BinaryPrimitives.ReadSingleLittleEndian( header[0x20..] ) * Width, -BinaryPrimitives.ReadSingleLittleEndian( header[0x24..] ) * Height);
		if ( Width is 0 or > MaxSize || Height is 0 or > MaxSize || _partWidth == 0 || _partHeight == 0 || _smallWidth == 0 || _smallHeight == 0
			|| !(left > -1 && top > -1 && left + _partWidth < Width + 1 && top + _partHeight < Height + 1) )
			throw new InvalidDataException( $"{pak.Name} {asset.Guid:X16}: the image has an invalid size." );
		(_left, _top) = ((int)MathF.Round( left ), (int)MathF.Round( top ));
	}

	/// <summary>
	/// The whole image as RGBA bytes, row by row.
	/// </summary>
	/// <param name="streamed">
	/// What the starpak has for it, then <see cref="Slack"/> bytes of anything. Null when it isn't installed: the small version is stretched.
	/// </param>
	public byte[] Decode( byte[] streamed )
	{
		var image = new byte[Width * Height * 4];
		if ( IsStreamed && streamed is not null )
		{
			var (tiles, length) = Decompress( streamed );
			DecodeTiles( tiles.AsSpan( 0, length ), _tiles, _partWidth, _partHeight, image, _left, _top, Width, Height );
			return image;
		}

		var room = _pak.PageSize( _asset.Data.Index ) - _asset.Data.Offset - DataSize;
		var small = _pak.Read( _asset.Data with { Offset = _asset.Data.Offset + DataSize }, Math.Min( room, MaxTileBytes( _smallTiles, _smallWidth, _smallHeight ) ) );
		if ( (_smallWidth, _smallHeight) == (_partWidth, _partHeight) )
		{
			DecodeTiles( small, _smallTiles, _smallWidth, _smallHeight, image, _left, _top, Width, Height );
			return image;
		}
		var pixels = new byte[_smallWidth * _smallHeight * 4];
		DecodeTiles( small, _smallTiles, _smallWidth, _smallHeight, pixels, 0, 0, _smallWidth, _smallHeight );
		Stretch( pixels, image );
		return image;
	}

	/// <summary>Bytes to leave after the streamed ones.</summary>
	public const int Slack = RTechDecoder.Padding;

	(byte[] Data, int Length) Decompress( byte[] streamed )
	{
		var most = MaxTileBytes( _tiles, _partWidth, _partHeight );
		switch ( _compression )
		{
			case Compression.None:
				return (streamed, streamed.Length - Slack);
			case Compression.RTech:
				var data = RTechDecoder.Decompress( streamed, most, out var length );
				return (data, length);
			case Compression.Snowflake:
				data = SnowflakeDecoder.Decompress( streamed.AsSpan( 0, streamed.Length - Slack ), most );
				return (data, data.Length);
			default:
				throw new NotSupportedException( $"{_pak.Name} {_asset.Guid:X16}: compression {(int)_compression} is not supported." );
		}
	}

	int TilesAcross( int width ) => (width + (_repeatsAcross ? 2 : 0) - 1 + TileStep - 1) / TileStep;
	int TilesDown( int height ) => (height + (_repeatsDown ? 2 : 0) - 1 + TileStep - 1) / TileStep;

	/// <summary>The most bytes an image's tiles and their table take, with room for what aligns them.</summary>
	int MaxTileBytes( Tiles tiles, int width, int height )
	{
		var count = (long)Math.Max( 1, TilesAcross( width ) ) * Math.Max( 1, TilesDown( height ) );
		var bytes = tiles switch { Tiles.Bc1 => count * 512, Tiles.Bc7 => count * 1024, _ => count * (1024 + 4) + 64 };
		return (int)Math.Min( bytes, int.MaxValue / 2 );
	}

	/// <summary>Decodes an image's tiles into a part of a bigger one.</summary>
	void DecodeTiles( ReadOnlySpan<byte> data, Tiles kind, int width, int height, byte[] image, int left, int top, int imageWidth, int imageHeight )
	{
		if ( kind == Tiles.None )
			throw new InvalidDataException( $"{_pak.Name} {_asset.Guid:X16}: the image has no pixels." );
		int across = Math.Max( 1, TilesAcross( width ) ), down = Math.Max( 1, TilesDown( height ) );
		Span<byte> pixels = stackalloc byte[64];
		for ( var tile = 0; tile < across * down; tile++ )
		{
			var (format, at) = FindTile( data, kind, tile, across * down );
			if ( format is not (Bc1Tile or Bc7Tile) )
				continue;
			var blockSize = format == Bc7Tile ? Bc7Decoder.BlockSize : BlockDecoder.Bc1BlockSize;
			if ( at + TileBlocks * blockSize > data.Length )
				throw new InvalidDataException( $"{_pak.Name} {_asset.Guid:X16}: a tile is outside the image's data." );
			int tileX = tile % across * TileStep - (_repeatsAcross ? 1 : 0), tileY = tile / across * TileStep - (_repeatsDown ? 1 : 0);
			for ( var block = 0; block < TileBlocks; block++ )
			{
				// In Z order: the even bits of a block's number are its column, the odd ones its row.
				int x = tileX + ((block & 1) | (block >> 1 & 2) | (block >> 2 & 4)) * 4, y = tileY + ((block >> 1 & 1) | (block >> 2 & 2) | (block >> 3 & 4)) * 4;
				if ( x >= width || y >= height )
					continue;
				var bytes = data.Slice( at + block * blockSize, blockSize );
				if ( format == Bc7Tile )
					Bc7Decoder.Decode( bytes, pixels );
				else
					BlockDecoder.DecodeBc1( bytes, pixels );
				for ( var i = 0; i < 16; i++ )
				{
					int px = x + (i & 3), py = y + (i >> 2);
					if ( px < 0 || py < 0 || px >= width || py >= height )
						continue;
					(px, py) = (px + left, py + top);
					if ( px < imageWidth && py < imageHeight && px >= 0 && py >= 0 )
						pixels.Slice( i * 4, 4 ).CopyTo( image.AsSpan( (py * imageWidth + px) * 4 ) );
				}
			}
		}
	}

	/// <summary>A tile's format and where its blocks start.</summary>
	(int Format, int At) FindTile( ReadOnlySpan<byte> data, Tiles kind, int tile, int count )
	{
		if ( kind != Tiles.Table )
			return kind == Tiles.Bc7 ? (Bc7Tile, tile * TileBlocks * Bc7Decoder.BlockSize) : (Bc1Tile, tile * TileBlocks * BlockDecoder.Bc1BlockSize);
		if ( data.Length < count * 4 )
			throw new InvalidDataException( $"{_pak.Name} {_asset.Guid:X16}: the image's table is cut off." );
		var entry = BinaryPrimitives.ReadUInt32LittleEndian( data[(tile * 4)..] );
		if ( entry >> 24 == CopiedTile )
		{
			var other = (int)(entry & 0xFFFFFF);
			if ( other >= count )
				throw new InvalidDataException( $"{_pak.Name} {_asset.Guid:X16}: a tile is a copy of one that isn't there." );
			entry = BinaryPrimitives.ReadUInt32LittleEndian( data[(other * 4)..] );
		}
		return ((int)(entry >> 24), (int)(entry & 0xFFFFFF));
	}

	/// <summary>Fills the part of the image that has pixels with a smaller version of it.</summary>
	void Stretch( byte[] small, byte[] image )
	{
		for ( var y = 0; y < _partHeight; y++ )
			for ( var x = 0; x < _partWidth; x++ )
			{
				if ( x + _left < 0 || x + _left >= Width || y + _top < 0 || y + _top >= Height )
					continue;
				float fromX = Math.Clamp( (x + 0.5f) * _smallWidth / _partWidth - 0.5f, 0, _smallWidth - 1 ), fromY = Math.Clamp( (y + 0.5f) * _smallHeight / _partHeight - 0.5f, 0, _smallHeight - 1 );
				int x0 = (int)fromX, y0 = (int)fromY, x1 = Math.Min( x0 + 1, _smallWidth - 1 ), y1 = Math.Min( y0 + 1, _smallHeight - 1 );
				float right = fromX - x0, below = fromY - y0;
				var to = ((y + _top) * Width + x + _left) * 4;
				for ( var c = 0; c < 4; c++ )
				{
					var upper = small[(y0 * _smallWidth + x0) * 4 + c] * (1 - right) + small[(y0 * _smallWidth + x1) * 4 + c] * right;
					var lower = small[(y1 * _smallWidth + x0) * 4 + c] * (1 - right) + small[(y1 * _smallWidth + x1) * 4 + c] * right;
					image[to + c] = (byte)(upper * (1 - below) + lower * below + 0.5f);
				}
			}
	}
}
