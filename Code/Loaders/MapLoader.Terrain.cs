using System;
using System.Runtime.InteropServices;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The terrain of the maps that have one (<see cref="MapAsset.ReadTerrain"/>), as a model per square of cells: detailed where
/// the ground is uneven, coarse where it's flat. What covers it is up to its materials (<see cref="TerrainMaterials"/>).
/// </summary>
partial class MapLoader
{
	/// <summary>Cells along a side of one model, and of the blocks its detail is chosen for.</summary>
	const int TerrainChunk = 256, TerrainBlock = 8;

	/// <summary>How far (in units) simplified ground may be from the real one.</summary>
	const float TerrainTolerance = 5f;

	/// <summary>
	/// The coarsest step (in cells) where the drawn ground ends, or more grounds meet than one material shows.
	/// </summary>
	const int TerrainFineStep = 2;

	/// <summary>One model's worth of terrain: what's drawn, by its grounds, and what's solid.</summary>
	sealed class TerrainPart
	{
		public readonly Dictionary<GroundSet, TerrainMesh<TerrainVertex>> Drawn = [];
		public readonly TerrainMesh<Vector3> Solid = new();
		/// <summary>What each solid triangle is made of.</summary>
		public readonly List<byte> SolidSurfaces = [];
	}

	/// <typeparam name="T">What there is at a corner: a vertex, or only its position.</typeparam>
	sealed class TerrainMesh<T> where T : struct
	{
		/// <summary>Vertices by corner, its y in the high half.</summary>
		readonly Dictionary<int, int> _indexOf = [];
		public readonly List<T> Vertices = [];
		public readonly List<int> Indices = [];
		public BBox Bounds;

		/// <summary>The vertex already made for a corner, or -1.</summary>
		public int Find( (int X, int Y) corner ) => _indexOf.TryGetValue( corner.Y << 16 | corner.X, out var index ) ? index : -1;

		public int Add( (int X, int Y) corner, in T vertex )
		{
			var index = Vertices.Count;
			_indexOf[corner.Y << 16 | corner.X] = index;
			Vertices.Add( vertex );
			return index;
		}

		/// <summary>A quad from its corners' vertices, counter-clockwise seen from above.</summary>
		public void AddQuad( ReadOnlySpan<int> index )
		{
			Indices.Add( index[0] );
			Indices.Add( index[1] );
			Indices.Add( index[2] );
			Indices.Add( index[0] );
			Indices.Add( index[2] );
			Indices.Add( index[3] );
		}
	}

	void BuildTerrain( MapAsset bsp, GameObject world )
	{
		if ( bsp is null )
			return;
		using var measure = LoadStats.Measure( "terrain (wall)" );
		if ( bsp.ReadTerrain( ( from, to, body ) => Sandbox.Utility.Parallel.For( from, to, body ) ) is not { } terrain )
			return;
		var pak = Host.GetPak( PakName );
		var cover = ReadTerrainCover( pak );
		var layers = cover is null ? null : ReadTerrainLayers( cover );
		var ground = new TerrainGround( terrain, layers );
		var side = (terrain.Size + TerrainChunk - 1) / TerrainChunk;
		var parts = new TerrainPart[side * side];
		Sandbox.Utility.Parallel.For( 0, parts.Length, i => parts[i] = ground.Build( i % side * TerrainChunk, i / side * TerrainChunk ) );

		var materials = new TerrainMaterials( Host, pak, $"apex/maps/{MapName}/terrain", cover, layers );
		var parent = new GameObject( true, "terrain" ) { Parent = world, IsStatic = true };
		parent.Tags.Add( "world" );
		for ( var i = 0; i < parts.Length; i++ )
			PlaceTerrain( $"terrain_{i % side}_{i / side}", parts[i], materials, parent );
	}

	/// <summary>What the terrain is covered with, or null (and plain) when the pak doesn't say.</summary>
	TerrainCover ReadTerrainCover( RPak pak )
	{
		try
		{
			if ( TerrainCover.Read( pak ) is { } cover )
				return cover;
			Log.Warning( $"{MapName}: nothing says what covers the terrain." );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{MapName}: can't read what covers the terrain: {e.Message}" );
		}
		return null;
	}

	/// <summary>Which layers are where, or null when that can't be read.</summary>
	TerrainLayers ReadTerrainLayers( TerrainCover cover )
	{
		if ( !Host.TryFindAsset( cover.CellsGuid, out var pakName, out var asset ) )
			return null;
		var source = TextureSource.Open( Host, Host.GetPak( pakName ), asset );
		if ( source.Format != (int)TextureFormat.R32G32B32A32_UINT || source.Width != source.Height )
			return null;
		var texels = new byte[source.Width * source.Height * 16];
		source.ReadMip( 0, texels );
		return new TerrainLayers( texels, source.Width );
	}

	void PlaceTerrain( string name, TerrainPart part, TerrainMaterials materials, GameObject parent )
	{
		var solid = part.Solid.Indices.Count > 0;
		if ( part.Drawn.Count == 0 && !solid )
			return;
		var builder = Model.Builder.WithName( $"apex/maps/{MapName}/{name}.vmdl" );
		var used = new List<Material>();
		foreach ( var (grounds, drawn) in part.Drawn )
		{
			var material = materials.Get( grounds );
			used.Add( material );
			var mesh = new Mesh( material );
			mesh.CreateVertexBuffer( drawn.Vertices.Count, CollectionsMarshal.AsSpan( drawn.Vertices ) );
			mesh.CreateIndexBuffer( drawn.Indices.Count, CollectionsMarshal.AsSpan( drawn.Indices ) );
			mesh.Bounds = drawn.Bounds;
			// How large a repeat of the textures is: they're streamed by how large it looks.
			mesh.UvDensity = TerrainMaterials.TileUnits;
			builder.AddMesh( mesh );
		}
		if ( solid )
			builder.AddCollisionMesh( CollectionsMarshal.AsSpan( part.Solid.Vertices ), CollectionsMarshal.AsSpan( part.Solid.Indices ),
				CollectionsMarshal.AsSpan( part.SolidSurfaces ), Host.GetSurface );
		var model = ModelLoader.KeepMaterials( builder.Create(), used );
		_models.Add( model );

		var go = new GameObject( true, name ) { Parent = parent, IsStatic = true };
		go.Tags.Add( "world" );
		if ( used.Count > 0 )
			go.AddComponent<ModelRenderer>().Model = model;
		if ( solid )
			go.AddComponent<ModelCollider>().Model = model;
	}
}
