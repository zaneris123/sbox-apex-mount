using System;
using System.Buffers.Binary;
using System.IO;

namespace ApexMount.Formats;

/// <summary>How one of a terrain's grounds is drawn. Two of them can share a layer asset and differ in tint.</summary>
/// <param name="LayerGuid">Its "llyr" asset (<see cref="TerrainLayerAsset"/>).</param>
/// <param name="IsOverlay">The layer's detail colour is an overlay on its albedo, rather than twice a factor of it.</param>
/// <param name="HasDetail">The layer's detail colour is used at all.</param>
/// <param name="Ramp">How sharply the layer's height cuts it off where it meets another.</param>
/// <param name="Midpoint">The height that leaves its weight as it is.</param>
public sealed record TerrainGroundUse( ulong LayerGuid, (float R, float G, float B) Tint, bool IsOverlay, bool HasDetail, float Ramp, float Midpoint );

/// <summary>
/// What a map's terrain is covered with. The rmap asset of a map that has terrain points to it at +0x60:
/// <code>
/// 0x00 u64  the weights' txtr (usage 47: BC5, a texel a cell)
/// 0x08 u64  the cells' txtr (usage 46, see <see cref="TerrainLayers"/>), whose layer numbers count the grounds below
/// 0x10 ptr  a ground each, 64 bytes: float3 tint, u32, u32 flags (1 stochastic, 2 overlay), float ramp, float midpoint,
///           u32 number among the stochastic ones, float3 detail colour (filled in by the game), u32 has detail, float2 detail UV scale, 8 bytes
/// 0x18 ptr  what's painted on it (roads, tracks), with its control points, tree and hash at 0x20 to 0x50. Not read
/// 0x58 u64  the height map's txtr (usage 48)
/// 0x60 float2 size and float2 corner, in units; u32 x 2 its size in texels, 8 a unit
/// 0x78 u16  grounds; 0x7A u16 painted things
/// 0xB0 ptr  the grounds' llyr GUIDs; 0xB8 ptr those of the layers that are only painted
/// </code>
/// </summary>
/// <param name="Size">What the cells' and weights' textures lie over, in units. Their cells are a little smaller than the steps
/// between the heights, which there is one more of along this than there are steps.</param>
/// <param name="Corner">Where they start.</param>
public sealed record TerrainCover( ulong WeightsGuid, ulong CellsGuid, System.Numerics.Vector2 Size, System.Numerics.Vector2 Corner, TerrainGroundUse[] Grounds )
{
	const int CoverSize = 0xC0, GroundSize = 64, MostGrounds = 255;

	/// <summary>The cover of the map in this pak, or null when it has none.</summary>
	public static TerrainCover Read( RPak pak )
	{
		var map = Array.Find( pak.Assets, a => a.Type == RPak.FourCC( "rmap" ) );
		if ( map.HeaderSize < 0x68 )
			return null;
		var at = pak.ReadPointer( map.Header, 0x60 );
		if ( at is { Index: 0, Offset: 0 } || !at.IsValid || at.Index >= pak.PageCount || at.Offset + CoverSize > pak.PageSize( at.Index ) )
			return null;
		var cover = pak.Read( at, CoverSize );
		System.Numerics.Vector2 V2( int o ) => new( BinaryPrimitives.ReadSingleLittleEndian( cover.AsSpan( o ) ), BinaryPrimitives.ReadSingleLittleEndian( cover.AsSpan( o + 4 ) ) );
		var count = BinaryPrimitives.ReadUInt16LittleEndian( cover.AsSpan( 0x78 ) );
		if ( count is 0 or > MostGrounds || !(V2( 0x60 ).X > 0 && V2( 0x60 ).Y > 0) )
			throw new InvalidDataException( $"{pak.Name}: a terrain of {count} grounds over {V2( 0x60 )}." );

		var grounds = pak.Read( pak.ReadPointer( at, 0x10 ), count * GroundSize );
		var layers = pak.Read( pak.ReadPointer( at, 0xB0 ), count * 8 );
		var uses = new TerrainGroundUse[count];
		for ( var i = 0; i < count; i++ )
		{
			var ground = grounds.AsSpan( i * GroundSize, GroundSize );
			uses[i] = new TerrainGroundUse( BinaryPrimitives.ReadUInt64LittleEndian( layers.AsSpan( i * 8 ) ),
				(BinaryPrimitives.ReadSingleLittleEndian( ground ), BinaryPrimitives.ReadSingleLittleEndian( ground[4..] ), BinaryPrimitives.ReadSingleLittleEndian( ground[8..] )),
				(BinaryPrimitives.ReadUInt32LittleEndian( ground[16..] ) & 2) != 0, BinaryPrimitives.ReadUInt32LittleEndian( ground[44..] ) != 0,
				BinaryPrimitives.ReadSingleLittleEndian( ground[20..] ), BinaryPrimitives.ReadSingleLittleEndian( ground[24..] ) );
		}
		return new TerrainCover( BinaryPrimitives.ReadUInt64LittleEndian( cover ), BinaryPrimitives.ReadUInt64LittleEndian( cover.AsSpan( 8 ) ), V2( 0x60 ), V2( 0x68 ), uses );
	}
}

/// <summary>
/// A layer of ground for terrain, a "llyr" v6 asset (112 byte header): three 2048 x 2048 BC7 textures, all linear.
/// <list type="number">
/// <item>rgb albedo; a the normal's slope along u</item>
/// <item>r unused by the game, b gloss; a the normal's slope along v</item>
/// <item>rgb specular colour; a height, which is also its occlusion (squared)</item>
/// </list>
/// A slope is (a - 128/255) * 2.8676. Half of the layers are stored for stochastic tiling: their albedo is spread to a normal
/// distribution around 0.5, and <see cref="Gaussian"/> turns it back. Some have three more textures, a wide tile of colour
/// variation and normals; the game's terrain shaders only use its average colour (<see cref="Detail"/>), so they aren't read.
/// <code>
/// 0x08 ptr  name
/// 0x10 ptr  256 x u8x4: the albedo for each stored value (null when it's stored as it is); 0x18 ptr its mean at each mip
/// 0x20 u32  0x100 when stochastic; 0x24 u32 tiles (85); 0x2C u32 a tile's side (256)
/// 0x30 u32  size of the first three textures' tiles, u32 of a texture's small mips (21872), ptr 85 x u32 offsets, ptr 85 x u8 compression (3 Oodle)
/// 0x48      the same for the other three; the small mips' size is 0 when there are none
/// 0x60 float3 average colour of the fourth texture
/// </code>
/// <para>
/// All pixels are in the starpak. First each texture's mips from 128 down, uncompressed; right after them, unaligned, the
/// tiles, which their offsets count from. A tile is an Oodle stream of a 256 x 256 piece of the first three textures, one
/// after the other: 64 tiles of mip 0 row by row, 16 of mip 1, 4, and 1.
/// </para>
/// </summary>
public sealed class TerrainLayerAsset
{
	/// <summary>The textures read: the first three.</summary>
	public const int TextureCount = 3;

	/// <summary>Width and height, and how many mips there are.</summary>
	public const int Size = 2048, MipCount = 12;

	const int HeaderSize = 112, TileSide = 256, TileBytes = TileSide * TileSide, TileCount = 85, TiledMips = 4, SmallMipsBytes = 21872;

	/// <summary>What it's a layer of, e.g. "world/dirt/icelandic_dirt_01_wld".</summary>
	public string Name { get; }

	/// <summary>The index of its starpak in the pak's list.</summary>
	public int StarPakIndex { get; }

	/// <summary>The albedo (r, g, b, unused) for each stored value, or null when it's stored as it is.</summary>
	public byte[] Gaussian { get; }

	/// <summary>The average of its colour variation, 0.5 being none.</summary>
	public (float R, float G, float B) Detail { get; }

	readonly long _smallMips, _tiles;
	readonly uint[] _tileOffsets = new uint[TileCount];

	public TerrainLayerAsset( RPak pak, RPak.Asset asset )
	{
		if ( asset.Version != 6 || asset.HeaderSize != HeaderSize || asset.StarpakOffset == -1 )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: llyr v{asset.Version} ({asset.HeaderSize} byte header) is not supported." );
		var header = pak.Read( asset.Header, HeaderSize );
		uint U( int at ) => BinaryPrimitives.ReadUInt32LittleEndian( header.AsSpan( at ) );
		float F( int at ) => BinaryPrimitives.ReadSingleLittleEndian( header.AsSpan( at ) );
		if ( U( 0x24 ) != TileCount || U( 0x2C ) != TileSide || U( 0x34 ) != SmallMipsBytes )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: a layer of {U( 0x24 )} tiles of {U( 0x2C )} is not supported." );

		Name = pak.ReadString( pak.ReadPointer( asset.Header, 0x08 ) )?.Replace( '\\', '/' ).ToLowerInvariant() ?? $"{asset.Guid:X16}";
		StarPakIndex = asset.StarpakIndex;
		Detail = (F( 0x60 ), F( 0x64 ), F( 0x68 ));
		if ( (U( 0x20 ) & 0x100) != 0 )
			Gaussian = pak.Read( pak.ReadPointer( asset.Header, 0x10 ), 256 * 4 );
		_smallMips = asset.StarpakDataOffset;
		_tiles = _smallMips + (U( 0x4C ) == 0 ? 1 : 2) * TextureCount * SmallMipsBytes;
		var offsets = pak.Read( pak.ReadPointer( asset.Header, 0x38 ), TileCount * 4 );
		for ( var i = 0; i < TileCount; i++ )
			_tileOffsets[i] = BinaryPrimitives.ReadUInt32LittleEndian( offsets.AsSpan( i * 4 ) );
	}

	/// <summary>The bytes of a mip of one texture.</summary>
	public static int MipBytes( int mip )
	{
		var blocks = Math.Max( 1, (Size >> mip) / 4 );
		return blocks * blocks * 16;
	}

	/// <summary>Fills <paramref name="destination"/> with a mip of one of the textures, as BC7 blocks. Thread-safe.</summary>
	public void ReadMip( StarPak starPak, int texture, int mip, Span<byte> destination )
	{
		if ( destination.Length != MipBytes( mip ) )
			throw new ArgumentException( $"mip {mip} is {MipBytes( mip )} bytes, not {destination.Length}.", nameof( destination ) );
		if ( mip >= TiledMips )
		{
			var position = _smallMips + texture * SmallMipsBytes;
			for ( var larger = TiledMips; larger < mip; larger++ )
				position += MipBytes( larger );
			starPak.ReadAt( position, destination );
			return;
		}

		var side = Size / TileSide >> mip;
		var first = 0;
		for ( var larger = 0; larger < mip; larger++ )
			first += (Size / TileSide >> larger) * (Size / TileSide >> larger);
		// A row of a tile's blocks, and of the mip's
		const int TileRow = TileSide * 4, TileRows = TileSide / 4;
		var row = side * TileRow;
		var tile = new byte[TextureCount * TileBytes];
		for ( var i = 0; i < side * side; i++ )
		{
			starPak.ReadSegment( _tiles + _tileOffsets[first + i], tile, -1, out _ );
			var piece = tile.AsSpan( texture * TileBytes, TileBytes );
			for ( var y = 0; y < TileRows; y++ )
				piece.Slice( y * TileRow, TileRow ).CopyTo( destination[((i / side * TileRows + y) * row + i % side * TileRow)..] );
		}
	}
}
