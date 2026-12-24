using System;
using System.Runtime.InteropServices;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The open water of the maps that have any (<see cref="MapAsset.ReadWater"/>), such as the sea around an island: a surface for
/// each water_body entity, drawn with the material it names, and the data of the map's water entities. What being in the water
/// does is up to the game.
/// </summary>
partial class MapLoader
{
	/// <summary>Water is split into square cells this many units across, one model per cell, so what's out of view isn't drawn.</summary>
	const float WaterCellSize = 16384;

	/// <summary>Cells along a side of a piece of water that has waves; one without is a single quad.</summary>
	const int WaveSteps = 16;

	/// <summary>Brushes around where there are waves. The map's wave texture has them already, so these are only data.</summary>
	const string WaveVolumeClass = "water_wave_volume";

	void BuildWater( MapAsset bsp, IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		if ( bsp is null )
			return;
		using var measure = LoadStats.Measure( "water" );
		MapAsset.Water water;
		try
		{
			water = bsp.ReadWater();
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{MapName}: its water was left out: {e.Message}" );
			return;
		}
		if ( water is null )
			return;

		var parent = new GameObject( false, "water" ) { Parent = world };
		var settings = entities.FirstOrDefault( e => e.GetClass() == "water_global_settings" );
		if ( settings is not null )
			MapEntity.Attach( parent, settings );
		var materials = new WaterMaterials( Host, Host.GetPak( PakName ), $"apex/maps/{MapName}/water", water, settings );
		var bodies = entities.Where( e => e.GetClass() == "water_body" ).ToList();
		for ( var b = 0; b < water.Bodies.Length; b++ )
		{
			var body = water.Bodies[b];
			// The surfaces are in the order of their entities, whose places they repeat
			Vector3 origin = body.Origin;
			var entity = bodies.Count == 0 ? null : bodies.MinBy( e => e.GetVector( "origin" ).DistanceSquared( origin ) );
			var name = entity?.GetValueOrDefault( "material" );
			if ( name is null || body.Corners.Length == 0 )
				continue;
			// The surface's own height is in the vertices; the object is at the entity's place, at that height
			var go = new GameObject( true, entity.GetDisplayName() ) { Parent = parent, IsStatic = true, WorldPosition = origin.WithZ( body.Height ) };
			MapEntity.Attach( go, entity );
			go.Tags.Add( "water" );
			PlaceWater( b, body, materials.Get( name ), go );
		}
		foreach ( var entity in entities )
			if ( entity.GetClass() == WaveVolumeClass )
				PlaceVolume( entity, parent );
		parent.Enabled = true;
	}

	void PlaceWater( int index, MapAsset.WaterBody body, WaterMaterials.Result material, GameObject parent )
	{
		var cells = new Dictionary<(int X, int Y), (List<TerrainVertex> Vertices, List<int> Indices)>();
		for ( var i = 0; i + 4 <= body.Corners.Length; i += 4 )
		{
			var corners = body.Corners.AsSpan( i, 4 );
			var center = (corners[0].Position + corners[1].Position + corners[2].Position + corners[3].Position) / 4;
			var key = ((int)MathF.Floor( center.X / WaterCellSize ), (int)MathF.Floor( center.Y / WaterCellSize ));
			if ( !cells.TryGetValue( key, out var cell ) )
				cells[key] = cell = ([], []);
			AddWater( corners, cell.Vertices, cell.Indices );
		}
		foreach ( var ((x, y), (vertices, indices)) in cells )
		{
			var name = $"water_{index}_{x}_{y}";
			var mesh = new Mesh( material.Material );
			mesh.CreateVertexBuffer( vertices.Count, CollectionsMarshal.AsSpan( vertices ) );
			mesh.CreateIndexBuffer( indices.Count, CollectionsMarshal.AsSpan( indices ) );
			var bounds = BBox.FromPoints( vertices.Select( v => v.Position ) );
			mesh.Bounds = new BBox( bounds.Mins - Vector3.Up * material.WaveHeight, bounds.Maxs + Vector3.Up * material.WaveHeight );
			mesh.UvDensity = material.TileUnits;
			var model = ModelLoader.KeepMaterials( Model.Builder.WithName( $"apex/maps/{MapName}/{name}.vmdl" ).AddMesh( mesh ).Create(), [material.Material] );
			_models.Add( model );
			var go = new GameObject( true, name ) { Parent = parent, IsStatic = true, WorldPosition = Vector3.Zero };
			go.Tags.Add( "world" );
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = model;
			renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
		}
	}

	/// <summary>A piece of water facing up, from its corners in whichever order they are.</summary>
	static void AddWater( ReadOnlySpan<MapAsset.WaterVertex> corners, List<TerrainVertex> vertices, List<int> indices )
	{
		// The corner with the least x and y, and the corners along x and y from it
		System.Numerics.Vector3 low = corners[0].Position, high = low;
		foreach ( var corner in corners )
			(low, high) = (System.Numerics.Vector3.Min( low, corner.Position ), System.Numerics.Vector3.Max( high, corner.Position ));
		System.Numerics.Vector2 at = default, alongX = default, alongY = default;
		var waves = false;
		foreach ( var corner in corners )
		{
			var (right, up) = (corner.Position.X * 2 > low.X + high.X, corner.Position.Y * 2 > low.Y + high.Y);
			if ( !right && !up )
				at = corner.WaveUv;
			else if ( right && !up )
				alongX = corner.WaveUv;
			else if ( !right )
				alongY = corner.WaveUv;
			waves |= corner.WaveUv != default;
		}
		var steps = waves ? WaveSteps : 1;
		var first = vertices.Count;
		for ( var y = 0; y <= steps; y++ )
		{
			for ( var x = 0; x <= steps; x++ )
			{
				float u = (float)x / steps, v = (float)y / steps;
				var uv = at + (alongX - at) * u + (alongY - at) * v;
				vertices.Add( new TerrainVertex
				{
					Position = new Vector3( low.X + (high.X - low.X) * u, low.Y + (high.Y - low.Y) * v, high.Z ),
					Normal = Vector3.Up,
					Tangent = new Vector4( 1, 0, 0, 1 ),
					TexCoord0 = new Vector2( uv.X, uv.Y ),
				} );
				if ( x == steps || y == steps )
					continue;
				var i = first + y * (steps + 1) + x;
				indices.AddRange( [i, i + 1, i + steps + 2, i, i + steps + 2, i + steps + 1] );
			}
		}
	}
}
