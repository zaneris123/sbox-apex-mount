using System;
using System.Collections.Concurrent;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The mount's paks and starpaks: which file each is read from (its newest patch), opening them, and the index that finds an
/// asset by GUID in whichever pak holds it.
/// </summary>
partial class GameMount
{
	/// <summary>The file each patched pak is read from, by base pak name ("common.rpak" to "common(01).rpak").</summary>
	readonly Dictionary<string, string> _patchFiles = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Opened paks by name, each opened on first use and kept until shutdown.</summary>
	readonly ConcurrentDictionary<string, Lazy<PakFile>> _paks = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Opened starpaks by path, each opened on first use and kept until shutdown. Null when missing.</summary>
	readonly ConcurrentDictionary<string, Lazy<StarPak>> _starPaks = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Every asset of every indexed pak by GUID, the first pak indexed winning. Guarded by <see cref="_indexGate"/>.</summary>
	readonly Dictionary<ulong, (string Pak, RPak.Asset Asset)> _guidIndex = [];
	readonly HashSet<string> _indexedPaks = new( StringComparer.OrdinalIgnoreCase );

	readonly object _indexGate = new();
	readonly object _indexBuildGate = new();
	volatile bool _indexBuilt;

	/// <summary>A base pak's file size in bytes, or -1 when it can't be read.</summary>
	internal long PakFileSize( string pakName )
	{
		try { return _fileSystem?.FileSize( $"{PakDirectory}/{pakName}" ) ?? -1; }
		catch ( Exception e ) when ( e is IOException or InvalidOperationException ) { return -1; }
	}

	/// <summary>Whether a pak is one of <see cref="TexturePaks"/> or <see cref="IndexPaks"/>.</summary>
	internal static bool IsIndexedOnPurpose( string pakName ) =>
		TexturePaks.Concat( IndexPaks ).Contains( pakName, StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Closes a pak opened only to read its asset table at registration. Its assets stay in the GUID index, and
	/// <see cref="GetPak"/> reopens it when one of them is loaded. Only call this while nothing else reads the pak.
	/// </summary>
	internal void ReleasePak( string name )
	{
		if ( _paks.TryRemove( name, out var lazy ) && lazy.IsValueCreated )
			lazy.Value.Dispose();
	}

	/// <summary>
	/// Reads something from a pak at registration without keeping it open or indexing its assets, unless it's one that is
	/// anyway: with every pak indexed, one of a map could hide the shared asset.
	/// </summary>
	internal T ReadPakOnce<T>( string name, Func<RPak, T> read )
	{
		if ( IsIndexedOnPurpose( name ) )
			return read( GetPak( name ) );
		using var file = new PakFile( _fileSystem, PakDirectory, PakFileName( name ) );
		return read( file.Pak );
	}

	/// <summary>The pak that holds each interface image, by GUID (<see cref="UiImageRegistration"/>).</summary>
	Dictionary<ulong, string> _uiImages = [];

	internal void SetUiImages( Dictionary<ulong, string> paks ) => _uiImages = paks;

	/// <summary>The pak that holds an interface image, or null when there is no such image.</summary>
	internal string FindUiImage( ulong guid ) => _uiImages.GetValueOrDefault( guid );

	/// <summary>
	/// Finds an asset of any type by GUID in the indexed paks: <see cref="TexturePaks"/>, <see cref="IndexPaks"/>
	/// and every pak opened so far (map paks once a map has opened them).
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
			foreach ( var pakName in TexturePaks.Concat( IndexPaks ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray() )
			{
				if ( !_basePaks.Contains( pakName, StringComparer.OrdinalIgnoreCase ) )
					continue;
				try
				{
					GetPak( pakName );
				}
				catch ( Exception e ) when ( e.IsUnreadable() )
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
				if ( _guidIndex.TryAdd( asset.Guid, (name, asset) ) && asset.Type == Mdl )
					_unnamedModels.Add( (name, asset) );
		}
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
			catch ( Exception e ) when ( e.IsUnreadable() )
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
}
