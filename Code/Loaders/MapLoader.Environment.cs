using System;
using ApexMount.Formats;
using Sandbox.Volumes;

namespace ApexMount;

/// <summary>
/// A map's environment, as Facepunch's RespawnMapLoader builds Titanfall 2's: its light probes, realtime environment maps
/// over its envmap_volume brushes, its exposure and its fog.
/// </summary>
partial class MapLoader
{

	/// <summary>
	/// The map's light probe volumes, environment maps and fog, under <paramref name="world"/>; called once the entities
	/// (the sun) are built. Drops the lightmap state afterwards, so the map's lumps aren't kept with the loader.
	/// </summary>
	void BuildEnvironment( IMapSource map, MapAsset bsp, GameObject world )
	{
		var entities = map?.Entities ?? [];
		try
		{
			if ( bsp is not null )
			{
				using ( LoadStats.Measure( "light probes" ) )
				{
					if ( BuildLightProbeVolumes( bsp, world ) )
						ConfigureSunForProbes( world );
				}
			}
			BuildEnvironmentMaps( entities, world );
			BuildExposure( bsp, entities, world );
			BuildFog( entities, world );
		}
		finally
		{
			ReleaseLightmapState();
		}
	}

	/// <summary>
	/// Realtime environment maps over the map's envmap_volume brushes, which say where they reach and which wins (as
	/// RespawnMapLoader, whose baked cubemaps came back black once the built scene was serialized and reloaded). Apex's
	/// volumes give their box as mins/maxs about their origin; Titanfall 2's *trigger_bounds_mins/maxs are in world space.
	/// </summary>
	static void BuildEnvironmentMaps( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		GameObject root = null;
		foreach ( var volume in entities )
		{
			if ( volume.GetClass() != "envmap_volume" )
				continue;
			var origin = volume.GetVector( "origin" );
			BBox bounds;
			if ( volume.ContainsKey( "mins" ) && volume.ContainsKey( "maxs" ) )
				bounds = new BBox( volume.GetVector( "mins" ), volume.GetVector( "maxs" ) );
			else if ( volume.ContainsKey( "*trigger_bounds_mins" ) && volume.ContainsKey( "*trigger_bounds_maxs" ) )
				bounds = new BBox( volume.GetVector( "*trigger_bounds_mins" ) - origin, volume.GetVector( "*trigger_bounds_maxs" ) - origin );
			else
				continue;
			root ??= new GameObject( false, "envmap volumes" ) { Parent = world };
			var go = new GameObject( false, volume.GetValueOrDefault( "target" ) is { Length: > 0 } target ? $"envmap {target}" : "envmap" )
			{
				Parent = root,
				WorldPosition = origin,
			};
			var probe = go.AddComponent<EnvmapProbe>();
			probe.Mode = EnvmapProbe.EnvmapProbeMode.Realtime;
			probe.UpdateStrategy = EnvmapProbe.CubemapDynamicUpdate.OnEnabled;
			probe.Bounds = bounds;
			probe.Priority = int.TryParse( volume.GetValueOrDefault( "priority" ), out var priority ) ? Math.Clamp( priority, 0, 100 ) : 0;
			go.Enabled = true;
		}
		if ( root is not null )
			root.Enabled = true;
	}

	/// <summary>
	/// The map's auto exposure and color grading as post process volumes (as the Source mounts build theirs): a scene-wide
	/// one, and one over each exposure_volume brush with the env_exposure it targets. Apex's interiors are lit dimly and
	/// brightened by the exposure, by up to auto_max. The scene-wide one is the last env_exposure no brush targets, master
	/// ones (spawnflag 1) first: Skull Town has two, both master; Thunderdome's isn't marked master.
	/// </summary>
	void BuildExposure( MapAsset bsp, IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var named = new Dictionary<string, IReadOnlyDictionary<string, string>>( StringComparer.OrdinalIgnoreCase );
		var brushes = new List<IReadOnlyDictionary<string, string>>();
		foreach ( var e in entities )
		{
			var classname = e.GetClass();
			if ( classname == "exposure_volume" )
				brushes.Add( e );
			else if ( classname == "env_exposure" && e.GetValueOrDefault( "targetname" ) is { Length: > 0 } name )
				named[name] = e;
		}
		var targeted = brushes.Select( b => b.GetValueOrDefault( "target" ) ?? "" ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var exposure = entities.Where( e => e.GetClass() == "env_exposure" && !targeted.Contains( e.GetValueOrDefault( "targetname" ) ?? "" )
				&& (e.IsMaster() || string.IsNullOrEmpty( e.GetValueOrDefault( "targetname" ) )) )
			.OrderBy( e => e.IsMaster() ).LastOrDefault();

		var grading = FindGrading( entities );
		if ( exposure is not null || grading is not null )
			CreateExposure( world, "exposure", exposure, grading, default, new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite }, 0 );

		var models = brushes.Count > 0 ? bsp?.Models ?? [] : [];
		foreach ( var brush in brushes )
		{
			if ( !named.TryGetValue( brush.GetValueOrDefault( "target" ) ?? "", out var local )
				|| brush.GetValueOrDefault( "model" ) is not { Length: > 1 } model || model[0] != '*'
				|| !int.TryParse( model.AsSpan( 1 ), out var index ) || (uint)index >= (uint)models.Length )
				continue;
			// The brush model's bounds are about the entity's origin. Its shape can be several brushes; this is their box.
			var bounds = new BBox( ToVector( models[index].Mins ), ToVector( models[index].Maxs ) );
			CreateExposure( world, $"exposure {brush["target"]}", local, grading, brush.GetVector( "origin" ),
				new SceneVolume { Type = SceneVolume.VolumeTypes.Box, Box = bounds }, 1 + (int)brush.GetNumber( "priority" ) );
		}
	}

	/// <summary>A post process volume with an env_exposure's auto exposure (none when null) and the map's color grading.</summary>
	static void CreateExposure( GameObject world, string name, IReadOnlyDictionary<string, string> exposure, Material grading, Vector3 position, SceneVolume shape, int priority )
	{
		var go = new GameObject( false, name ) { Parent = world, WorldPosition = position, IsStatic = true };
		var volume = go.AddComponent<PostProcessVolume>();
		volume.SceneVolume = shape;
		volume.Priority = priority;
		volume.BlendDistance = 0;
		var tonemapping = go.AddComponent<Tonemapping>();
		tonemapping.Mode = Tonemapping.TonemappingMode.Linear;
		tonemapping.CurveMaterial = grading;
		// The limits are for the game's light, which LightScale scales down: with it divided out, exposed colors are the game's.
		tonemapping.AutoExposureEnabled = true;
		// The game compensates, then limits; the engine limits, then compensates. So its limits have the compensation taken out.
		var compensation = exposure is null ? 0 : exposure.GetStops( "auto_compensation" );
		var limitScale = MathF.Pow( 2, -compensation ) / LightScale;
		tonemapping.MinimumExposure = (exposure is null ? 1 : exposure.GetNumber( "auto_min", 1 )) * limitScale;
		tonemapping.MaximumExposure = MathF.Max( tonemapping.MinimumExposure, (exposure is null ? 1 : exposure.GetNumber( "auto_max", 1 )) * limitScale );
		if ( exposure is not null )
		{
			tonemapping.ExposureCompensation = compensation;
			tonemapping.Rate = exposure.GetNumber( "auto_speed", 1 );
		}
		go.Enabled = true;
	}

	/// <summary>
	/// The map's color grading, from its map-wide color_correction entity (no falloff distances; the others
	/// are for spots like the victory podium). Null, for the engine's own curve, when it has none.
	/// </summary>
	Material FindGrading( IReadOnlyList<IReadOnlyDictionary<string, string>> entities )
	{
		foreach ( var e in entities )
		{
			if ( e.GetClass() == "color_correction" && e.GetNumber( "minfalloff" ) < 0
				&& e.GetNumber( "maxfalloff" ) < 0 && e.GetValueOrDefault( "filename" ) is { } file )
				return GradingLoader.Find( Host, file );
		}
		return null;
	}

	/// <summary>
	/// The map's fog from its env_fog_controller. Apex maps carry several (Skull Town: the map's, and one for the victory
	/// podium); the master (spawnflags 1) is the map's, else the one reaching furthest, as RespawnMapLoader picks.
	/// </summary>
	static void BuildFog( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		IReadOnlyDictionary<string, string> controller = null;
		foreach ( var e in entities )
		{
			if ( e.GetClass() != "env_fog_controller" || e.GetNumber( "fogenable", 1 ) == 0 )
				continue;
			if ( controller is null || e.IsMaster() && !controller.IsMaster()
				|| e.IsMaster() == controller.IsMaster() && e.GetNumber( "foghalfdisttop" ) > controller.GetNumber( "foghalfdisttop" ) )
				controller = e;
		}
		if ( controller is not null )
			CreateFog( controller, world );
	}

	/// <summary>
	/// Approximates Respawn's fog with s&amp;box's gradient fog, as RespawnMapLoader.CreateFog. Respawn's, as its uber
	/// shaders compute it, is exponential (from half distances, denser below fogzbottom than above fogztop), its opacity
	/// multiplied by fogdensity, coloured fogcolor and warming towards fogdircolor in a cone. Here: the density above
	/// fogztop as 1 - 2^(-d / half) approximated by sqrt over three e-folding lengths past fogdistoffset, capped at
	/// fogdensity; the gradient's height term held at full everywhere; and a quarter of the directional colour mixed in, as
	/// the cone covers part of the view. Colours are made linear and scaled like the map's lighting.
	/// </summary>
	static void CreateFog( IReadOnlyDictionary<string, string> entity, GameObject world )
	{
		var go = new GameObject( false, entity.GetValueOrDefault( "targetname" ) ?? "fog" ) { Parent = world, WorldPosition = new Vector3( 0, 0, 1e6f ) };
		var halfTop = entity.GetNumber( "foghalfdisttop" );
		var color = entity.GetColor( "fogcolor", entity.GetNumber( "fogcolorstrength", 1 ) * LightScale );
		var directional = entity.GetColor( "fogdircolor", entity.GetNumber( "fogdircolorstrength" ) * LightScale * 0.25f );
#pragma warning disable CS0618 // The gradient fog is legacy, but caps opacity like Respawn's fogdensity.
		var fog = go.AddComponent<GradientFog>();
#pragma warning restore CS0618
		fog.Color = new Color( color.r + directional.r, color.g + directional.g, color.b + directional.b, Math.Clamp( entity.GetNumber( "fogdensity", 1 ), 0, 1 ) );
		fog.StartDistance = MathF.Max( 0, entity.GetNumber( "fogdistoffset" ) );
		fog.EndDistance = fog.StartDistance + (halfTop > 0 ? 3 * halfTop / MathF.Log( 2 ) : 1e7f);
		fog.FalloffExponent = 0.5f;
		fog.Height = 1;
		go.Enabled = true;
	}
}
