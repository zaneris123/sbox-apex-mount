using System;
using System.Collections.Concurrent;
using ApexMount.Formats;
using ApexMount.Oodle;

namespace ApexMount;

/// <summary>
/// Apex Legends (Steam app 1172470). Its content is in Respawn RPaks (v8) under paks/Win64, with the large texture mips
/// streamed from .starpak files next to them. Registered: the models of <see cref="ModelPaks"/> and the catalog paks
/// (<see cref="ModelRegistration"/>, <c>models/&lt;name&gt;.vmdl</c>), and the materials and textures of those paks and of
/// <see cref="TexturePaks"/> (<see cref="MaterialRegistration"/>, <c>materials/&lt;name&gt;.vmat</c>, <c>textures/.../&lt;name&gt;.vtex</c>).
/// A model's materials and textures are found by GUID in any indexed pak (<see cref="TryFindAsset"/>), as they're often
/// in another pak than the model, and built under their listed path when they have one (else <see cref="MaterialPath"/>).
/// </summary>
public sealed class GameMount : BaseGameMount
{
	public override string Ident => "apex";
	public override string Title => "Apex Legends";

	public const long AppId = 1172470;
	public override long? SteamAppId => AppId;

	/// <summary>Where the paks live, relative to the game's install folder.</summary>
	public const string PakDirectory = "paks/Win64";

	/// <summary>
	/// Paks whose materials and textures are listed besides those of <see cref="ModelRegistration.CatalogPaks"/> (see
	/// <see cref="MaterialRegistration"/>). Also indexed for GUID lookups.
	/// </summary>
	public static List<string> TexturePaks { get; } = ["common_early.rpak"];

	/// <summary>
	/// The paks whose models ("mdl_") get registered and opened at mount. The default is one small prop pak: one model
	/// (mdl/props/charm/charm_apex_asset_v21_prop_supplycrate_gold01.rmdl), with 2 materials and 6 textures, all with mips in
	/// the pak; the vertex data streams from the starpaks.
	/// </summary>
	public static List<string> ModelPaks { get; } = ["charm_apex_asset_v21_prop_supplycrate_gold01.rpak"];

	/// <summary>
	/// Paks indexed for GUID lookups (<see cref="TryFindAsset"/>) without registering anything from them, e.g. "common.rpak"
	/// for shared materials and textures. <see cref="TexturePaks"/>, <see cref="ModelPaks"/> and every pak opened through
	/// <see cref="GetPak"/> (map paks included) are indexed anyway.
	/// </summary>
	public static List<string> IndexPaks { get; } = ["common.rpak", "common_mp.rpak"];

	static readonly uint Txtr = RPak.FourCC( "txtr" );
	static readonly uint Mdl = RPak.FourCC( "mdl_" );
	static readonly uint Matl = RPak.FourCC( "matl" );

	BaseFileSystem _fileSystem;

	/// <summary>
	/// Every base pak name in paks/Win64. Patches like "common(01).rpak" aren't listed: a pak with a patch is opened
	/// from its newest patch (see <see cref="PakFileName"/>), under its base name.
	/// </summary>
	public IReadOnlyList<string> BasePaks => _basePaks;
	readonly List<string> _basePaks = [];

	/// <summary>
	/// Whether paks are read patched, as the game has them: from the patch patch_master.rpak names for them (else their
	/// highest numbered one). Off reads the base paks as shipped before the patches. Takes effect at the next mount.
	/// </summary>
	public static bool UsePatches { get; set; } = true;

	/// <summary>The file each patched pak is read from, by base pak name ("common.rpak" to "common(01).rpak").</summary>
	readonly Dictionary<string, string> _patchFiles = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Opened paks by name, each opened on first use and kept until shutdown.</summary>
	readonly ConcurrentDictionary<string, Lazy<PakFile>> _paks = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Opened starpaks by path, each opened on first use and kept until shutdown. Null when missing.</summary>
	readonly ConcurrentDictionary<string, Lazy<StarPak>> _starPaks = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Every asset of every indexed pak by GUID, the first pak indexed winning. Guarded by <see cref="_indexGate"/>.</summary>
	readonly Dictionary<ulong, (string Pak, RPak.Asset Asset)> _guidIndex = [];
	readonly HashSet<string> _indexedPaks = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Model names (normalized, see <see cref="ModelKey"/>) to GUIDs, filled as names are read.</summary>
	readonly Dictionary<string, ulong> _modelNames = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<ulong> _namedModels = [];
	readonly object _indexGate = new();
	readonly object _indexBuildGate = new();
	volatile bool _indexBuilt;

	/// <summary>Built models, materials and textures by GUID, each built once (a failure is cached too, until remount).</summary>
	// Held weakly: a model, material or texture is freed once nothing (no scene, no other resource) uses it.
	readonly WeakCache<Model> _models = new();
	readonly WeakCache<Material> _materials = new();
	readonly WeakCache<Texture> _textures = new();

	// CPU work done ahead of time by Prefetch (on worker threads), consumed once by the builders above on the main thread.
	readonly ConcurrentDictionary<ulong, IModelSource> _preparedModels = new();
	readonly ConcurrentDictionary<ulong, MaterialLoader.Prepared> _preparedMaterials = new();
	readonly ConcurrentDictionary<ulong, ITextureSource> _preparedTextures = new();
	readonly ConcurrentDictionary<ulong, bool> _effectMaterials = new();

	// The listed (registered) path of each material and texture by GUID, set once per mount by MaterialRegistration and only
	// read after. Built resources take these as their names, so a resource used by a model is the one the browser shows.
	Dictionary<ulong, string> _materialPaths = [];
	Dictionary<ulong, string> _texturePaths = [];

	/// <summary>Sets the paths <see cref="MaterialRegistration"/> listed materials and textures at (called during Mount).</summary>
	internal void SetListedPaths( Dictionary<ulong, string> materials, Dictionary<ulong, string> textures )
	{
		_materialPaths = materials;
		_texturePaths = textures;
	}

	/// <summary>A material's name: the path it's listed at, else <see cref="MaterialPath"/>.</summary>
	public string GetMaterialPath( ulong guid ) => _materialPaths.TryGetValue( guid, out var path ) ? path : MaterialPath( guid );

	/// <summary>A texture's name: the path it's listed at, else <see cref="TexturePath"/> under its pak.</summary>
	string GetTexturePath( string pakName, ulong guid ) => _texturePaths.TryGetValue( guid, out var path ) ? path : TexturePath( PakFolder( pakName ), guid );

	/// <summary>
	/// Whether a material is an unlit effect (<see cref="MaterialAsset.IsUnlitEffect"/>), which isn't drawn: complex.shader
	/// would show it as an opaque surface. False when unknown.
	/// </summary>
	public bool IsEffectMaterial( ulong guid ) => guid != 0 && _effectMaterials.GetOrAdd( guid, g =>
	{
		if ( !TryFindAsset( g, out var pakName, out var asset ) || asset.Type != Matl || !MaterialAsset.CanRead( asset ) )
			return false;
		try { return MaterialAsset.ReadIsUnlitEffect( GetPak( pakName ), asset ); }
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException ) { return false; }
	} );

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_fileSystem = context.GetFileSystem( AppId );
		IsInstalled = _fileSystem is not null && _fileSystem.DirectoryExists( PakDirectory );
	}

	protected override void Shutdown()
	{
		// Static caches that point back at this mount would keep it, its loaders and everything they built alive after
		// an unmount.
		ShaderSetReflection.ReleaseCaches();
		MapLoader.ReleaseIndexes();
		foreach ( var pak in _paks.Values )
		{
			if ( pak.IsValueCreated )
				pak.Value.Dispose();
		}
		_paks.Clear();
		foreach ( var starPak in _starPaks.Values )
		{
			if ( starPak.IsValueCreated )
				starPak.Value?.Dispose();
		}
		_starPaks.Clear();
		_basePaks.Clear();
		_patchFiles.Clear();
		lock ( _indexGate )
		{
			_guidIndex.Clear();
			_indexedPaks.Clear();
			_modelNames.Clear();
			_namedModels.Clear();
		}
		_indexBuilt = false;
		_models.Clear();
		_materials.Clear();
		_textures.Clear();
		_preparedModels.Clear();
		_preparedMaterials.Clear();
		_preparedTextures.Clear();
		_effectMaterials.Clear();
		_materialPaths = [];
		_texturePaths = [];
	}

	protected override Task Mount( MountContext context )
	{
		Shutdown();
		if ( _fileSystem is null )
			return Task.CompletedTask;
		var mountTimer = System.Diagnostics.Stopwatch.StartNew();

		var patches = new List<string>();
		foreach ( var name in _fileSystem.FindFile( PakDirectory, "*.rpak" ).Order( StringComparer.OrdinalIgnoreCase ) )
		{
			var file = Path.GetFileName( name );
			if ( RPak.PatchNumber( file ) > 0 )
				patches.Add( file );
			else if ( !file.Contains( '(' ) )
				_basePaks.Add( file );
		}
		if ( UsePatches )
			FindPatches( patches );

		RegisterModels( context );

		try
		{
			MaterialRegistration.Register( this, context );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException or InvalidOperationException )
		{
			context.AddError( $"Materials and textures were not registered: {e.Message}" );
		}

		GradingLoader.Register( this, context );

		try
		{
			MapRegistration.Register( this, context );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException or InvalidOperationException )
		{
			context.AddError( $"Maps were not registered: {e.Message}" );
		}

		IsMounted = true;
		LastMountMilliseconds = mountTimer.ElapsedMilliseconds;
		Log.Info( $"Apex: mounted in {LastMountMilliseconds} ms; registered {ModelRegistration.LastReport}; {MaterialRegistration.LastReport}." );
		return Task.CompletedTask;
	}

	/// <summary>How long the last <see cref="Mount"/> took, for diagnostics.</summary>
	public long LastMountMilliseconds { get; private set; }

	/// <summary>
	/// The models ("mdl_") of <see cref="ModelPaks"/>, then the models of the base paks in
	/// <see cref="ModelRegistration.CatalogPaks"/> (names only, see <see cref="ModelRegistration"/>).
	/// </summary>
	void RegisterModels( MountContext context )
	{
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var models = 0;
		foreach ( var pakName in ModelPaks )
		{
			if ( !_basePaks.Contains( pakName, StringComparer.OrdinalIgnoreCase ) )
			{
				context.AddError( $"{pakName} is not in {PakDirectory}." );
				continue;
			}

			RPak pak;
			try
			{
				pak = GetPak( pakName );
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
			{
				context.AddError( $"{pakName} was not mounted: {e.Message}" );
				continue;
			}

			var folder = PakFolder( pakName );
			foreach ( var asset in pak.Assets )
			{
				if ( asset.Type == Mdl )
				{
					var path = ModelPath( folder, asset.Guid, GetModelName( pak, asset ) );
					if ( !paths.Add( path ) )
						continue;
					context.Add( ResourceType.Model, path, new ModelLoader( pakName, asset ) );
					models++;
				}
			}
		}

		try
		{
			models += ModelRegistration.Register( this, context, paths );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException or InvalidOperationException )
		{
			context.AddError( $"Base pak models were not registered: {e.Message}" );
		}

		if ( (ModelPaks.Count > 0 || ModelRegistration.CatalogPaks.Count > 0) && models == 0 )
			context.AddError( "No Apex Legends models were found." );
	}

	/// <summary>Remembers a model name read at registration, for <see cref="GetModel(string)"/> and <see cref="FindModelGuid"/>.</summary>
	internal void RememberModelName( ulong guid, string name )
	{
		lock ( _indexGate )
		{
			_namedModels.Add( guid );
			if ( ModelKey( name ) is { } key )
				_modelNames.TryAdd( key, guid );
		}
	}

	/// <summary>A base pak's file size in bytes, or -1 when it can't be read.</summary>
	internal long PakFileSize( string pakName )
	{
		try { return _fileSystem?.FileSize( $"{PakDirectory}/{pakName}" ) ?? -1; }
		catch ( Exception e ) when ( e is IOException or InvalidOperationException ) { return -1; }
	}

	/// <summary>Whether a pak is one of <see cref="TexturePaks"/>, <see cref="ModelPaks"/> or <see cref="IndexPaks"/>.</summary>
	internal static bool IsIndexedOnPurpose( string pakName ) =>
		TexturePaks.Concat( ModelPaks ).Concat( IndexPaks ).Contains( pakName, StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Closes a pak opened only to read its asset table at registration. Its assets stay in the GUID index, and
	/// <see cref="GetPak"/> reopens it when one of them is loaded. Only call this while nothing else reads the pak.
	/// </summary>
	internal void ReleasePak( string name )
	{
		if ( _paks.TryRemove( name, out var lazy ) && lazy.IsValueCreated )
			lazy.Value.Dispose();
	}

	/// <summary>The mount-relative path a pak's texture is registered at.</summary>
	public static string TexturePath( string pakFolder, ulong guid ) => $"textures/{pakFolder}/{guid:x16}.vtex";

	/// <summary>
	/// The mount-relative path of a model: <c>models/&lt;name&gt;.vmdl</c> from its asset name ("mdl/props/x.rmdl" gives
	/// "models/props/x.vmdl"), or <c>models/&lt;pak&gt;/&lt;guid&gt;.vmdl</c> when the name isn't known.
	/// </summary>
	public static string ModelPath( string pakFolder, ulong guid, string name ) =>
		ModelKey( name ) is { Length: > 0 } key ? $"models/{key}.vmdl" : $"models/{pakFolder}/{guid:x16}.vmdl";

	/// <summary>The mount-relative path of a material by GUID, for materials not listed by name (see <see cref="GetMaterialPath"/>).</summary>
	public static string MaterialPath( ulong guid ) => $"materials/{guid:x16}.vmat";

	/// <summary>A pak's folder name in mount paths: "common_early.rpak" is "common_early".</summary>
	public static string PakFolder( string pakName ) => Path.GetFileNameWithoutExtension( pakName ).ToLowerInvariant();

	/// <summary>
	/// A model name without its folder prefix and extension, lower case with forward slashes: "mdl/Props/x.rmdl",
	/// "models/props/x.vmdl", "props/x.rmdl" and "props/x" are all "props/x". Null for an empty name.
	/// </summary>
	public static string ModelKey( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;
		name = name.Trim().Replace( '\\', '/' ).ToLowerInvariant();
		if ( name.StartsWith( "mount://" ) && name.IndexOf( '/', 8 ) is var slash and > 0 )
			name = name[(slash + 1)..];
		foreach ( var prefix in new[] { "mdl/", "models/" } )
			if ( name.StartsWith( prefix ) ) { name = name[prefix.Length..]; break; }
		foreach ( var extension in new[] { ".rmdl", ".vmdl", ".mdl" } )
			if ( name.EndsWith( extension ) ) { name = name[..^extension.Length]; break; }
		return name.Length == 0 ? null : name;
	}

	/// <summary>
	/// Finds an asset of any type by GUID in the indexed paks: <see cref="TexturePaks"/>, <see cref="ModelPaks"/>,
	/// <see cref="IndexPaks"/> and every pak opened so far (map paks once a map has opened them).
	/// </summary>
	public bool TryFindAsset( ulong guid, out string pak, out RPak.Asset asset )
	{
		EnsureIndex();
		lock ( _indexGate )
		{
			if ( _guidIndex.TryGetValue( guid, out var entry ) )
			{
				(pak, asset) = entry;
				return true;
			}
		}
		pak = null;
		asset = default;
		return false;
	}

	/// <summary>Opens (and so indexes) the registered paks the first time a GUID is looked up.</summary>
	void EnsureIndex()
	{
		if ( _indexBuilt )
			return;
		// A gate of its own, so lookups wait for the whole index; opening a pak takes _indexGate to add its assets.
		lock ( _indexBuildGate )
		{
			if ( _indexBuilt )
				return;
			foreach ( var pakName in TexturePaks.Concat( ModelPaks ).Concat( IndexPaks ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray() )
			{
				if ( !_basePaks.Contains( pakName, StringComparer.OrdinalIgnoreCase ) )
					continue;
				try
				{
					GetPak( pakName );
				}
				catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
				{
					Log.Warning( $"{pakName} was not indexed: {e.Message}" );
				}
			}
			_indexBuilt = true;
		}
	}

	/// <summary>Adds a pak's assets to the GUID index, once.</summary>
	void IndexPak( string name, RPak pak )
	{
		lock ( _indexGate )
		{
			if ( !_indexedPaks.Add( name ) )
				return;
			foreach ( var asset in pak.Assets )
				_guidIndex.TryAdd( asset.Guid, (name, asset) );
		}
	}

	/// <summary>A model asset's name, read from its header and remembered for <see cref="GetModel(string)"/>.</summary>
	string GetModelName( RPak pak, RPak.Asset asset )
	{
		var name = ModelSource.ReadName( pak, asset );
		lock ( _indexGate )
		{
			_namedModels.Add( asset.Guid );
			if ( ModelKey( name ) is { } key )
				_modelNames.TryAdd( key, asset.Guid );
		}
		return name;
	}

	/// <summary>The mount-relative path a model is (or would be) registered at, or null when no indexed pak has it.</summary>
	public string GetModelPath( ulong guid )
	{
		if ( !TryFindAsset( guid, out var pakName, out var asset ) || asset.Type != Mdl )
			return null;
		return ModelPath( PakFolder( pakName ), guid, GetModelName( GetPak( pakName ), asset ) );
	}

	/// <summary>
	/// A model ("mdl_" asset) by GUID from any indexed pak, built on first use and cached. A model whose geometry can't be
	/// read is a box with the error material. Null when no indexed pak has the GUID.
	/// </summary>
	public Model GetModel( ulong guid )
	{
		if ( !TryFindAsset( guid, out var pakName, out var asset ) || asset.Type != Mdl )
			return null;
		return _models.Get( guid, () => BuildModel( pakName, asset ) );
	}

	/// <summary>
	/// A model by name ("mdl/props/x.rmdl", "models/props/x.vmdl" or "props/x"), from any indexed pak, cached as
	/// <see cref="GetModel(ulong)"/>. Null when no indexed pak has it.
	/// </summary>
	public Model GetModel( string name )
	{
		if ( ModelKey( name ) is not { } key )
			return null;
		EnsureIndex();
		ulong guid;
		lock ( _indexGate )
		{
			if ( !_modelNames.TryGetValue( key, out guid ) )
				guid = 0;
		}
		if ( guid == 0 )
		{
			// Read the names of the indexed models not named yet (those of map paks, say), then look again.
			(string Pak, RPak.Asset Asset)[] unnamed;
			lock ( _indexGate )
				unnamed = _guidIndex.Values.Where( e => e.Asset.Type == Mdl && !_namedModels.Contains( e.Asset.Guid ) ).ToArray();
			foreach ( var (pakName, asset) in unnamed )
			{
				try { GetModelName( GetPak( pakName ), asset ); }
				catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException ) { }
			}
			lock ( _indexGate )
			{
				if ( !_modelNames.TryGetValue( key, out guid ) )
					return null;
			}
		}
		return GetModel( guid );
	}

	Model BuildModel( string pakName, RPak.Asset asset )
	{
		var pak = GetPak( pakName );
		// Named by its full mount path (as the Source and Quake mounts name theirs), so a scene that references the model
		// - a saved scene, or play mode's copy of the editor's - finds it again through the mount once this instance is gone.
		var path = $"mount://{Ident}/{ModelPath( PakFolder( pakName ), asset.Guid, GetModelName( pak, asset ) )}";
		try
		{
			IModelSource source;
			if ( !_preparedModels.TryRemove( asset.Guid, out source ) )
			{
				using ( LoadStats.Measure( "model decode" ) ) source = ModelSource.Open( this, pak, asset );
				_buildingMaterials = BuildMaterials( source.MaterialGuids );
			}
			using ( LoadStats.Measure( "model build (incl. materials)" ) ) return ModelLoader.Create( source, path, GetMaterial );
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			Log.Warning( $"{path}: {e.Message} Using a placeholder." );
			return ModelLoader.CreateFallback( path, null );
		}
		finally
		{
			_buildingMaterials = null;
		}
	}

	/// <summary>Holds the materials of the model being built until <see cref="ModelLoader.KeepMaterials"/> does: <see cref="_materials"/> is weak.</summary>
	Material[] _buildingMaterials;

	/// <summary>
	/// A model's materials, their textures read in parallel: a character or gun with many skins has a couple of hundred,
	/// which take seconds one after another. A few at a time, so only one batch's mips are in memory at once.
	/// </summary>
	Material[] BuildMaterials( IReadOnlyList<ulong> guids )
	{
		const int Batch = 16;
		var distinct = guids.Where( g => g != 0 ).Distinct().ToArray();
		var built = new List<Material>( distinct.Length );
		foreach ( var batch in distinct.Chunk( Batch ) )
		{
			Prefetch( [], batch );
			foreach ( var guid in batch )
				built.Add( GetMaterial( guid ) );
		}
		return built.ToArray();
	}

	/// <summary>
	/// A material ("matl" asset) by GUID from any indexed pak, built on first use and cached. The error material when it
	/// can't be read; null when no indexed pak has the GUID.
	/// </summary>
	public Material GetMaterial( ulong guid )
	{
		if ( !TryFindAsset( guid, out var pakName, out var asset ) || asset.Type != Matl )
			return null;
		return _materials.Get( guid, () =>
		{
			var path = GetMaterialPath( guid );
			try
			{
				if ( _preparedMaterials.TryRemove( guid, out var prepared ) )
					using ( LoadStats.Measure( "material upload" ) ) return MaterialLoader.Finish( this, prepared, path );
				IMaterialSource source;
				using ( LoadStats.Measure( "material read" ) ) source = MaterialSource.Open( this, GetPak( pakName ), asset );
				using ( LoadStats.Measure( "material build (incl. textures)" ) ) return MaterialLoader.Create( this, source, path );
			}
			catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
			{
				Log.Warning( $"{path} ({pakName}): {e.Message} Using the error material." );
				return MaterialLoader.ErrorMaterial;
			}
		} );
	}

	/// <summary>
	/// These assets in the order the paks hold them. Reads near each other share decompressed blocks (16 MiB, which take a
	/// quarter of a second each); in any other order a big load evicts and decompresses the same ones over and over.
	/// </summary>
	internal ulong[] InPakOrder( IEnumerable<ulong> guids ) => guids
		.Select( g => (Guid: g, Found: TryFindAsset( g, out var pak, out var asset ), Pak: pak, asset.Header) )
		.OrderBy( a => a.Found ? a.Pak : "", StringComparer.OrdinalIgnoreCase ).ThenBy( a => a.Header.Index ).ThenBy( a => a.Header.Offset )
		.Select( a => a.Guid ).ToArray();

	/// <summary>
	/// Does the CPU work for these models and materials (and the materials of these models) in parallel: decodes the
	/// models, reads and packs the materials' textures. <see cref="GetModel(ulong)"/> and <see cref="GetMaterial"/> then
	/// only create GPU resources, on the calling thread. GUIDs already built, or not found, are skipped.
	/// </summary>
	public void Prefetch( IEnumerable<ulong> modelGuids, IEnumerable<ulong> materialGuids )
	{
		var models = modelGuids.Where( g => g != 0 && !_models.Contains( g ) && !_preparedModels.ContainsKey( g )
			&& TryFindAsset( g, out _, out var a ) && a.Type == Mdl ).Distinct().ToArray();
		using ( LoadStats.Measure( "prefetch models (wall)" ) )
		{
			Sandbox.Utility.Parallel.For( 0, models.Length, i =>
			{
				if ( !TryFindAsset( models[i], out var pakName, out var asset ) )
					return;
				try
				{
					using ( LoadStats.Measure( "model decode" ) )
						_preparedModels[asset.Guid] = ModelSource.Open( this, GetPak( pakName ), asset );
				}
				catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
				{
					// Left for GetModel, which logs it and uses a placeholder.
				}
			} );
		}

		var materials = InPakOrder( materialGuids.Concat( models.SelectMany( g => _preparedModels.TryGetValue( g, out var m ) ? m.MaterialGuids : [] ) )
			.Where( g => g != 0 && !_materials.Contains( g ) && !_preparedMaterials.ContainsKey( g )
				&& TryFindAsset( g, out _, out var a ) && a.Type == Matl ).Distinct() );
		using ( LoadStats.Measure( "prefetch materials (wall)" ) )
		{
			Sandbox.Utility.Parallel.For( 0, materials.Length, i =>
			{
				if ( !TryFindAsset( materials[i], out var pakName, out var asset ) )
					return;
				try
				{
					IMaterialSource source;
					using ( LoadStats.Measure( "material read" ) ) source = MaterialSource.Open( this, GetPak( pakName ), asset );
					_preparedMaterials[asset.Guid] = MaterialLoader.Prepare( this, source, GetMaterialPath( asset.Guid ) );
				}
				catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
				{
					// Left for GetMaterial, which logs it and uses the error material.
				}
			} );
		}
	}

	/// <summary>
	/// Drops CPU data prefetched for a build that the build didn't consume (a map prefetches more than it ends up
	/// placing), and forgets cache entries whose resources have been freed. Called when a map build finishes.
	/// </summary>
	internal void DropPrepared()
	{
		_preparedModels.Clear();
		_preparedMaterials.Clear();
		_preparedTextures.Clear();
		OodleDecoder.ReleaseIdle();
		OodleBlockReader.ReleaseAll();
		_models.Prune();
		_materials.Prune();
		_textures.Prune();
	}

	/// <summary>Live counts, for diagnostics: built resources still in use, and prefetched data not yet consumed.</summary>
	internal string CacheReport() =>
		$"models {_models.AliveCount}, materials {_materials.AliveCount}, textures {_textures.AliveCount}, prepared {_preparedModels.Count}/{_preparedMaterials.Count}/{_preparedTextures.Count}, paks {_paks.Count}, block cache {Oodle.OodleBlockReader.CachedBytes / 1048576} MB";

	/// <summary>Reads a texture's mips ahead of <see cref="GetTexture"/> (thread-safe), unless it's built or read already.</summary>
	internal void PrefetchTexture( ulong guid )
	{
		if ( _textures.Contains( guid ) || _preparedTextures.ContainsKey( guid ) )
			return;
		if ( !TryFindAsset( guid, out var pakName, out var asset ) || asset.Type != Txtr )
			return;
		try
		{
			using ( LoadStats.Measure( "texture read" ) )
				_preparedTextures.TryAdd( guid, TextureSource.Open( this, GetPak( pakName ), asset ) );
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			// Left for GetTexture, which logs it.
		}
	}

	/// <summary>A model's GUID by name ("mdl/props/x.rmdl", ...), or 0. See <see cref="GetModel(string)"/>.</summary>
	public ulong FindModelGuid( string name )
	{
		if ( ModelKey( name ) is not { } key )
			return 0;
		EnsureIndex();
		lock ( _indexGate )
		{
			if ( _modelNames.TryGetValue( key, out var guid ) )
				return guid;
		}
		// Name every indexed model not named yet (once; later lookups hit the index), in parallel.
		(string Pak, RPak.Asset Asset)[] unnamed;
		lock ( _indexGate )
			unnamed = _guidIndex.Values.Where( e => e.Asset.Type == Mdl && !_namedModels.Contains( e.Asset.Guid ) ).ToArray();
		using ( LoadStats.Measure( "name models (wall)" ) )
		{
			Sandbox.Utility.Parallel.For( 0, unnamed.Length, i =>
			{
				try { GetModelName( GetPak( unnamed[i].Pak ), unnamed[i].Asset ); }
				catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
				{
					// Unreadable: don't try it again on every lookup.
					lock ( _indexGate ) _namedModels.Add( unnamed[i].Asset.Guid );
				}
			} );
		}
		lock ( _indexGate )
			return _modelNames.TryGetValue( key, out var found ) ? found : 0;
	}

	/// <summary>
	/// A texture ("txtr" asset) by GUID from any indexed pak, built on first use and cached (directly, as the Titanfall 2
	/// mount's RespawnAssets.LoadTexture does, whether or not its pak's textures are registered). Null when it can't be loaded.
	/// </summary>
	public Texture GetTexture( ulong guid )
	{
		if ( !TryFindAsset( guid, out var pakName, out var asset ) || asset.Type != Txtr )
			return null;
		return _textures.Get( guid, () =>
		{
			var name = GetTexturePath( pakName, guid );
			try
			{
				ITextureSource source;
				if ( !_preparedTextures.TryRemove( guid, out source ) )
					using ( LoadStats.Measure( "texture read" ) ) source = TextureSource.Open( this, GetPak( pakName ), asset );
				Texture texture;
				using ( LoadStats.Measure( "texture gpu" ) ) texture = TextureLoader.Create( source, name );
				return texture is { IsValid: true, IsError: false } ? texture : null;
			}
			catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
			{
				Log.Warning( $"{name}: {e.Message}" );
				return null;
			}
		} );
	}

	/// <summary>A base pak by file name (e.g. "common_early.rpak"), opened and cached on first use.</summary>
	public RPak GetPak( string name ) => GetPakFile( name ).Pak;

	/// <summary>
	/// Picks the file each base pak is read from: the patch patch_master.rpak names (what the game loads), else the
	/// highest numbered patch there is.
	/// </summary>
	void FindPatches( List<string> patchFiles )
	{
		var present = new HashSet<string>( patchFiles, StringComparer.OrdinalIgnoreCase );
		Dictionary<string, int> master = null;
		if ( _fileSystem.FileExists( $"{PakDirectory}/patch_master.rpak" ) )
		{
			try
			{
				using var file = new PakFile( _fileSystem, PakDirectory, "patch_master.rpak" );
				master = RPakPatch.ReadPatchMaster( file.Pak );
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
			{
				Log.Warning( $"Apex: patch_master.rpak could not be read ({e.Message}); using the highest numbered patches." );
			}
		}

		var bases = new HashSet<string>( _basePaks, StringComparer.OrdinalIgnoreCase );
		foreach ( var patch in patchFiles )
		{
			var baseName = RPak.BaseName( patch );
			if ( !bases.Contains( baseName ) )
				continue;
			var number = RPak.PatchNumber( patch );
			if ( master is not null && master.TryGetValue( baseName, out var wanted ) && wanted > 0
				&& present.Contains( RPak.PatchFileName( baseName, wanted ) ) && number != wanted )
				continue;
			if ( !_patchFiles.TryGetValue( baseName, out var current ) || RPak.PatchNumber( current ) < number )
				_patchFiles[baseName] = patch;
		}
	}

	/// <summary>The file a pak is read from: its newest patch ("common(01).rpak"), or the pak itself.</summary>
	public string PakFileName( string name ) => _patchFiles.TryGetValue( name, out var file ) ? file : name;

	/// <summary>
	/// A pak's size for caches keyed on it: its file size, plus its patch's size (shifted up) when it's read patched,
	/// so a new patch invalidates them too. -1 when it can't be read.
	/// </summary>
	internal long PakCacheSize( string pakName )
	{
		var size = PakFileSize( pakName );
		var file = PakFileName( pakName );
		if ( size < 0 || file == pakName )
			return size;
		var patchSize = PakFileSize( file );
		return patchSize < 0 ? -1 : size + (patchSize << 32);
	}

	PakFile GetPakFile( string name )
	{
		var lazy = _paks.GetOrAdd( name, n => new Lazy<PakFile>( () => new PakFile( _fileSystem, PakDirectory, PakFileName( n ) ) ) );
		try
		{
			var file = lazy.Value;
			IndexPak( name, file.Pak );
			return file;
		}
		catch
		{
			// Don't cache a failure: drop it so a later call can try again.
			_paks.TryRemove( new KeyValuePair<string, Lazy<PakFile>>( name, lazy ) );
			throw;
		}
	}

	/// <summary>
	/// A starpak a pak references (e.g. "paks/Win64/pc_all.opt.starpak"), opened and cached on first use, or null when
	/// it isn't installed (the .opt.starpak with the highest resolution mips is an optional download).
	/// </summary>
	public StarPak GetStarPak( string path )
	{
		var lazy = _starPaks.GetOrAdd( path, p => new Lazy<StarPak>( () =>
		{
			var stream = OpenGameFile( p );
			return stream is null ? null : StarPak.Open( p, stream );
		} ) );
		try
		{
			return lazy.Value;
		}
		catch
		{
			_starPaks.TryRemove( new KeyValuePair<string, Lazy<StarPak>>( path, lazy ) );
			throw;
		}
	}

	/// <summary>
	/// Opens a file the pak references, such as a starpak ("paks/Win64/pc_all.starpak"), relative to the install
	/// folder. Null when it isn't there.
	/// </summary>
	public Stream OpenGameFile( string path )
	{
		path = path.Replace( '\\', '/' );
		return _fileSystem is not null && _fileSystem.FileExists( path ) ? _fileSystem.OpenRead( path ) : null;
	}

	/// <summary>Whether the install folder has a file.</summary>
	internal bool GameFileExists( string path ) => _fileSystem is not null && _fileSystem.FileExists( path );

	/// <summary>The files in one of the install's folders that match a pattern; none when the folder isn't there.</summary>
	internal IEnumerable<string> FindGameFiles( string directory, string pattern ) =>
		_fileSystem is not null && _fileSystem.DirectoryExists( directory ) ? _fileSystem.FindFile( directory, pattern ) : [];

	/// <summary>
	/// One pak, read through s&amp;box's file system (System.IO.File is not on the whitelist). The streams stay open
	/// and reads of each are serialized, because loaders can run on several threads at once. A patch pak also keeps
	/// the older paks it's rebuilt from open.
	/// </summary>
	sealed class PakFile : IDisposable
	{
		readonly List<(Stream Stream, object Gate)> _streams = [];

		public RPak Pak { get; }

		/// <param name="fileName">The pak's file in <paramref name="directory"/>: a base pak or its newest patch.</param>
		public PakFile( BaseFileSystem fileSystem, string directory, string fileName )
		{
			try
			{
				Pak = new RPak( fileName, Open( fileSystem, $"{directory}/{fileName}" ), n => Open( fileSystem, $"{directory}/{n}" ) );
			}
			catch
			{
				CloseStreams();
				throw;
			}
		}

		ReadBytes Open( BaseFileSystem fileSystem, string path )
		{
			var stream = fileSystem.OpenRead( path );
			var gate = new object();
			lock ( _streams )
				_streams.Add( (stream, gate) );
			return ( position, destination ) =>
			{
				lock ( gate )
				{
					stream.Position = position;
					stream.ReadExactly( destination );
				}
			};
		}

		void CloseStreams()
		{
			lock ( _streams )
			{
				foreach ( var (stream, gate) in _streams )
					lock ( gate )
						stream.Dispose();
				_streams.Clear();
			}
		}

		public void Dispose()
		{
			Pak?.ReleaseCache();
			CloseStreams();
		}
	}
}
