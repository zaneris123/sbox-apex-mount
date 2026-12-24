using System;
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
		// Loads for projects that use it, but isn't listed: it's no map of its own.
		Flags = Flags.WithFlag( ResourceFlags.DeveloperOnly, redirect );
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
	/// Light colours carry a 0-255 brightness; this maps them onto s&amp;box intensities (as RespawnMapLoader). What glows is
	/// scaled by it too (<see cref="MaterialLoader"/>), or it would outshine the light around it.
	/// </summary>
	internal const float LightScale = 0.5f;

	/// <summary>How many models or materials are read at a time: enough to keep every core busy.</summary>
	const int PrefetchBatch = 64;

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
				catch ( Exception e ) when ( e.IsUnreadable() )
				{
				}
			}
			return best is null ? null : TextureLoader.Create( best, $"{MapName} thumbnail" );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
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
			scene.NavMesh.GenerateLinks = false;

		var timer = System.Diagnostics.Stopwatch.StartNew();
		Host.LoadSurfaces();
		var pak = Host.GetPak( PakName );
		var asset = MapSource.FindMapAsset( pak ) ?? throw new InvalidDataException( $"{PakName} has no rmap asset." );
		var map = MapSource.Open( Host, pak, asset );
		var readSeconds = timer.Elapsed.TotalSeconds;
		try
		{
			Prefetch( map );
			var prefetched = timer.Elapsed.TotalSeconds;

			var world = new GameObject( true, "worldspawn" );
			BuildWorld( map, world );
			BuildTerrain( map.Bsp, world );
			BuildWater( map.Bsp, map.Entities ?? [], world );
			var worldBuilt = timer.Elapsed.TotalSeconds;

			var models = new Dictionary<(ulong Guid, string Name), Model>();
			var propCount = BuildStaticProps( map, world, models );
			var propsBuilt = timer.Elapsed.TotalSeconds;
			var propModels = models.Count( m => m.Value is not null );

			BuildEntities( map, world, models );
			BuildEnvironment( map, map.Bsp, world );
			var done = timer.Elapsed.TotalSeconds;
			Log.Info( $"{MapName}: built in {done:0.0}s (read {readSeconds:0.0}s, prefetch {prefetched - readSeconds:0.0}s, world {worldBuilt - prefetched:0.0}s, "
				+ $"{propCount} static props of {propModels} models {propsBuilt - worldBuilt:0.0}s, entities and lighting {done - propsBuilt:0.0}s). "
				+ $"Stages: {LoadStats.Report()}. Cache: {Host.CacheReport()}" );
		}
		finally
		{
			// Whatever the prefetch read but the build didn't place is only CPU data now: let it go.
			Host.DropPrepared();
			_prefetched.Clear();
		}
	}

	/// <summary>
	/// Decodes the models and reads the materials this map uses in parallel, so the build only creates GPU resources (one at
	/// a time on this thread). A batch at a time, each built before the next is read, so the CPU never holds the whole map's
	/// textures.
	/// </summary>
	void Prefetch( IMapSource map )
	{
		// Prop models are by GUID or name; entity models by name.
		var models = new HashSet<ulong>();
		foreach ( var prop in map.StaticProps ?? [] )
			models.Add( prop.ModelGuid != 0 ? prop.ModelGuid : prop.ModelName is { } name ? Host.FindModelGuid( name ) : 0 );
		foreach ( var entity in map.Entities ?? [] )
			if ( entity.GetValueOrDefault( "model" ) is { } name && name.EndsWith( ".rmdl", StringComparison.OrdinalIgnoreCase ) )
				models.Add( Host.FindModelGuid( name.Replace( '\\', '/' ) ) );
		var materials = (map.WorldMeshes ?? []).Select( w => w.MaterialGuid ).Where( g => g != 0 ).ToHashSet();

		models.Remove( 0 );
		Host.PrefetchSources( models, materials );

		foreach ( var batch in Host.InPakOrder( materials ).Chunk( PrefetchBatch ) )
		{
			Host.Prefetch( [], batch );
			foreach ( var guid in batch )
				_prefetched.Add( Host.GetMaterial( guid ) );
		}
		foreach ( var batch in Host.InPakOrder( models ).Chunk( PrefetchBatch ) )
		{
			Host.Prefetch( batch, [] );
			foreach ( var guid in batch )
				_prefetched.Add( Host.GetModel( guid ) );
		}
	}
}
