using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A map's world geometry: its meshes merged by material into one model per cell, with a collision mesh.
/// </summary>
partial class MapLoader
{
	/// <summary>
	/// World geometry is split into square cells this many units across (by each mesh's centre), one model per cell, so
	/// the renderer and physics can cull parts of a 50,000 unit map.
	/// </summary>
	const float WorldCellSize = 8192;

	/// <summary>What a world mesh is drawn with when its material can't be resolved.</summary>
	internal const string FallbackMaterial = "materials/dev/reflectivity_50.vmat";

	/// <summary>A cell's geometry: one render batch per material, and every solid triangle for its collision mesh.</summary>
	sealed class Cell
	{
		public readonly List<int> Meshes = [];
		public Batch[] Batches;
		public Vector3[] CollisionPositions;
		public int[] CollisionIndices;
		/// <summary>What each solid triangle is made of.</summary>
		public byte[] CollisionSurfaces;
	}

	/// <summary>The meshes of a cell drawn with one material, merged. Its arrays are allocated at their full size, then filled.</summary>
	sealed class Batch( string key, int vertexCount, int indexCount )
	{
		int _vertex, _index;

		public string Key => key;
		public WorldVertex[] Vertices { get; } = new WorldVertex[vertexCount];
		public int[] Indices { get; } = new int[indexCount];
		public BBox Bounds { get; private set; }

		public void Add( MapWorldMesh mesh )
		{
			var source = mesh.Positions;
			var vertices = Vertices.AsSpan( _vertex, source.Length );
			var bounds = _vertex == 0 ? new BBox( source[0], source[0] ) : Bounds;
			for ( var v = 0; v < source.Length; v++ )
			{
				var normal = mesh.Normals is { } normals && v < normals.Length ? normals[v] : Vector3.Zero;
				var uv = mesh.Uv0 is { } uvs && v < uvs.Length ? uvs[v] : Vector2.Zero;
				var lightmapUv = mesh.LightmapUv is { } lightmapUvs && v < lightmapUvs.Length ? lightmapUvs[v] : Vector2.Zero;
				var color = mesh.Colors is { } colors && v < colors.Length ? colors[v] : 0xFFFFFFFFu;
				// Its tangent is worked out once the whole batch is there
				vertices[v] = new WorldVertex
				{
					Position = source[v],
					Normal = normal,
					TexCoord0 = uv,
					TexCoord1 = lightmapUv,
					Color = new Color32( (byte)color, (byte)(color >> 8), (byte)(color >> 16), (byte)(color >> 24) ),
				};
				bounds = bounds.AddPoint( source[v] );
			}
			var indices = Indices.AsSpan( _index, TriangleIndices( mesh ) );
			CopyIndices( mesh.Indices, _vertex, source.Length, indices );
			if ( mesh.Normals is null )
				ComputeNormals( vertices, indices, _vertex );
			Bounds = bounds;
			_vertex += source.Length;
			_index += indices.Length;
		}
	}

	/// <summary>How many of a mesh's indices make whole triangles.</summary>
	static int TriangleIndices( MapWorldMesh mesh ) => mesh.Indices.Length / 3 * 3;

	void BuildWorld( IMapSource map, GameObject world )
	{
		var meshes = map.WorldMeshes;
		if ( meshes is null || meshes.Count == 0 )
			return;

		var (materials, batchKeys) = ResolveWorldMaterials( map.Bsp, meshes );
		var cells = GroupIntoCells( meshes );

		// Vertex and collision data for every cell at once, off the loading thread (as the Quake and GoldSrc mounts build
		// their faces). Only the GPU buffers and models below are created on it.
		using ( LoadStats.Measure( "world cells (wall)" ) )
			Sandbox.Utility.Parallel.For( 0, cells.Length, i => BuildCell( meshes, batchKeys, cells[i].Value ) );

		using var gpu = LoadStats.Measure( "world models" );
		var geometry = new GameObject( true, "world" ) { Parent = world, IsStatic = true };
		geometry.Tags.Add( "world" );
		foreach ( var ((x, y), cell) in cells )
			PlaceCell( $"world_{x}_{y}", cell, materials, geometry );
	}

	/// <summary>
	/// Every material the world is drawn with, by batch key, and each mesh's key: its material's, with its lightmap page only
	/// where the page has a material of its own. Each is resolved once, on the loading thread (Material.Load may build the
	/// material from the pak).
	/// </summary>
	(Dictionary<string, Material> Materials, string[] BatchKeys) ResolveWorldMaterials( MapAsset bsp, IReadOnlyList<MapWorldMesh> meshes )
	{
		using var _ = LoadStats.Measure( "world materials" );
		var materials = new Dictionary<string, Material>();
		var batchKeys = new string[meshes.Count];
		for ( var m = 0; m < meshes.Count; m++ )
		{
			var mesh = meshes[m];
			var key = MaterialKey( mesh );
			if ( !materials.TryGetValue( key, out var material ) )
				materials[key] = material = ResolveMaterial( Host, mesh.MaterialName, mesh.MaterialGuid ) ?? Material.Load( FallbackMaterial );
			batchKeys[m] = key;
			if ( bsp is null || mesh.LightmapPage < 0 || !mesh.Visible )
				continue;
			var pageKey = $"{key}@{mesh.LightmapPage}";
			// The material lit by that page, or the material itself when it makes no variant
			if ( !materials.TryGetValue( pageKey, out var lit ) )
				materials[pageKey] = lit = LightmapMaterial( bsp, material, mesh.LightmapPage ) ?? material;
			if ( !ReferenceEquals( lit, material ) )
				batchKeys[m] = pageKey;
		}
		return (materials, batchKeys);
	}

	/// <summary>The meshes that are drawn or solid, by the cell their centre is in.</summary>
	static KeyValuePair<(int X, int Y), Cell>[] GroupIntoCells( IReadOnlyList<MapWorldMesh> meshes )
	{
		var cells = new Dictionary<(int X, int Y), Cell>();
		for ( var m = 0; m < meshes.Count; m++ )
		{
			var mesh = meshes[m];
			if ( mesh.Positions is not { Length: > 0 } || mesh.Indices is not { Length: >= 3 } || (!mesh.Visible && !mesh.Solid) )
				continue;
			var center = BBox.FromPoints( mesh.Positions ).Center;
			var key = ((int)MathF.Floor( center.x / WorldCellSize ), (int)MathF.Floor( center.y / WorldCellSize ));
			if ( !cells.TryGetValue( key, out var cell ) )
				cells[key] = cell = new Cell();
			cell.Meshes.Add( m );
		}
		return cells.ToArray();
	}

	/// <summary>A built cell as a model and the object that draws it and collides.</summary>
	void PlaceCell( string name, Cell cell, Dictionary<string, Material> materials, GameObject parent )
	{
		var hasRender = cell.Batches.Length > 0;
		var hasCollision = cell.CollisionIndices.Length >= 3;
		if ( !hasRender && !hasCollision )
			return;
		var builder = Model.Builder.WithName( $"apex/maps/{MapName}/{name}.vmdl" );
		foreach ( var batch in cell.Batches )
		{
			var mesh = new Mesh( materials[batch.Key] );
			mesh.CreateVertexBuffer( batch.Vertices.Length, batch.Vertices.AsSpan() );
			mesh.CreateIndexBuffer( batch.Indices.Length, batch.Indices.AsSpan() );
			mesh.Bounds = batch.Bounds;
			builder.AddMesh( mesh );
		}
		if ( hasCollision )
			builder.AddCollisionMesh( cell.CollisionPositions.AsSpan(), cell.CollisionIndices.AsSpan(), cell.CollisionSurfaces, Host.GetSurface );
		// With the material each lightmapped copy was made from: a copy may share its original's textures.
		var model = ModelLoader.KeepMaterials( builder.Create(),
			cell.Batches.SelectMany( b => new[] { materials[b.Key], materials.GetValueOrDefault( b.Key.Split( '@' )[0] ) } ) );
		_models.Add( model );

		var go = new GameObject( true, name ) { Parent = parent, IsStatic = true };
		go.Tags.Add( "world" );
		if ( hasRender )
			go.AddComponent<ModelRenderer>().Model = model;
		if ( hasCollision )
			go.AddComponent<ModelCollider>().Model = model;
	}

	static string MaterialKey( MapWorldMesh mesh ) =>
		mesh.MaterialGuid != 0 ? mesh.MaterialGuid.ToString( "x16" ) : mesh.MaterialName?.ToLowerInvariant() ?? "";

	/// <summary>
	/// A cell's meshes merged by batch key (<paramref name="batchKeys"/>, per mesh: its material, and its lightmap page
	/// where that has a material of its own) into vertex and index arrays, and its solid triangles. Each vertex carries its
	/// texture UV in TexCoord0, its lightmap UV in TexCoord1 (zero when it has none) and its vertex colour.
	/// </summary>
	static void BuildCell( IReadOnlyList<MapWorldMesh> meshes, string[] batchKeys, Cell cell )
	{
		// Count first so every array is allocated once.
		var sizes = new Dictionary<string, (int Vertices, int Indices)>();
		int solidVertices = 0, solidIndices = 0;
		foreach ( var m in cell.Meshes )
		{
			var mesh = meshes[m];
			if ( mesh.Visible )
			{
				var size = sizes.GetValueOrDefault( batchKeys[m] );
				sizes[batchKeys[m]] = (size.Vertices + mesh.Positions.Length, size.Indices + TriangleIndices( mesh ));
			}
			if ( mesh.Solid )
			{
				solidVertices += mesh.Positions.Length;
				solidIndices += TriangleIndices( mesh );
			}
		}

		var batches = sizes.ToDictionary( s => s.Key, s => new Batch( s.Key, s.Value.Vertices, s.Value.Indices ) );
		cell.CollisionPositions = new Vector3[solidVertices];
		cell.CollisionIndices = new int[solidIndices];
		cell.CollisionSurfaces = new byte[solidIndices / 3];
		int vertex = 0, index = 0;
		foreach ( var m in cell.Meshes )
		{
			var mesh = meshes[m];
			if ( mesh.Visible )
				batches[batchKeys[m]].Add( mesh );
			if ( !mesh.Solid )
				continue;
			mesh.Positions.CopyTo( cell.CollisionPositions, vertex );
			CopyIndices( mesh.Indices, vertex, mesh.Positions.Length, cell.CollisionIndices.AsSpan( index, TriangleIndices( mesh ) ) );
			FindSurfaces( mesh, cell.CollisionSurfaces.AsSpan( index / 3, TriangleIndices( mesh ) / 3 ) );
			vertex += mesh.Positions.Length;
			index += TriangleIndices( mesh );
		}

		cell.Batches = batches.Values.ToArray();
		foreach ( var batch in cell.Batches )
			ComputeTangents( batch.Vertices, batch.Indices );
	}

	/// <summary>What each of a mesh's triangles is made of: the layer there's most of. The game's own collision has the same.</summary>
	static void FindSurfaces( MapWorldMesh mesh, Span<byte> surfaces )
	{
		surfaces.Fill( mesh.Surface );
		if ( mesh.UpperSurface == mesh.Surface || mesh.Colors is not { } colors )
			return;
		const uint half = 3 * 255 / 2;
		uint Alpha( int index ) => (uint)index < (uint)colors.Length ? colors[index] >> 24 : 0;
		for ( var t = 0; t < surfaces.Length; t++ )
			if ( Alpha( mesh.Indices[t * 3] ) + Alpha( mesh.Indices[t * 3 + 1] ) + Alpha( mesh.Indices[t * 3 + 2] ) > half )
				surfaces[t] = mesh.UpperSurface;
	}

	/// <summary>
	/// A mesh's triangle list offset to where its vertices went, flipped to the engine's winding. An index out of range
	/// (a broken mesh) collapses its triangle onto the mesh's first vertex rather than reading another mesh's.
	/// </summary>
	static void CopyIndices( int[] indices, int offset, int vertexCount, Span<int> target )
	{
		for ( var t = 0; t < target.Length; t += 3 )
		{
			int a = indices[t], b = indices[t + 1], c = indices[t + 2];
			if ( (uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount )
				a = b = c = 0;
			target[t] = offset + a;
			target[t + 1] = offset + c;
			target[t + 2] = offset + b;
		}
	}

	/// <summary>Area-weighted vertex normals, for meshes the map gives none.</summary>
	static void ComputeNormals( Span<WorldVertex> vertices, Span<int> indices, int offset )
	{
		for ( var i = 0; i + 2 < indices.Length; i += 3 )
		{
			int a = indices[i] - offset, b = indices[i + 1] - offset, c = indices[i + 2] - offset;
			var normal = Vector3.Cross( vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position );
			vertices[a].Normal += normal;
			vertices[b].Normal += normal;
			vertices[c].Normal += normal;
		}
		for ( var v = 0; v < vertices.Length; v++ )
			vertices[v].Normal = vertices[v].Normal.LengthSquared > 1e-12f ? vertices[v].Normal.Normal : Vector3.Up;
	}

	/// <summary>Per-vertex tangents from the UVs, as RespawnMapLoader computes them.</summary>
	static void ComputeTangents( WorldVertex[] vertices, int[] indices )
	{
		var tangents = new Vector3[vertices.Length];
		for ( var i = 0; i + 2 < indices.Length; i += 3 )
		{
			var (a, b, c) = (vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]);
			var edge1 = b.Position - a.Position;
			var edge2 = c.Position - a.Position;
			var du1 = b.TexCoord0.x - a.TexCoord0.x;
			var dv1 = b.TexCoord0.y - a.TexCoord0.y;
			var du2 = c.TexCoord0.x - a.TexCoord0.x;
			var dv2 = c.TexCoord0.y - a.TexCoord0.y;
			var determinant = du1 * dv2 - du2 * dv1;
			if ( MathF.Abs( determinant ) < 1e-12f )
				continue;
			var tangent = (edge1 * dv2 - edge2 * dv1) / determinant;
			tangents[indices[i]] += tangent;
			tangents[indices[i + 1]] += tangent;
			tangents[indices[i + 2]] += tangent;
		}
		for ( var i = 0; i < vertices.Length; i++ )
		{
			var normal = vertices[i].Normal;
			var tangent = tangents[i] - normal * Vector3.Dot( normal, tangents[i] );
			if ( tangent.LengthSquared < 1e-12f )
				tangent = Vector3.Cross( MathF.Abs( normal.z ) > 0.9f ? Vector3.Forward : Vector3.Up, normal );
			vertices[i].Tangent = new Vector4( tangent.Normal, -1 );
		}
	}

	/// <summary>A world material by its name or GUID, loaded through the mount. Null when the mount has none.</summary>
	internal static Material ResolveMaterial( GameMount mount, string nameOrNull, ulong guid )
	{
		var built = guid != 0 ? mount.GetMaterial( guid ) : null;
		if ( built is { IsValid: true, IsError: false } )
			return built;
		var path = ResourceIndex.Find( mount, ResourceType.Material, nameOrNull, guid );
		if ( path is null )
			return null;
		var material = Material.Load( path );
		return material is { IsValid: true, IsError: false } ? material : null;
	}
}
