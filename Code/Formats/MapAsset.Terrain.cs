using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// A map's terrain, which newer maps (World's Edge, Broken Moon, Storm Point) have instead of ground meshes. The heights are
/// stored for collision; the game draws the same ones.
/// <para><b>Lump 0x15</b>, 40 bytes: float3 origin, float2 cell size, float height range, u16 cells in x and y (4096), u32
/// size of lump 0x16.</para>
/// <para><b>Tiles</b> are leaves of type 10 in the world's collision tree (see <see cref="ModelCollision"/> for the tree; lumps
/// 0x12 nodes and 0x13 leaves). A tile is u16 x and y of its first point, u8 points in x and y (9, or 17 to 129 where it's
/// flat), u8 unknown, u8 step, float the error its step makes, u32 offset in lump 0x16, float base height, float scale, then
/// its surfaces: a u64 with a bit for each quad between its samples, row by row, set where the surface changes (always in the
/// first), then a u16 for each bit that's set, which counts the surface properties of lump 0x11.</para>
/// <para><b>Lump 0x16</b>: a tile has a byte for every step-th point, both edges included, row by row: 1 to 255 for base to
/// base + 254 * scale, or 0 where there's a hole.</para>
/// </summary>
public sealed partial class MapAsset
{
	const int TerrainHeaderSize = 40, TerrainTile = 10, CollisionList = 3, CollisionNode = 0, CollisionNodeSize = 0x40;

	/// <param name="Size">Cells along each side; there is a height at every corner, so Size + 1 a side.</param>
	/// <param name="Heights">By y, then x; NaN where there is no terrain.</param>
	/// <param name="Surfaces">What each cell is made of (<see cref="SurfaceProperty.Id"/>), by y, then x.</param>
	public sealed record Terrain( System.Numerics.Vector3 Origin, float CellX, float CellY, int Size, float[] Heights, byte[] Surfaces );

	/// <summary>The map's terrain, or null when it has none, read with <paramref name="parallelFor"/> (from, to, body).</summary>
	public Terrain ReadTerrain( Action<int, int, Action<int>> parallelFor )
	{
		int[] lumps = [LumpCollisionNodes, LumpCollisionLeaves, LumpTerrainHeights];
		if ( TryGetLump( LumpTerrain, out _ ) )
			parallelFor( 0, lumps.Length, i => TryGetLump( lumps[i], out _ ) );
		if ( !TryGetLump( LumpTerrain, out var header ) || header.Length < TerrainHeaderSize || !TryGetLump( LumpTerrainHeights, out var samples ) )
			return null;
		int size = BinaryPrimitives.ReadUInt16LittleEndian( header.AsSpan( 24 ) ), height = BinaryPrimitives.ReadUInt16LittleEndian( header.AsSpan( 26 ) );
		if ( size != height || size is 0 or > 8192 )
			throw new InvalidDataException( $"{Name}: a terrain of {size} by {height} cells." );

		var terrain = new Terrain( V3( header, 0 ), F( header, 12 ), F( header, 16 ), size, new float[(size + 1) * (size + 1)], new byte[size * size] );
		Array.Fill( terrain.Heights, float.NaN );
		var leaves = GetLump( LumpCollisionLeaves );
		var tiles = FindTerrainTiles( GetLump( LumpCollisionNodes ), leaves );
		// Finer tiles first, so where two meet the edge follows the coarser one's straight line and leaves no crack.
		tiles.Sort( ( a, b ) => leaves[a + 7].CompareTo( leaves[b + 7] ) );
		if ( !TryGetLump( LumpSurfaceProperties, out var properties ) )
			properties = [];
		// Each band of rows takes the tiles in that order, so the bands can be filled side by side.
		const int Band = 256;
		parallelFor( 0, size / Band + 1, band =>
		{
			foreach ( var tile in tiles )
			{
				AddTerrainTile( terrain, leaves.AsSpan( tile ), samples, band * Band, (band + 1) * Band );
				AddTerrainSurfaces( terrain, leaves.AsSpan( tile ), properties, band * Band, (band + 1) * Band );
			}
		} );

		lock ( _lock )
			foreach ( var id in lumps )
				_cache.Remove( id );
		return terrain;
	}

	/// <summary>The offsets in the leaf lump of the world's terrain tiles.</summary>
	List<int> FindTerrainTiles( byte[] nodes, byte[] leaves )
	{
		// The world is the first brush model; its u32s at +32 and +36 are where its nodes and leaves start.
		var model = GetLump( LumpModels );
		int firstNode = BinaryPrimitives.ReadInt32LittleEndian( model.AsSpan( 32 ) ), firstLeaf = BinaryPrimitives.ReadInt32LittleEndian( model.AsSpan( 36 ) );
		uint Node( int o ) => BinaryPrimitives.ReadUInt32LittleEndian( nodes.AsSpan( o ) );
		uint Leaf( int o ) => BinaryPrimitives.ReadUInt32LittleEndian( leaves.AsSpan( o ) );

		var tiles = new List<int>();
		var pending = new Stack<(uint Type, int Index)>();
		pending.Push( (CollisionNode, 0) );
		// A tree visits each node once: more visits than there are nodes and leaves means it loops.
		var budget = (long)nodes.Length + leaves.Length;
		while ( pending.TryPop( out var child ) )
		{
			if ( --budget < 0 )
				throw new InvalidDataException( $"{Name}: the collision tree doesn't end." );
			if ( child.Type == CollisionNode )
			{
				var o = (firstNode + child.Index) * CollisionNodeSize + 0x30;
				uint a = Node( o ), b = Node( o + 4 ), c = Node( o + 8 ), d = Node( o + 12 );
				pending.Push( (c & 0xF, (int)(a >> 8)) );
				pending.Push( (c >> 4 & 0xF, (int)(b >> 8)) );
				pending.Push( (d & 0xF, (int)(c >> 8)) );
				pending.Push( (d >> 4 & 0xF, (int)(d >> 8)) );
				continue;
			}
			var at = (firstLeaf + child.Index) * 4;
			if ( child.Type == TerrainTile )
				tiles.Add( at );
			else if ( child.Type == CollisionList )
			{
				var count = (int)Leaf( at );
				var leaf = child.Index + 1 + count;
				for ( var i = 0; i < count; i++ )
				{
					var entry = Leaf( at + 4 + i * 4 );
					if ( (entry >> 8 & 0xFF) is TerrainTile or CollisionList )
						pending.Push( (entry >> 8 & 0xFF, leaf) );
					leaf += (int)(entry >> 16);
				}
			}
		}
		return tiles;
	}

	/// <summary>Fills in a tile's heights, those in rows [<paramref name="firstRow"/>, <paramref name="endRow"/>) of the terrain.</summary>
	void AddTerrainTile( Terrain terrain, ReadOnlySpan<byte> tile, byte[] samples, int firstRow, int endRow )
	{
		int x = BinaryPrimitives.ReadUInt16LittleEndian( tile ), y = BinaryPrimitives.ReadUInt16LittleEndian( tile[2..] );
		int width = tile[4], height = tile[5], step = tile[7];
		var offset = BinaryPrimitives.ReadInt32LittleEndian( tile[12..] );
		float bottom = F( tile, 16 ), scale = F( tile, 20 );
		if ( step == 0 || width < 2 || height < 2 || (width - 1) % step != 0 || (height - 1) % step != 0 || x + width > terrain.Size + 1 || y + height > terrain.Size + 1 )
			throw new InvalidDataException( $"{Name}: a bad terrain tile at {x}, {y}." );
		int columns = (width - 1) / step + 1, rows = (height - 1) / step + 1;
		var data = samples.AsSpan( offset, columns * rows );
		float At( ReadOnlySpan<byte> d, int c, int r ) => d[r * columns + c] is var s and not 0 ? bottom + (s - 1) * scale : float.NaN;
		for ( var row = Math.Max( 0, firstRow - y ); row < Math.Min( height, endRow - y ); row++ )
		{
			var r = Math.Min( row / step, rows - 2 );
			var v = (row - r * step) / (float)step;
			var heights = terrain.Heights.AsSpan( (y + row) * (terrain.Size + 1) + x, width );
			for ( var column = 0; column < width; column++ )
			{
				float z;
				if ( step == 1 )
					z = At( data, column, row );
				else
				{
					var c = Math.Min( column / step, columns - 2 );
					var u = (column - c * step) / (float)step;
					z = (At( data, c, r ) * (1 - u) + At( data, c + 1, r ) * u) * (1 - v) + (At( data, c, r + 1 ) * (1 - u) + At( data, c + 1, r + 1 ) * u) * v;
				}
				if ( !float.IsNaN( z ) )
					heights[column] = z;
			}
		}
	}

	/// <summary>Fills in what a tile's cells are made of, those in rows [<paramref name="firstRow"/>, <paramref name="endRow"/>) of the terrain.</summary>
	static void AddTerrainSurfaces( Terrain terrain, ReadOnlySpan<byte> tile, byte[] properties, int firstRow, int endRow )
	{
		int x = BinaryPrimitives.ReadUInt16LittleEndian( tile ), y = BinaryPrimitives.ReadUInt16LittleEndian( tile[2..] );
		int step = tile[7], columns = (tile[4] - 1) / step, rows = (tile[5] - 1) / step;
		var changes = BinaryPrimitives.ReadUInt64LittleEndian( tile[24..] );
		var entry = -1;
		byte surface = 0;
		for ( var quad = 0; quad < rows * columns; quad++ )
		{
			if ( quad < 64 && (changes >> quad & 1) != 0 )
				surface = SurfaceAt( properties, BinaryPrimitives.ReadUInt16LittleEndian( tile[(32 + ++entry * 2)..] ) );
			int left = x + quad % columns * step, top = y + quad / columns * step;
			for ( var row = Math.Max( top, firstRow ); row < Math.Min( top + step, Math.Min( endRow, terrain.Size ) ); row++ )
				terrain.Surfaces.AsSpan( row * terrain.Size + left, step ).Fill( surface );
		}
	}
}

/// <summary>
/// Which ground is where on a map's terrain: an RGBA32UI texture (usage 46) of the map's pak, a texel for every 4 by 4 cells. A
/// texel lists up to five layers, and has 5 bits per cell for which of those are in it: 30 bits of cells in each of its first two
/// u32s and 20 in the third, whose top byte is the fifth layer; the last u32 is the first four. 255 is no layer. A layer is one of
/// the terrain's grounds (<see cref="TerrainCover"/>). A cell with no layer isn't drawn (a city's streets lie over it), but is
/// still solid.
/// <para>A cell has at most three layers, in rising order. How much of each is in the weights texture: red is the first's, green
/// the second's, and the third has the rest. They're the cell's centre's, and blend from one to the next.</para>
/// </summary>
public sealed class TerrainLayers( byte[] texels, int size )
{
	/// <summary>The most layers a cell can list.</summary>
	public const int MaxPerCell = 5;

	/// <summary>Cells along each side.</summary>
	public int Cells => size * 4;

	/// <summary>Writes the layers of a cell to <paramref name="layers"/> and returns how many it has.</summary>
	public int Read( int x, int y, Span<byte> layers )
	{
		if ( (uint)x >= (uint)size * 4 || (uint)y >= (uint)size * 4 )
			return 0;
		var texel = texels.AsSpan( (y / 4 * size + x / 4) * 16, 16 );
		var cell = y % 4 * 4 + x % 4;
		var mask = BinaryPrimitives.ReadUInt32LittleEndian( texel[(cell / 6 * 4)..] ) >> cell % 6 * 5;
		var count = 0;
		for ( var i = 0; i < MaxPerCell; i++ )
		{
			if ( (mask >> i & 1) != 0 )
				layers[count++] = i < 4 ? texel[12 + i] : texel[11];
		}
		return count;
	}

	/// <summary>The side of <see cref="ToRgba8"/>.</summary>
	public int Rgba8Size => size * 2;

	/// <summary>The same bytes as an RGBA8 texture, whose texels are the u32s: a texel's four are two by two.</summary>
	public byte[] ToRgba8()
	{
		var rgba = new byte[texels.Length];
		for ( var y = 0; y < size; y++ )
			for ( var x = 0; x < size; x++ )
			{
				var texel = texels.AsSpan( (y * size + x) * 16, 16 );
				var at = (y * 2 * Rgba8Size + x * 2) * 4;
				texel[..8].CopyTo( rgba.AsSpan( at ) );
				texel[8..].CopyTo( rgba.AsSpan( at + Rgba8Size * 4 ) );
			}
		return rgba;
	}
}
