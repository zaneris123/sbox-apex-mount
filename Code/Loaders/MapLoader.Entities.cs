using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// What a map places in its world: static props, the sun and sky, entities with and without a model, and spawn points.
/// </summary>
partial class MapLoader
{
	/// <summary>Spawn point classnames, the first being preferred.</summary>
	static readonly string[] SpawnClasses = ["info_spawnpoint_human_start", "info_spawnpoint_human", "info_player_start"];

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
		foreach ( var prop in props )
		{
			var model = GetModel( models, prop.ModelName, prop.ModelGuid );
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
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = model;
			// Material groups are named after the model's skin families ("default", "blue", ...).
			if ( prop.Skin > 0 && prop.Skin < model.MaterialGroupCount )
				renderer.MaterialGroup = model.GetMaterialGroupName( prop.Skin );
			// Plants, cables and decals are placed as solid too, but their models have nothing to collide with.
			if ( prop.Solid && model.Physics is { Parts.Count: > 0 } )
				go.AddComponent<ModelCollider>().Model = model;
			placed++;
		}
		parent.Enabled = true;
		return placed;
	}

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

	/// <summary>
	/// An entity the game draws with a model from a file: not a brush ("*12") or trigger, nor a template a spawner copies, nor
	/// an editor helper (spawn markers, effect, sound and AI cover nodes carry mdl/dev/ models the game never draws).
	/// </summary>
	static bool IsModelEntity( IReadOnlyDictionary<string, string> entity )
	{
		var model = entity.GetValueOrDefault( "model" );
		return !string.IsNullOrEmpty( model ) && !entity.GetClass().StartsWith( "trigger_" ) && entity.GetValueOrDefault( "spawner" ) != "1"
			&& (model.EndsWith( ".rmdl", StringComparison.OrdinalIgnoreCase ) || model.EndsWith( ".mdl", StringComparison.OrdinalIgnoreCase ))
			&& !model.StartsWith( '*' ) && !IsEditorHelperModel( model );
	}

	/// <summary>Whether a model is one of Respawn's editor-only helpers ("mdl/dev/mp_spawn.rmdl", "mdl/dev/editor_ref.rmdl").</summary>
	static bool IsEditorHelperModel( string modelName )
	{
		var name = modelName.Replace( '\\', '/' ).TrimStart( '/' );
		return name.StartsWith( "mdl/dev/", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "models/dev/", StringComparison.OrdinalIgnoreCase );
	}

	static string PropName( string name, ulong guid ) =>
		name is null ? guid.ToString( "x16" ) : System.IO.Path.GetFileNameWithoutExtension( name.Replace( '\\', '/' ) );

	/// <summary>The sun and sky, entities and spawn points, as RespawnMapLoader builds them.</summary>
	void BuildEntities( IMapSource map, GameObject world, Dictionary<(ulong Guid, string Name), Model> models )
	{
		var entities = map.Entities ?? [];
		BuildSun( entities, world );
		var modelled = BuildModelEntities( entities, world, models );
		var points = BuildPointEntities( entities, world );
		BuildTriggers( entities, world );
		BuildWind( entities, world );
		BuildSounds( entities, world );
		BuildEffects( entities, world );
		points.Enabled = true;
		modelled.Enabled = true;
		BuildSpawnPoints( entities, world );
	}

	static void BuildSun( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		// Maps can carry a dim light_environment for the 3D skybox besides the real sun; the sun is the brightest.
		IReadOnlyDictionary<string, string> entity = null;
		var brightest = float.MinValue;
		foreach ( var e in entities )
		{
			if ( e.GetClass() != "light_environment" )
				continue;
			var c = e.GetColor( "_light", 1 );
			if ( c.r + c.g + c.b > brightest )
				(entity, brightest) = (e, c.r + c.g + c.b);
		}
		var sun = new GameObject( true, "light_environment" ) { Parent = world };
		sun.WorldRotation = entity is null ? Rotation.From( 50, 135, 0 ) : (entity.GetAngles() with { roll = 0 }).ToRotation();
		var light = sun.AddComponent<DirectionalLight>();
		light.LightColor = entity is null ? Color.White * 3 : entity.GetColor( "_light", LightScale );
		var ambient = sun.AddComponent<AmbientLight>();
		var skyAmbient = entity is not null && entity.ContainsKey( "_ambient" ) ? entity.GetColor( "_ambient", LightScale ) : Color.White * 0.2f;
		ambient.Color = FillLight( skyAmbient, light.LightColor );
		new GameObject( true, "sky" ) { Parent = world }.AddComponent<SkyBox2D>();
	}

	/// <summary>The entities drawn with a model of their own, under a disabled "entities" object.</summary>
	GameObject BuildModelEntities( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world, Dictionary<(ulong Guid, string Name), Model> models )
	{
		var parent = new GameObject( false, "entities" ) { Parent = world };
		foreach ( var entity in entities )
		{
			if ( !IsModelEntity( entity ) || GetModel( models, entity["model"].Replace( '\\', '/' ), 0 ) is not { } model )
				continue;
			var go = PlaceEntity( entity, parent );
			if ( entity.GetNumber( "modelscale" ) is var scale and > 0 )
				go.WorldScale = scale;
			AddEntityRenderer( go, model, entity );
			go.AddComponent<ModelCollider>().Model = model;
			MapEntity.Attach( go, entity );
		}
		return parent;
	}

	/// <summary>
	/// Point entities without a model (ziplines, targets, script references, sound emitters, ...) as data-only objects under
	/// a disabled "point_entities" object, so a game can find them like the modelled ones. Lighting, probes and AI/editor
	/// nodes are left out: the mount already turns lights into components, and the rest is build data the game never reads.
	/// </summary>
	static GameObject BuildPointEntities( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var parent = new GameObject( false, "point_entities" ) { Parent = world };
		foreach ( var entity in entities )
		{
			if ( IsDataPointEntity( entity.GetClass(), entity ) )
				MapEntity.Attach( PlaceEntity( entity, parent ), entity );
		}
		return parent;
	}

	/// <summary>An empty object where an entity is.</summary>
	static GameObject PlaceEntity( IReadOnlyDictionary<string, string> entity, GameObject parent ) => new( true, entity.GetDisplayName() )
	{
		Parent = parent,
		WorldPosition = entity.GetVector( "origin" ),
		WorldRotation = entity.GetAngles().ToRotation(),
	};

	/// <summary>Spawn points: those of the most preferred class present.</summary>
	static void BuildSpawnPoints( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		foreach ( var spawnClass in SpawnClasses )
		{
			var spawns = entities.Where( e => e.GetClass() == spawnClass ).Take( 64 ).ToList();
			if ( spawns.Count == 0 )
				continue;
			foreach ( var spawn in spawns )
			{
				new GameObject( true, "spawn" )
				{
					Parent = world,
					WorldPosition = spawn.GetVector( "origin" ),
					WorldRotation = new Angles( 0, spawn.GetAngles().yaw, 0 ).ToRotation()
				}.AddComponent<SpawnPoint>();
			}
			return;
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
}
