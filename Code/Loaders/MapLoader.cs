using System;
using System.Globalization;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Builds a map's scene from its pak's rmap asset, as the Titanfall 2 mount's RespawnMapLoader builds a BSP's: the world
/// as static models (meshes batched by material) with a <see cref="ModelCollider"/>, static props and model entities as
/// <see cref="ModelRenderer"/> + <see cref="ModelCollider"/> objects sharing one <see cref="Model"/> per prop model, the
/// sun and sky from light_environment, and spawn points. The pak is opened only here, when the map is loaded.
/// </summary>
internal sealed partial class MapLoader : SceneLoader<GameMount>
{
	public MapLoader( string pakName, string requestedName = null, bool redirect = false )
	{
		PakName = pakName;
		MapName = System.IO.Path.GetFileNameWithoutExtension( pakName ).ToLowerInvariant();
		RequestedName = requestedName;
		IsRedirect = redirect;
	}

	/// <summary>
	/// The name this entry is registered under when it isn't the map's own: a version-free "latest" name
	/// ("mp_rr_desertlands"), or an older version that's no longer installed ("mp_rr_desertlands_mu4"). Null for the map itself.
	/// </summary>
	public string RequestedName { get; }

	/// <summary>Whether this entry stands in for a version that isn't installed (loading it logs a warning).</summary>
	public bool IsRedirect { get; }

	/// <summary>The map pak's file name, e.g. "mp_rr_olympus_mu3.rpak".</summary>
	public string PakName { get; }

	/// <summary>The map's name, e.g. "mp_rr_olympus_mu3".</summary>
	public string MapName { get; }

	public override string Title => RequestedName is null ? MapName
		: IsRedirect ? $"{RequestedName} (not installed: loads {MapName})" : $"{RequestedName} (latest: {MapName})";

	/// <summary>
	/// Respawn winds triangles the other way round from the engine (the Titanfall 2 mount swaps the last two corners of
	/// each). Turn off if the rmap's index order turns out to be the engine's already.
	/// </summary>
	public static bool FlipWinding { get; set; } = true;

	/// <summary>
	/// World geometry is split into square cells this many units across (by each mesh's centre), one model per cell, so
	/// the renderer and physics can cull parts of a 50,000 unit map. 0 builds a single world model, as RespawnMapLoader does.
	/// </summary>
	public static float WorldCellSize { get; set; } = 8192;

	/// <summary>Whether the map scenes' navmeshes generate jump and drop links (the engine's default for mount scenes).</summary>
	public static bool GenerateNavMeshLinks { get; set; }

	/// <summary>What a world mesh is drawn with when its material can't be resolved.</summary>
	const string FallbackMaterial = "materials/dev/reflectivity_50.vmat";

	/// <summary>Light colours carry a 0-255 brightness; this maps them onto s&amp;box intensities (as RespawnMapLoader).</summary>
	const float LightScale = 0.5f;

	/// <summary>How many models or materials are read at a time: enough to keep every core busy.</summary>
	const int PrefetchBatch = 64;

	/// <summary>Spawn point classnames, the first being preferred.</summary>
	static readonly string[] SpawnClasses = ["info_spawnpoint_human_start", "info_spawnpoint_human", "info_player_start"];

	/// <summary>The models this scene built, kept alive while it's loaded (the serialized scene finds them by name).</summary>
	readonly List<Model> _models = [];

	/// <summary>The models and materials read for the map being built, kept until it uses them: the mount only caches weakly.</summary>
	readonly List<object> _prefetched = [];

	protected override void OnSceneUnloaded() => Release();

	protected override void OnShutdown() => Release();

	/// <summary>Lets go of what was kept for the scene.</summary>
	void Release()
	{
		_models.Clear();
		_probeTextures.Clear();
	}

	/// <summary>Drops the name indexes, which refer to the mount (it's shutting down).</summary>
	internal static void ReleaseIndexes() => ResourceIndex.Clear();

	/// <summary>The largest texture in the map's _loadscreen pak (a small pak; the map pak itself isn't opened).</summary>
	protected override Texture GetThumbnail()
	{
		var name = $"{MapName}_loadscreen.rpak";
		if ( !Host.BasePaks.Contains( name, StringComparer.OrdinalIgnoreCase ) )
			return null;
		try
		{
			var pak = Host.GetPak( name );
			var txtr = RPak.FourCC( "txtr" );
			ITextureSource best = null;
			foreach ( var asset in pak.Assets )
			{
				if ( asset.Type != txtr )
					continue;
				try
				{
					var source = TextureSource.Open( Host, pak, asset );
					if ( best is null || source.Width * source.Height > best.Width * best.Height )
						best = source;
				}
				catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
				{
				}
			}
			return best is null ? null : TextureLoader.Create( best, $"{MapName} thumbnail" );
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			return null;
		}
	}

	protected override void BuildScene()
	{
		if ( IsRedirect )
			Log.Warning( $"{RequestedName} isn't installed (Apex has updated it); loading {MapName}, the installed version, instead." );
		_models.Clear();
		LoadStats.Reset();

		// The engine gives every mount scene a navmesh with jump and drop links. A battle royale map makes tens of
		// thousands of links, whose editor gizmos stall the scene view, so the links are left off: the navmesh itself
		// stays, and its GenerateLinks setting turns them back on.
		if ( Game.ActiveScene is { } scene )
			scene.NavMesh.GenerateLinks = GenerateNavMeshLinks;

		var timer = System.Diagnostics.Stopwatch.StartNew();
		var pak = Host.GetPak( PakName );
		var asset = MapSource.FindMapAsset( pak ) ?? throw new InvalidDataException( $"{PakName} has no rmap asset." );
		var map = MapSource.Open( Host, pak, asset );
		var readSeconds = timer.Elapsed.TotalSeconds;

		// Decode the models and read the materials this map uses in parallel, so the build only creates GPU
		// resources (one at a time on this thread). Prop models are by GUID or name; entity models by name.
		var modelGuids = new HashSet<ulong>();
		foreach ( var prop in map.StaticProps ?? [] )
			modelGuids.Add( prop.ModelGuid != 0 ? prop.ModelGuid : prop.ModelName is { } n ? Host.FindModelGuid( n ) : 0 );
		foreach ( var e in map.Entities ?? [] )
			if ( e.GetValueOrDefault( "model" ) is { } m && m.EndsWith( ".rmdl", StringComparison.OrdinalIgnoreCase ) )
				modelGuids.Add( Host.FindModelGuid( m.Replace( '\\', '/' ) ) );
		var materialGuids = (map.WorldMeshes ?? []).Select( w => w.MaterialGuid ).Where( g => g != 0 ).ToHashSet();
		try
		{
			BuildPrefetched( map, modelGuids, materialGuids, timer, readSeconds );
		}
		finally
		{
			// Whatever the prefetch read but the build didn't place is only CPU data now: let it go.
			Host.DropPrepared();
			_prefetched.Clear();
		}
	}

	void BuildPrefetched( IMapSource map, HashSet<ulong> modelGuids, HashSet<ulong> materialGuids, System.Diagnostics.Stopwatch timer, double readSeconds )
	{
		// A batch at a time, each built before the next is read, so the CPU never holds the whole map's textures.
		foreach ( var batch in Host.InPakOrder( materialGuids ).Chunk( PrefetchBatch ) )
		{
			Host.Prefetch( [], batch );
			foreach ( var guid in batch )
				_prefetched.Add( Host.GetMaterial( guid ) );
		}
		foreach ( var batch in Host.InPakOrder( modelGuids.Where( g => g != 0 ) ).Chunk( PrefetchBatch ) )
		{
			Host.Prefetch( batch, [] );
			foreach ( var guid in batch )
				_prefetched.Add( Host.GetModel( guid ) );
		}
		var prefetchSeconds = timer.Elapsed.TotalSeconds - readSeconds;
		readSeconds += prefetchSeconds;

		var world = new GameObject( true, "worldspawn" );
		BuildWorld( map, world );
		var worldSeconds = timer.Elapsed.TotalSeconds - readSeconds;

		var models = new Dictionary<(ulong Guid, string Name), Model>();
		var propCount = BuildStaticProps( map, world, models );
		var propSeconds = timer.Elapsed.TotalSeconds - readSeconds - worldSeconds;

		var entityStart = timer.Elapsed.TotalSeconds;
		BuildEntities( map, world, models );
		BuildEnvironment( map, map.Bsp, world );
		var entitySeconds = timer.Elapsed.TotalSeconds - entityStart;
		Log.Info( $"{MapName}: built in {timer.Elapsed.TotalSeconds:0.0}s (read + prefetch {readSeconds:0.0}s, prefetch {prefetchSeconds:0.0}s, world {worldSeconds:0.0}s, "
			+ $"{propCount} static props of {models.Count(m => m.Value is not null)} models {propSeconds:0.0}s). Props: {PropTimes}, entities {entitySeconds:0.0}s. Stages: {LoadStats.Report()}. Cache: {Host.CacheReport()}" );
	}

	// ------------------------------------------------------------------------------------------------------------
	// World
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>A cell's geometry: one render batch per material, and every solid triangle for its collision mesh.</summary>
	sealed class Cell
	{
		public readonly List<int> Meshes = [];
		public (string Key, Vertex[] Vertices, int[] Indices, BBox Bounds)[] Batches;
		public Vector3[] CollisionPositions;
		public int[] CollisionIndices;
	}

	void BuildWorld( IMapSource map, GameObject world )
	{
		var meshes = map.WorldMeshes;
		if ( meshes is null || meshes.Count == 0 )
			return;

		// Resolve each material once, here on the loading thread (Material.Load may build the material from the pak), and
		// its lightmapped variant once per page. Each mesh's batch key is its material's, with the page only where the page
		// has a material of its own.
		var materials = new Dictionary<string, Material>();
		var batchKeys = new string[meshes.Count];
		var bsp = map.Bsp;
		using ( LoadStats.Measure( "world materials" ) )
		{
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
				// MapLoader.Environment.cs: the material lit by that page, or the material itself when it makes no variant
				if ( !materials.TryGetValue( pageKey, out var lit ) )
					materials[pageKey] = lit = LightmapMaterial( bsp, material, mesh.LightmapPage ) ?? material;
				if ( !ReferenceEquals( lit, material ) )
					batchKeys[m] = pageKey;
			}
		}

		// Group meshes into cells by their centre.
		var cells = new Dictionary<(int X, int Y), Cell>();
		for ( var m = 0; m < meshes.Count; m++ )
		{
			var mesh = meshes[m];
			if ( mesh.Positions is not { Length: > 0 } || mesh.Indices is not { Length: >= 3 } || (!mesh.Visible && !mesh.Solid) )
				continue;
			if ( mesh.Faded && !DrawFadedOverlays )
				continue;
			var cellKey = (0, 0);
			if ( WorldCellSize > 0 )
			{
				var bounds = BBox.FromPoints( mesh.Positions );
				cellKey = ((int)MathF.Floor( bounds.Center.x / WorldCellSize ), (int)MathF.Floor( bounds.Center.y / WorldCellSize ));
			}
			if ( !cells.TryGetValue( cellKey, out var cell ) )
				cells[cellKey] = cell = new Cell();
			cell.Meshes.Add( m );
		}

		// Vertex and collision data for every cell at once, off the loading thread (as the Quake and GoldSrc mounts build
		// their faces). Only the GPU buffers and models below are created on it.
		var cellList = cells.ToArray();
		using ( LoadStats.Measure( "world cells (wall)" ) )
			Sandbox.Utility.Parallel.For( 0, cellList.Length, i => BuildCell( meshes, batchKeys, cellList[i].Value ) );
		using var gpu = LoadStats.Measure( "world models" );

		var geometry = new GameObject( true, "world" ) { Parent = world, IsStatic = true };
		geometry.Tags.Add( "world" );
		foreach ( var ((x, y), cell) in cellList )
		{
			var name = WorldCellSize > 0 ? $"world_{x}_{y}" : "world";
			var builder = Model.Builder.WithName( $"apex/maps/{MapName}/{name}.vmdl" );
			var hasRender = false;
			foreach ( var (key, vertices, indices, bounds) in cell.Batches )
			{
				var mesh = new Mesh( materials[key] );
				mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
				mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
				mesh.Bounds = bounds;
				builder.AddMesh( mesh );
				hasRender = true;
			}
			var hasCollision = cell.CollisionIndices.Length >= 3;
			if ( hasCollision )
				builder.AddCollisionMesh( cell.CollisionPositions.AsSpan(), cell.CollisionIndices.AsSpan() );
			if ( !hasRender && !hasCollision )
				continue;
			// With the material each lightmapped copy was made from: a copy may share its original's textures.
			var model = ModelLoader.KeepMaterials( builder.Create(),
				cell.Batches.SelectMany( b => new[] { materials[b.Key], materials.GetValueOrDefault( b.Key.Split( '@' )[0] ) } ) );
			_models.Add( model );

			var go = new GameObject( true, name ) { Parent = geometry, IsStatic = true };
			go.Tags.Add( "world" );
			if ( hasRender )
				go.AddComponent<ModelRenderer>().Model = model;
			if ( hasCollision )
				go.AddComponent<ModelCollider>().Model = model;
		}
	}

	static string MaterialKey( MapWorldMesh mesh ) =>
		mesh.MaterialGuid != 0 ? mesh.MaterialGuid.ToString( "x16" ) : mesh.MaterialName?.ToLowerInvariant() ?? "";

	/// <summary>
	/// How far an overlay (map mesh flag 0x10: decals, glass, blend layers) is lifted off the surface it lies on, along its
	/// normals. Overlays share their surface's plane exactly; Respawn draws them after it with a depth bias, which their
	/// materials carry (the decal raster state, F_R2DECAL), so by default they aren't moved.
	/// </summary>
	internal static float OverlayLift { get; set; }

	/// <summary>
	/// Whether overlays that fade by vertex alpha are drawn (blend layers, drips, bolt decals). The vertices carry their
	/// colour and apex_model.shader fades blended materials by its alpha, so they fade into the surface beneath as in the
	/// game; off, they're left out and the surfaces beneath show as they are. Overlays with full vertex alpha (glass, signs,
	/// painted decals, stains) are drawn either way.
	/// </summary>
	internal static bool DrawFadedOverlays { get; set; } = true;

	/// <summary>
	/// A cell's meshes merged by batch key (<paramref name="batchKeys"/>, per mesh: its material, and its lightmap page
	/// where that has a material of its own) into vertex and index arrays, and its solid triangles. Each vertex carries its
	/// texture UV in TexCoord0, its lightmap UV in TexCoord1 (zero when it has none) and its vertex colour.
	/// </summary>
	static void BuildCell( IReadOnlyList<MapWorldMesh> meshes, string[] batchKeys, Cell cell )
	{
		// Count first so every array is allocated once.
		var batchSizes = new Dictionary<string, (int Vertices, int Indices)>();
		int collisionVertices = 0, collisionIndices = 0;
		foreach ( var m in cell.Meshes )
		{
			var mesh = meshes[m];
			var triangles = mesh.Indices.Length / 3 * 3;
			if ( mesh.Visible )
			{
				var key = batchKeys[m];
				var size = batchSizes.GetValueOrDefault( key );
				batchSizes[key] = (size.Vertices + mesh.Positions.Length, size.Indices + triangles);
			}
			if ( mesh.Solid )
			{
				collisionVertices += mesh.Positions.Length;
				collisionIndices += triangles;
			}
		}

		var batches = new Dictionary<string, (Vertex[] Vertices, int[] Indices, int VertexCount, int IndexCount, BBox Bounds)>();
		foreach ( var (key, size) in batchSizes )
			batches[key] = (new Vertex[size.Vertices], new int[size.Indices], 0, 0, default);
		var positions = new Vector3[collisionVertices];
		var collision = new int[collisionIndices];
		int collisionVertex = 0, collisionIndex = 0;

		foreach ( var m in cell.Meshes )
		{
			var mesh = meshes[m];
			var source = mesh.Positions;
			var triangles = mesh.Indices.Length / 3 * 3;
			if ( mesh.Visible )
			{
				var key = batchKeys[m];
				var batch = batches[key];
				var first = batch.VertexCount;
				var bounds = batch.VertexCount == 0 ? new BBox( source[0], source[0] ) : batch.Bounds;
				for ( var v = 0; v < source.Length; v++ )
				{
					var position = source[v];
					var normal = mesh.Normals is { } normals && v < normals.Length ? normals[v] : Vector3.Zero;
					var uv = mesh.Uv0 is { } uvs && v < uvs.Length ? uvs[v] : Vector2.Zero;
					var lightmapUv = mesh.LightmapUv is { } lightmapUvs && v < lightmapUvs.Length ? lightmapUvs[v] : Vector2.Zero;
					var color = mesh.Colors is { } colors && v < colors.Length ? colors[v] : 0xFFFFFFFFu;
					if ( mesh.Overlay && OverlayLift != 0 )
						position += normal * OverlayLift;
					batch.Vertices[first + v] = new Vertex( position, normal, Vector3.Zero, new Vector4( uv.x, uv.y, 0, 0 ) )
					{
						TexCoord1 = new Vector4( lightmapUv.x, lightmapUv.y, 0, 0 ),
						Color = new Color32( (byte)color, (byte)(color >> 8), (byte)(color >> 16), (byte)(color >> 24) ),
					};
					bounds = bounds.AddPoint( position );
				}
				CopyIndices( mesh.Indices, triangles, first, source.Length, batch.Indices.AsSpan( batch.IndexCount, triangles ) );
				if ( mesh.Normals is null )
					ComputeNormals( batch.Vertices.AsSpan( first, source.Length ), batch.Indices.AsSpan( batch.IndexCount, triangles ), first );
				batches[key] = (batch.Vertices, batch.Indices, first + source.Length, batch.IndexCount + triangles, bounds);
			}
			if ( mesh.Solid )
			{
				Array.Copy( source, 0, positions, collisionVertex, source.Length );
				CopyIndices( mesh.Indices, triangles, collisionVertex, source.Length, collision.AsSpan( collisionIndex, triangles ) );
				collisionVertex += source.Length;
				collisionIndex += triangles;
			}
		}

		cell.Batches = new (string, Vertex[], int[], BBox)[batches.Count];
		var b = 0;
		foreach ( var (key, batch) in batches )
		{
			ComputeTangents( batch.Vertices, batch.Indices );
			cell.Batches[b++] = (key, batch.Vertices, batch.Indices, batch.Bounds);
		}
		cell.CollisionPositions = positions;
		cell.CollisionIndices = collision;
	}

	/// <summary>
	/// A mesh's triangle list offset to where its vertices went, flipped to the engine's winding. An index out of range
	/// (a broken mesh) collapses its triangle onto the mesh's first vertex rather than reading another mesh's.
	/// </summary>
	static void CopyIndices( int[] indices, int count, int offset, int vertexCount, Span<int> target )
	{
		for ( var t = 0; t < count; t += 3 )
		{
			int a = indices[t], b = indices[t + 1], c = indices[t + 2];
			if ( (uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount )
				a = b = c = 0;
			target[t] = offset + a;
			target[t + 1] = offset + (FlipWinding ? c : b);
			target[t + 2] = offset + (FlipWinding ? b : c);
		}
	}

	/// <summary>Area-weighted vertex normals, for meshes the map gives none.</summary>
	static void ComputeNormals( Span<Vertex> vertices, Span<int> indices, int offset )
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
	static void ComputeTangents( Vertex[] vertices, int[] indices )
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

	// ------------------------------------------------------------------------------------------------------------
	// Props and entities
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// Each static prop as a static object with a renderer and collider. Every prop of one model shares the one
	/// <see cref="Model"/>, loaded once per map, so the renderer instances them. Returns how many were placed.
	/// </summary>
	int BuildStaticProps( IMapSource map, GameObject world, Dictionary<(ulong Guid, string Name), Model> models )
	{
		var props = map.StaticProps;
		if ( props is null || props.Count == 0 )
			return 0;

		// Built disabled and enabled once at the end, as the Source mount does its props, so thousands of renderers
		// and colliders aren't each brought up as they're added.
		var parent = new GameObject( false, "static_props" ) { Parent = world, IsStatic = true };
		var placed = 0;
		long tModel = 0, tObject = 0, tRenderer = 0, tCollider = 0;
		foreach ( var prop in props )
		{
			var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			var model = GetModel( models, prop.ModelName, prop.ModelGuid );
			var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
			tModel += t1 - t0;
			if ( model is null )
				continue;
			var go = new GameObject( true, PropName( prop.ModelName, prop.ModelGuid ) )
			{
				Parent = parent,
				IsStatic = true,
				WorldPosition = prop.Origin,
				WorldRotation = prop.Angles.ToRotation(),
				WorldScale = prop.Scale > 0 ? prop.Scale : 1,
			};
			go.Tags.Add( "world" );
			var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = model;
			// Material groups are named after the model's skin families ("default", "blue", ...).
			if ( prop.Skin > 0 && prop.Skin < model.MaterialGroupCount )
				renderer.MaterialGroup = model.GetMaterialGroupName( prop.Skin );
			var t3 = System.Diagnostics.Stopwatch.GetTimestamp();
			// Plants, cables and decals are placed as solid too, but their models have nothing to collide with.
			if ( prop.Solid && model.Physics is { Parts.Count: > 0 } )
				go.AddComponent<ModelCollider>().Model = model;
			var t4 = System.Diagnostics.Stopwatch.GetTimestamp();
			tObject += t2 - t1;
			tRenderer += t3 - t2;
			tCollider += t4 - t3;
			placed++;
		}
		var t5 = System.Diagnostics.Stopwatch.GetTimestamp();
		parent.Enabled = true;
		var tEnable = System.Diagnostics.Stopwatch.GetTimestamp() - t5;
		static double Sec( long ticks ) => ticks / (double)System.Diagnostics.Stopwatch.Frequency;
		PropTimes = $"prop models {Sec( tModel ):0.0}s, prop objects {Sec( tObject ):0.0}s, prop renderers {Sec( tRenderer ):0.0}s, prop colliders {Sec( tCollider ):0.0}s, prop enable {Sec( tEnable ):0.0}s";
		return placed;
	}

	/// <summary>The last build's static prop sub-stage times, for the build log.</summary>
	internal static string PropTimes { get; private set; } = "";

	Model GetModel( Dictionary<(ulong Guid, string Name), Model> models, string name, ulong guid )
	{
		var key = (guid, name?.ToLowerInvariant());
		if ( !models.TryGetValue( key, out var model ) )
		{
			model = ResolveModel( Host, name, guid );
			if ( model is not { IsValid: true, IsError: false } )
			{
				Log.Trace( $"{MapName}: prop model {name ?? guid.ToString( "X16" )} could not be loaded; its instances were left out." );
				model = null;
			}
			else
			{
				// The mount only caches models weakly; the scene's renderers find theirs by name when the scene is copied
				// (play mode) or reloaded, so keep them alive while the map is loaded, as the world cells are.
				_models.Add( model );
			}
			models[key] = model;
		}
		return model;
	}

	/// <summary>Whether a model is one of Respawn's editor-only helpers ("mdl/dev/mp_spawn.rmdl", "mdl/dev/editor_ref.rmdl").</summary>
	/// <summary>Classes of model-less entities left out of "point_entities": already lights, or editor/AI build data.</summary>
	static readonly string[] SkippedPointPrefixes =
	[
		"light", "info_lightprobe", "envmap_", "env_", "info_node", "info_hint", "color_correction", "fog_volume",
		"exposure_volume", "wind_volume", "sky_camera", "worldspawn", "trigger_", "func_",
	];

	/// <summary>A model-less point entity worth keeping as data (no model, no brush model, not lighting/editor data).</summary>
	static bool IsDataPointEntity( string classname, IReadOnlyDictionary<string, string> entity )
	{
		if ( classname.Length == 0 || entity.ContainsKey( "model" ) || !entity.ContainsKey( "origin" ) )
			return false;
		foreach ( var prefix in SkippedPointPrefixes )
			if ( classname.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
				return false;
		return true;
	}

	internal static bool IsEditorHelperModel( string modelName )
	{
		var name = modelName.Replace( '\\', '/' ).TrimStart( '/' );
		return name.StartsWith( "mdl/dev/", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "models/dev/", StringComparison.OrdinalIgnoreCase );
	}

	static string PropName( string name, ulong guid ) =>
		name is null ? guid.ToString( "x16" ) : System.IO.Path.GetFileNameWithoutExtension( name.Replace( '\\', '/' ) );

	/// <summary>The sun and sky, model entities and spawn points, as RespawnMapLoader builds them.</summary>
	void BuildEntities( IMapSource map, GameObject world, Dictionary<(ulong Guid, string Name), Model> models )
	{
		var entities = map.Entities ?? [];

		// Maps can carry a dim light_environment for the 3D skybox besides the real sun; the sun is the brightest.
		IReadOnlyDictionary<string, string> sunEntity = null;
		var sunBrightness = float.MinValue;
		foreach ( var e in entities )
		{
			if ( e.GetValueOrDefault( "classname" ) != "light_environment" )
				continue;
			var c = ParseColor( e.GetValueOrDefault( "_light" ), 1 );
			if ( c.r + c.g + c.b > sunBrightness )
				(sunEntity, sunBrightness) = (e, c.r + c.g + c.b);
		}
		var sun = new GameObject( true, "light_environment" ) { Parent = world };
		var angles = ParseVector( sunEntity?.GetValueOrDefault( "angles" ) );
		sun.WorldRotation = sunEntity is null ? Rotation.From( 50, 135, 0 ) : new Angles( angles.x, angles.y, 0 ).ToRotation();
		var light = sun.AddComponent<DirectionalLight>();
		light.LightColor = sunEntity is null ? Color.White * 3 : ParseColor( sunEntity.GetValueOrDefault( "_light" ), LightScale );
		var ambient = sun.AddComponent<AmbientLight>();
		var skyAmbient = sunEntity?.GetValueOrDefault( "_ambient" ) is { } ambientText ? ParseColor( ambientText, LightScale ) : Color.White * 0.2f;
		ambient.Color = FillLight( skyAmbient, light.LightColor );
		new GameObject( true, "sky" ) { Parent = world }.AddComponent<SkyBox2D>();

		var dynamic = new GameObject( false, "entities" ) { Parent = world };
		foreach ( var entity in entities )
		{
			var classname = entity.GetValueOrDefault( "classname" ) ?? "";
			var modelName = entity.GetValueOrDefault( "model" );
			if ( string.IsNullOrEmpty( modelName ) || modelName.StartsWith( '*' ) || classname.StartsWith( "trigger_" )
				|| entity.GetValueOrDefault( "spawner" ) == "1" )
				continue;
			if ( !modelName.EndsWith( ".rmdl", StringComparison.OrdinalIgnoreCase ) && !modelName.EndsWith( ".mdl", StringComparison.OrdinalIgnoreCase ) )
				continue;
			// Editor helpers (spawn markers, effect/sound nodes, AI cover nodes) carry mdl/dev/ models the game never draws.
			if ( IsEditorHelperModel( modelName ) )
				continue;
			var model = GetModel( models, modelName.Replace( '\\', '/' ), 0 );
			if ( model is null )
				continue;
			var a = ParseVector( entity.GetValueOrDefault( "angles" ) );
			var go = new GameObject( true, entity.GetValueOrDefault( "targetname" ) ?? entity.GetValueOrDefault( "script_name" ) ?? classname )
			{
				Parent = dynamic,
				WorldPosition = ParseVector( entity.GetValueOrDefault( "origin" ) ),
				WorldRotation = new Angles( a.x, a.y, a.z ).ToRotation(),
			};
			if ( float.TryParse( entity.GetValueOrDefault( "modelscale" ), NumberStyles.Float, CultureInfo.InvariantCulture, out var scale ) && scale > 0 )
				go.WorldScale = scale;
			AddEntityRenderer( go, model, entity );
			go.AddComponent<ModelCollider>().Model = model;
			// The entity's classname, links and keyvalues as data (no behaviour), and tags such as "door".
			MapEntity.Attach( go, entity );
		}

		// Point entities without a model (ziplines, targets, script references, sound emitters, ...) as data-only
		// objects, so a game can find them like the modelled ones. Lighting, probes and AI/editor nodes are left out:
		// the mount already turns lights into components, and the rest is build data the game never reads.
		var points = new GameObject( false, "point_entities" ) { Parent = world };
		foreach ( var entity in entities )
		{
			var classname = entity.GetValueOrDefault( "classname" ) ?? "";
			if ( !IsDataPointEntity( classname, entity ) )
				continue;
			var a = ParseVector( entity.GetValueOrDefault( "angles" ) );
			var go = new GameObject( true, entity.GetValueOrDefault( "targetname" ) ?? entity.GetValueOrDefault( "script_name" ) ?? classname )
			{
				Parent = points,
				WorldPosition = ParseVector( entity.GetValueOrDefault( "origin" ) ),
				WorldRotation = new Angles( a.x, a.y, a.z ).ToRotation(),
			};
			MapEntity.Attach( go, entity );
		}
		points.Enabled = true;
		dynamic.Enabled = true;

		// Spawn points: those of the most preferred class present.
		foreach ( var spawnClass in SpawnClasses )
		{
			var spawns = entities.Where( e => e.GetValueOrDefault( "classname" ) == spawnClass ).Take( 64 ).ToList();
			if ( spawns.Count == 0 )
				continue;
			foreach ( var spawn in spawns )
			{
				var a = ParseVector( spawn.GetValueOrDefault( "angles" ) );
				new GameObject( true, "spawn" )
				{
					Parent = world,
					WorldPosition = ParseVector( spawn.GetValueOrDefault( "origin" ) ),
					WorldRotation = new Angles( 0, a.y, 0 ).ToRotation()
				}.AddComponent<SpawnPoint>();
			}
			break;
		}
	}

	/// <summary>
	/// Draws an entity's model. One with animations stands in the first frame of the animation the map gives it, or else of
	/// its first one, which is what an entity shows before the game's scripts touch it. Its bind pose is only how it was
	/// modelled: a sliding door's lies flat on the floor. It's held there; a game plays the model's animations on it itself.
	/// </summary>
	static void AddEntityRenderer( GameObject go, Model model, IReadOnlyDictionary<string, string> entity )
	{
		if ( model.AnimationCount == 0 )
		{
			go.AddComponent<ModelRenderer>().Model = model;
			return;
		}
		var wanted = entity.GetValueOrDefault( "DefaultAnim" );
		var names = Enumerable.Range( 0, model.AnimationCount ).Select( model.GetAnimationName ).ToArray();
		var renderer = go.AddComponent<SkinnedModelRenderer>();
		renderer.Model = model;
		renderer.UseAnimGraph = false;
		renderer.PlaybackRate = 0;
		renderer.Sequence.Name = names.FirstOrDefault( n => n.Equals( wanted, StringComparison.OrdinalIgnoreCase ) ) ?? names[0];
	}

	static Vector3 ParseVector( string text )
	{
		var parts = (text ?? "").Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		float Part( int i ) => i < parts.Length && float.TryParse( parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v ) ? v : 0;
		return new Vector3( Part( 0 ), Part( 1 ), Part( 2 ) );
	}

	/// <summary>A light entity's "r g b brightness" made linear as Source does (as RespawnMapLoader.ParseColor).</summary>
	static Color ParseColor( string text, float scale )
	{
		var c = ParseVector( text );
		var parts = (text ?? "").Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		var brightness = parts.Length > 3 && float.TryParse( parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var b ) ? b / 255f : 1f;
		static float Linear( float v ) => MathF.Pow( Math.Clamp( v, 0, 255 ) / 255f, 2.2f );
		var k = brightness * scale;
		return new Color( Linear( c.x ) * k, Linear( c.y ) * k, Linear( c.z ) * k, 1 );
	}

	/// <summary>
	/// The ambient fill. Respawn's _ambient is only the sky's colour: in game most of the fill on faces turned from the sun
	/// is baked bounce light (lightmaps and light probes), which isn't imported. Used as is, those faces go near black and
	/// deep blue. So the sky colour is mostly desaturated and the fill kept to at least a quarter of the sun's brightness.
	/// </summary>
	static Color FillLight( Color sky, Color sun )
	{
		static float Luma( Color c ) => c.r * 0.2126f + c.g * 0.7152f + c.b * 0.0722f;
		var skyLuma = Luma( sky );
		var fill = new Color( skyLuma + (sky.r - skyLuma) * 0.35f, skyLuma + (sky.g - skyLuma) * 0.35f, skyLuma + (sky.b - skyLuma) * 0.35f, 1 );
		var target = MathF.Max( Luma( fill ), Luma( sun ) * 0.25f );
		var luma = Luma( fill );
		var k = luma > 1e-4f ? target / luma : 0;
		return luma > 1e-4f ? new Color( fill.r * k, fill.g * k, fill.b * k, 1 ) : new Color( target, target, target, 1 );
	}

	// ============================================================================================================
	// Model and material resolution: built by GUID through the mount, else found among the registered resources by
	// path (the asset's name) or by a file name that is its GUID as 16 hex digits.
	// ============================================================================================================

	/// <summary>
	/// A prop model ("mdl_" asset) by its name (e.g. "mdl/foliage/tree_01.rmdl") or GUID, loaded through the mount
	/// so the scene references it by its mount:// path. Null when the mount has no such model.
	/// </summary>
	internal static Model ResolveModel( GameMount mount, string nameOrNull, ulong guid )
	{
		// Built directly from whichever indexed pak has it (map paks are indexed once the map has opened them).
		var model = (guid != 0 ? mount.GetModel( guid ) : null) ?? (nameOrNull is not null ? mount.GetModel( nameOrNull ) : null);
		if ( model is not null )
			return model;
		var path = ResourceIndex.Find( mount, ResourceType.Model, nameOrNull, guid );
		return path is null ? null : Model.Load( path );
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

	/// <summary>
	/// The mount's registered models and materials by GUID and by name, rebuilt when the mount's resource
	/// count changes. Names are matched without extension and case, with and without their top folder (so
	/// "mdl/x/y.rmdl" finds "models/mdl/x/y.vmdl" and "mdl/x/y.vmdl").
	/// </summary>
	static class ResourceIndex
	{
		static readonly object Gate = new();
		static readonly Dictionary<ResourceType, (GameMount Mount, int Count, Dictionary<ulong, string> ByGuid, Dictionary<string, string> ByName)> Indexes = [];

		public static void Clear()
		{
			lock ( Gate )
				Indexes.Clear();
		}

		public static string Find( GameMount mount, ResourceType type, string name, ulong guid )
		{
			var index = Get( mount, type );
			if ( guid != 0 && index.ByGuid.TryGetValue( guid, out var byGuid ) )
				return byGuid;
			if ( name is null )
				return null;
			var key = Normalize( name );
			if ( index.ByName.TryGetValue( key, out var byName ) )
				return byName;
			var slash = key.IndexOf( '/' );
			return slash > 0 && index.ByName.TryGetValue( key[(slash + 1)..], out byName ) ? byName : null;
		}

		static (GameMount Mount, int Count, Dictionary<ulong, string> ByGuid, Dictionary<string, string> ByName) Get( GameMount mount, ResourceType type )
		{
			var resources = mount.GetAll( type );
			lock ( Gate )
			{
				if ( Indexes.TryGetValue( type, out var index ) && ReferenceEquals( index.Mount, mount ) && index.Count == resources.Count )
					return index;
				var byGuid = new Dictionary<ulong, string>();
				var byName = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
				foreach ( var resource in resources )
				{
					var relative = Normalize( resource.RelativePath );
					byName.TryAdd( relative, resource.Path );
					var slash = relative.IndexOf( '/' );
					if ( slash > 0 )
						byName.TryAdd( relative[(slash + 1)..], resource.Path );
					var file = System.IO.Path.GetFileNameWithoutExtension( resource.RelativePath );
					if ( file.Length == 16 && ulong.TryParse( file, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g ) )
						byGuid.TryAdd( g, resource.Path );
				}
				index = (mount, resources.Count, byGuid, byName);
				Indexes[type] = index;
				return index;
			}
		}

		static string Normalize( string name )
		{
			name = name.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
			var dot = name.LastIndexOf( '.' );
			return dot > name.LastIndexOf( '/' ) ? name[..dot] : name;
		}
	}
}
