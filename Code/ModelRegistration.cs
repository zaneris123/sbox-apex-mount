using System;
using System.Diagnostics;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Registers the models of the base paks for the asset browser, at <c>models/&lt;name&gt;.vmdl</c> (see
/// <see cref="GameMount.ModelPath"/>), so characters, weapons and props can be picked without loading a map. Only each pak's
/// asset table and every model's name (header +8) are read here; the geometry is decoded when a model is loaded, through
/// <see cref="ModelLoader"/> and <see cref="GameMount.GetModel(ulong)"/>.
/// <para>
/// Map paks (mp_*) are not scanned: they hold most of the game's ~36,500 model assets, mostly level geometry, and are
/// 60-160 MB each. Their models still load when a map references them.
/// </para>
/// </summary>
public static class ModelRegistration
{
	/// <summary>
	/// The paks whose models get registered: a base pak name, or a prefix ending in '*'. The defaults hold the legends
	/// (common.rpak's techart/mshop and the per-skin root_lgnd_skins_* paks), the weapons, gadgets and props of common.rpak and
	/// common_mp.rpak, and the weapon charms.
	/// </summary>
	public static List<string> CatalogPaks { get; } = ["common.rpak", "common_mp.rpak", "root_lgnd_skins_*", "charm_*"];

	/// <summary>Paks matching <see cref="CatalogPaks"/> that are skipped anyway, by suffix: the skins' shader paks hold no models.</summary>
	public static List<string> SkipPakSuffixes { get; } = ["_shdrs.rpak"];

	/// <summary>
	/// Model folders not registered, as prefixes of the name without "mdl/" (e.g. "fx/"): effects, the ~940 flat holo
	/// sprays and the loading-screen stand-ins, which would bury the models people look for.
	/// </summary>
	public static List<string> ExcludeFolders { get; } = ["fx/", "props/holo_spray/", "mdl_derived/", "dev/"];

	/// <summary>Paks small enough to close after their names are read (reopened on first load): the per-skin and charm paks.</summary>
	const long KeepOpenAssetCount = 64;

	static readonly uint Mdl = RPak.FourCC( "mdl_" );

	/// <summary>Whether a base pak name matches one of <see cref="CatalogPaks"/>.</summary>
	public static bool IsCatalogPak( string pakName )
	{
		if ( pakName.Contains( '(' ) )
			return false;
		foreach ( var suffix in SkipPakSuffixes )
			if ( pakName.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
				return false;
		foreach ( var pattern in CatalogPaks )
		{
			if ( pattern.EndsWith( '*' ) ? pakName.StartsWith( pattern[..^1], StringComparison.OrdinalIgnoreCase )
				: pakName.Equals( pattern, StringComparison.OrdinalIgnoreCase ) )
				return true;
		}
		return false;
	}

	/// <summary>Whether a model's name is in one of <see cref="ExcludeFolders"/>.</summary>
	public static bool IsExcluded( string name )
	{
		var key = GameMount.ModelKey( name );
		if ( key is null )
			return false;
		foreach ( var folder in ExcludeFolders )
			if ( key.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) )
				return true;
		return false;
	}

	/// <summary>What the last <see cref="Register"/> did and how long it took, for diagnostics.</summary>
	public static string LastReport { get; private set; } = "";

	/// <summary>
	/// The key the model names read from each pak are kept under between mounts, in s&amp;box's cache key store, so only paks that
	/// changed (by file size) are read again. Reading common.rpak's names alone decodes the whole 1.6 GB pak (~8 s).
	/// </summary>
	public const string CacheKey = "apex_mount.model_names";
	const string CacheVersion = "apex-model-names v1";

	/// <summary>
	/// Registers the models of every pak in <see cref="GameMount.BasePaks"/> matching <see cref="CatalogPaks"/>, skipping
	/// paths already in <paramref name="paths"/> (the first pak with a name wins). Returns how many were registered.
	/// </summary>
	public static int Register( GameMount mount, MountContext context, HashSet<string> paths )
	{
		var total = Stopwatch.StartNew();
		var paks = mount.BasePaks.Where( IsCatalogPak ).ToArray();
		// Keyed on the pak's size and its patch's (when read patched): a new patch or toggling patches rereads its names.
		var sizes = paks.Select( mount.PakCacheSize ).ToArray();
		var cache = LoadCache();
		var found = new (ulong Guid, string Name)[paks.Length][];
		var errors = new string[paks.Length];
		var fromCache = new bool[paks.Length];
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( cache.TryGetValue( paks[i], out var entry ) && entry.Size == sizes[i] )
			{
				found[i] = entry.Models;
				fromCache[i] = true;
			}
		}
		var cacheMs = total.ElapsedMilliseconds;

		// Paks not in the cache. Big ones (common.rpak) read their names in parallel themselves; the many small ones are
		// read a pak per worker.
		var big = new List<int>();
		var small = new List<int>();
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( !fromCache[i] )
				(paks[i].StartsWith( "common", StringComparison.OrdinalIgnoreCase ) ? big : small).Add( i );
		}
		var readTimer = Stopwatch.StartNew();
		foreach ( var i in big )
			found[i] = ReadPak( mount, paks[i], parallel: true, out errors[i] );
		Sandbox.Utility.Parallel.For( 0, small.Count, j =>
		{
			var i = small[j];
			found[i] = ReadPak( mount, paks[i], parallel: false, out errors[i] );
		} );
		var readMs = readTimer.ElapsedMilliseconds;

		var models = 0;
		var excluded = 0;
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( errors[i] is not null )
				context.AddError( $"{paks[i]}: models were not registered: {errors[i]}" );
			if ( found[i] is null )
				continue;
			// Names are only remembered for lookups by name (maps) when the pak is indexed, so its GUIDs resolve.
			var indexed = !fromCache[i] || GameMount.IsIndexedOnPurpose( paks[i] );
			var folder = GameMount.PakFolder( paks[i] );
			foreach ( var (guid, name) in found[i] )
			{
				if ( fromCache[i] && indexed )
					mount.RememberModelName( guid, name );
				if ( IsExcluded( name ) )
				{
					excluded++;
					continue;
				}
				var path = GameMount.ModelPath( folder, guid, name );
				if ( !paths.Add( path ) )
					continue;
				context.Add( ResourceType.Model, path, new CatalogModelLoader( paks[i], guid ) );
				models++;
			}
		}

		if ( big.Count + small.Count > 0 )
		{
			for ( var i = 0; i < paks.Length; i++ )
			{
				if ( found[i] is not null )
					cache[paks[i]] = (sizes[i], found[i]);
			}
			SaveCache( cache );
		}

		LastReport = $"{models} models from {paks.Length} paks ({excluded} excluded) in {total.ElapsedMilliseconds} ms: "
			+ $"{paks.Length - big.Count - small.Count} paks from the name cache ({cacheMs} ms), {big.Count + small.Count} read ({readMs} ms)";
		return models;
	}

	/// <summary>
	/// A registered base pak model. As <see cref="ModelLoader"/>, but it opens (and so indexes) the model's pak first: the
	/// small paks are closed after registration, or never opened when their names came from the cache.
	/// </summary>
	sealed class CatalogModelLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
	{
		protected override object Load()
		{
			Host.GetPak( pakName );
			return Host.GetModel( guid ) ?? throw new InvalidDataException( $"Model {guid:X16} in {pakName} could not be loaded." );
		}
	}

	/// <summary>The cached names: pak name to its file size and its models' GUIDs and names.</summary>
	static Dictionary<string, (long Size, (ulong, string)[] Models)> LoadCache()
	{
		var cache = new Dictionary<string, (long, (ulong, string)[])>( StringComparer.OrdinalIgnoreCase );
		try
		{
			var fs = Sandbox.FileSystem.Cache;
			if ( fs is null || !fs.TryGet( CacheKey, out var data ) || data is null )
				return cache;
			var lines = System.Text.Encoding.UTF8.GetString( data ).Split( '\n' );
			if ( lines.Length == 0 || lines[0].Trim() != CacheVersion )
				return cache;
			string pak = null;
			long size = 0;
			var models = new List<(ulong, string)>();
			void Flush()
			{
				if ( pak is not null )
					cache[pak] = (size, models.ToArray());
				models.Clear();
			}
			foreach ( var raw in lines.Skip( 1 ) )
			{
				var line = raw.TrimEnd( '\r' );
				if ( line.Length == 0 )
					continue;
				var parts = line.Split( '\t' );
				if ( parts.Length != 3 )
					continue;
				if ( parts[0] == "pak" )
				{
					Flush();
					pak = parts[1];
					size = long.Parse( parts[2] );
				}
				else if ( pak is not null )
				{
					models.Add( (ulong.Parse( parts[1], System.Globalization.NumberStyles.HexNumber ), parts[2].Length == 0 ? null : parts[2]) );
				}
			}
			Flush();
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the model name cache was not read: {e.Message}" );
			cache.Clear();
		}
		return cache;
	}

	static void SaveCache( Dictionary<string, (long Size, (ulong, string)[] Models)> cache )
	{
		try
		{
			var fs = Sandbox.FileSystem.Cache;
			if ( fs is null )
				return;
			var text = new System.Text.StringBuilder();
			text.Append( CacheVersion ).Append( '\n' );
			foreach ( var (pak, (size, models)) in cache.OrderBy( c => c.Key, StringComparer.OrdinalIgnoreCase ) )
			{
				text.Append( "pak\t" ).Append( pak ).Append( '\t' ).Append( size ).Append( '\n' );
				foreach ( var (guid, name) in models )
					text.Append( "m\t" ).Append( guid.ToString( "x16" ) ).Append( '\t' ).Append( name ).Append( '\n' );
			}
			fs.Set( CacheKey, System.Text.Encoding.UTF8.GetBytes( text.ToString() ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the model name cache was not written: {e.Message}" );
		}
	}

	/// <summary>The model assets of a pak with their names, or null (and an error) when the pak can't be read.</summary>
	static (ulong, string)[] ReadPak( GameMount mount, string pakName, bool parallel, out string error )
	{
		error = null;
		try
		{
			var pak = mount.GetPak( pakName );
			var assets = pak.Assets.Where( a => a.Type == Mdl && a.HeaderSize >= 0x10 && a.Header.IsValid ).ToArray();
			var names = ReadNames( pak, assets, parallel );
			var result = new (ulong, string)[assets.Length];
			for ( var i = 0; i < assets.Length; i++ )
			{
				mount.RememberModelName( assets[i].Guid, names[i] );
				result[i] = (assets[i].Guid, names[i]);
			}
			// A small pak's handle isn't kept: thousands of them would stay open. Its assets stay indexed by GUID.
			if ( pak.Assets.Length <= KeepOpenAssetCount && !GameMount.IsIndexedOnPurpose( pakName ) )
				mount.ReleasePak( pakName );
			return result;
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
		{
			error = e.Message;
			return null;
		}
	}

	/// <summary>
	/// The names of model assets, as <see cref="ModelSource.ReadName"/> reads them, but grouped by the 16 MiB Oodle block
	/// each read falls in: first the header pointers, then the strings. common.rpak's model headers are spread over all its
	/// ~96 blocks (1.6 GB decompressed), so reading them in asset order decodes blocks many times over (~22 s); a block
	/// per worker decodes each about once, in parallel.
	/// </summary>
	static string[] ReadNames( RPak pak, RPak.Asset[] assets, bool parallel )
	{
		var names = new string[assets.Length];
		var pointers = new RPak.PagePtr[assets.Length];
		var pageStarts = PageStarts( pak );

		ForBlocks( assets.Length, i => assets[i].Header, pageStarts, parallel, k =>
		{
			try { pointers[k] = pak.ReadPointer( assets[k].Header, 8 ); }
			catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException ) { pointers[k] = new RPak.PagePtr( -1, -1 ); }
		} );

		ForBlocks( assets.Length, i => pointers[i], pageStarts, parallel, k =>
		{
			try
			{
				var name = pak.ReadString( pointers[k], 512 );
				names[k] = string.IsNullOrWhiteSpace( name ) ? null : name.Replace( '\\', '/' );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException ) { }
		} );
		return names;
	}

	/// <summary>Each page's absolute position in the decompressed pak: the pages fill it up to <see cref="RPak.DecompressedSize"/>.</summary>
	static long[] PageStarts( RPak pak )
	{
		var starts = new long[pak.PageCount];
		var end = pak.DecompressedSize;
		for ( var i = starts.Length - 1; i >= 0; i-- )
		{
			end -= pak.PageSize( i );
			starts[i] = end;
		}
		return starts;
	}

	/// <summary>Oodle paks decompress in 16 MiB blocks after the 0x80 byte header (see OodleBlockReader).</summary>
	const long BlockSize = 0x1000000;

	/// <summary>
	/// Runs <paramref name="body"/> for every index with a valid pointer, grouped by Oodle block: the groups in parallel,
	/// each group's reads in page order.
	/// </summary>
	static void ForBlocks( int count, Func<int, RPak.PagePtr> pointer, long[] pageStarts, bool parallel, Action<int> body )
	{
		var groups = Enumerable.Range( 0, count )
			.Where( i => pointer( i ) is { IsValid: true } p && p.Index < pageStarts.Length )
			.Select( i => (Index: i, Position: pageStarts[pointer( i ).Index] + pointer( i ).Offset) )
			.GroupBy( x => (x.Position - RPak.HeaderSize) / BlockSize )
			.Select( g => g.OrderBy( x => x.Position ).Select( x => x.Index ).ToArray() )
			.ToArray();
		if ( !parallel || groups.Length < 2 )
		{
			foreach ( var group in groups )
				foreach ( var i in group )
					body( i );
			return;
		}
		Sandbox.Utility.Parallel.For( 0, groups.Length, g =>
		{
			foreach ( var i in groups[g] )
				body( i );
		} );
	}
}
