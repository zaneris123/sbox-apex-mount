using System;
using System.Collections.Concurrent;
using ApexMount.Formats;
using ApexMount.Oodle;

namespace ApexMount;

/// <summary>
/// Building models, materials and textures by GUID or name, the weak caches they're kept in, and reading them ahead in
/// parallel.
/// </summary>
partial class GameMount
{
	static readonly uint Txtr = RPak.FourCC( "txtr" );
	static readonly uint Mdl = RPak.FourCC( "mdl_" );
	static readonly uint Matl = RPak.FourCC( "matl" );

	/// <summary>Model names (normalized, see <see cref="ModelKey"/>) to GUIDs, filled as names are read.</summary>
	readonly Dictionary<string, ulong> _modelNames = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<ulong> _namedModels = [];
	/// <summary>Models indexed since names were last read by <see cref="FindModelGuid"/>, some of them named since. Guarded by <see cref="_indexGate"/>.</summary>
	readonly List<(string Pak, RPak.Asset Asset)> _unnamedModels = [];
	readonly object _namingGate = new();

	/// <summary>Built models, materials and textures by GUID, each built once (a failure is cached too, until remount).</summary>
	// Held weakly: a model, material or texture is freed once nothing (no scene, no other resource) uses it.
	readonly WeakCache<Model> _models = new();
	readonly WeakCache<Material> _materials = new();
	readonly WeakCache<Texture> _textures = new();

	// CPU work done ahead of time by Prefetch (on worker threads), consumed once by the builders above on the main thread.
	readonly ConcurrentDictionary<ulong, IModelSource> _preparedModels = new();
	readonly ConcurrentDictionary<ulong, IMaterialSource> _preparedMaterials = new();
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
		catch ( Exception e ) when ( e.IsUnreadable() ) { return false; }
	} );

	/// <summary>A particle effect ("efct" asset) by GUID from any indexed pak, or null when there is none.</summary>
	internal EffectAsset ReadEffect( ulong guid ) =>
		TryFindAsset( guid, out var pakName, out var asset ) && EffectAsset.CanRead( asset ) ? EffectAsset.Read( GetPak( pakName ), asset ) : null;

	/// <summary>What a particle material draws sprites with, by its GUID, or null when no indexed pak has it.</summary>
	internal SpriteMaterial GetEffectMaterial( ulong guid ) =>
		TryFindAsset( guid, out var pakName, out var asset ) && MaterialAsset.CanRead( asset )
			? SpriteMaterial.Read( GetPak( pakName ), asset, g => TryFindAsset( g, out var pak, out var a ) ? (GetPak( pak ), a) : null ) : null;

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

	/// <summary>A model asset's name, read from its header and remembered for <see cref="GetModel(string)"/>.</summary>
	string GetModelName( RPak pak, RPak.Asset asset )
	{
		var name = ModelSource.ReadName( pak, asset );
		RememberModelName( asset.Guid, name );
		return name;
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
	public Model GetModel( string name ) => FindModelGuid( name ) is var guid and not 0 ? GetModel( guid ) : null;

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
			using ( LoadStats.Measure( "model build (incl. materials)" ) ) return ModelLoader.Create( source, path, GetMaterial, GetSurface );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{path}: {e.Message} Using a placeholder." );
			return ModelLoader.CreateFallback( path );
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
			catch ( Exception e ) when ( e.IsUnreadable() )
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

	/// <summary>These assets in the order the paks hold their data, for reading more of them than their headers.</summary>
	ulong[] InDataOrder( IEnumerable<ulong> guids ) => guids
		.Select( g => (Guid: g, Found: TryFindAsset( g, out var pak, out var asset ), Pak: pak, asset.Data) )
		.Where( a => a.Found )
		.OrderBy( a => a.Pak, StringComparer.OrdinalIgnoreCase ).ThenBy( a => GetPak( a.Pak ).BlockOf( a.Data ) ).ThenBy( a => a.Data.Index ).ThenBy( a => a.Data.Offset )
		.Select( a => a.Guid ).ToArray();

	static void ParallelFor( int count, Action<int> body ) => Sandbox.Utility.Parallel.For( 0, count, body );

	/// <summary>
	/// Reads what these materials and the materials of these models are, but not their textures, for a load that will build
	/// them a batch at a time. A material leads from asset to asset (its shader set, that one's shaders, its textures), all over
	/// the paks: reading each kind for the whole load at once, block by block, decompresses a block once or twice rather than
	/// for every batch. What's read is small.
	/// </summary>
	public void PrefetchSources( IEnumerable<ulong> modelGuids, IEnumerable<ulong> materialGuids )
	{
		using var measure = LoadStats.Measure( "prefetch sources (wall)" );
		var models = modelGuids.ToArray();
		var worldMaterials = materialGuids.ToArray();
		// The paks these are in, and the common ones, which have most of the shaders and textures
		var paks = models.Concat( worldMaterials ).Select( g => TryFindAsset( g, out var pak, out _ ) ? pak : null )
			.Concat( _basePaks.Where( IsIndexedOnPurpose ) ).Where( p => p is not null ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		foreach ( var pak in paks )
			GetPak( pak ).KeepHeaders( ParallelFor );

		var used = new IReadOnlyList<ulong>[models.Length];
		ParallelFor( models.Length, i =>
		{
			if ( !TryFindAsset( models[i], out var pakName, out var asset ) || asset.Type != Mdl )
				return;
			try { used[i] = ModelSource.ReadMaterials( GetPak( pakName ), asset ); }
			catch ( Exception e ) when ( e.IsUnreadable() ) { }
		} );

		var materials = InDataOrder( worldMaterials.Concat( used.SelectMany( u => u ?? [] ) ).Distinct()
			.Where( g => g != 0 && !_materials.Contains( g ) && !_preparedMaterials.ContainsKey( g ) && TryFindAsset( g, out _, out var a ) && a.Type == Matl ) );
		(RPak, RPak.Asset)? Lookup( ulong guid ) => TryFindAsset( guid, out var pakName, out var asset ) ? (GetPak( pakName ), asset) : null;
		var shaderSets = new HashSet<ulong>();
		foreach ( var guid in materials )
		{
			try
			{
				if ( Lookup( guid ) is var (pak, asset) )
					shaderSets.Add( MaterialAsset.ReadShaderSet( pak, asset ) );
			}
			catch ( Exception e ) when ( e.IsUnreadable() ) { }
		}
		ShaderSetReflection.ReadAhead( shaderSets, Lookup, ParallelFor );
		PrepareSources( materials );
	}

	/// <summary>Reads materials without their textures, those that aren't read already.</summary>
	void PrepareSources( ulong[] materials ) => ParallelFor( materials.Length, i =>
	{
		if ( !_preparedMaterials.ContainsKey( materials[i] ) )
			Prepare( _preparedMaterials, materials[i], ( pak, asset ) =>
			{
				using ( LoadStats.Measure( "material read" ) ) return MaterialSource.Open( this, pak, asset );
			} );
	} );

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
			Sandbox.Utility.Parallel.For( 0, models.Length, i => Prepare( _preparedModels, models[i], ( pak, asset ) =>
			{
				using ( LoadStats.Measure( "model decode" ) ) return ModelSource.Open( this, pak, asset );
			} ) );

		var materials = InPakOrder( materialGuids.Concat( models.SelectMany( g => _preparedModels.TryGetValue( g, out var m ) ? m.MaterialGuids : [] ) )
			.Where( g => g != 0 && !_materials.Contains( g ) && TryFindAsset( g, out _, out var a ) && a.Type == Matl ).Distinct() );
		using ( LoadStats.Measure( "prefetch materials (wall)" ) )
		{
			PrepareSources( materials );
			// Each texture once, though several materials use it.
			var textures = InDataOrder( materials.SelectMany( g => _preparedMaterials.TryGetValue( g, out var m ) ? MaterialLoader.Textures( m ) : [] )
				.Where( g => g != 0 ).Distinct() );
			ParallelFor( textures.Length, i => PrefetchTexture( textures[i] ) );
		}
	}

	/// <summary>
	/// Reads an asset ahead of its build (thread-safe). One that can't be read is left for the build, which logs it and uses
	/// a placeholder.
	/// </summary>
	void Prepare<T>( ConcurrentDictionary<ulong, T> prepared, ulong guid, Func<RPak, RPak.Asset, T> open )
	{
		if ( !TryFindAsset( guid, out var pakName, out var asset ) )
			return;
		try
		{
			prepared.TryAdd( guid, open( GetPak( pakName ), asset ) );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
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
		foreach ( var pak in _paks.Values )
			if ( pak.IsValueCreated )
				pak.Value.Pak.ReleaseHeaders();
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
		if ( TryFindAsset( guid, out _, out var asset ) && asset.Type == Txtr )
			Prepare( _preparedTextures, guid, ( pak, a ) =>
			{
				using ( LoadStats.Measure( "texture read" ) ) return TextureSource.Open( this, pak, a );
			} );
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
		// Name every indexed model not named yet (once; later lookups hit the index), in parallel. Others that look for a name
		// meanwhile wait for it.
		lock ( _namingGate )
		{
			(string Pak, RPak.Asset Asset)[] added, unnamed;
			lock ( _indexGate )
			{
				added = _unnamedModels.ToArray();
				unnamed = added.Where( e => !_namedModels.Contains( e.Asset.Guid ) ).ToArray();
			}
			using var measure = LoadStats.Measure( "name models (wall)" );
			Sandbox.Utility.Parallel.For( 0, unnamed.Length, i =>
			{
				try { GetModelName( GetPak( unnamed[i].Pak ), unnamed[i].Asset ); }
				catch ( Exception e ) when ( e.IsUnreadable() )
				{
					// Unreadable: don't try it again on every lookup.
					lock ( _indexGate ) _namedModels.Add( unnamed[i].Asset.Guid );
				}
			} );
			lock ( _indexGate )
				_unnamedModels.RemoveRange( 0, Math.Min( added.Length, _unnamedModels.Count ) );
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
			catch ( Exception e ) when ( e.IsUnreadable() )
			{
				Log.Warning( $"{name}: {e.Message}" );
				return null;
			}
		} );
	}
}
