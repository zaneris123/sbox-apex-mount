using System;
using System.Diagnostics;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists the materials ("matl") and textures ("txtr") of the base paks for the asset browser: those of
/// <see cref="ModelRegistration.CatalogPaks"/> (common.rpak, common_mp.rpak, the legend skin and charm paks) and of
/// <see cref="GameMount.TexturePaks"/>. Materials are at <c>materials/&lt;name&gt;.vmat</c> from their asset names; textures,
/// whose names are stripped from the paks, are named after the first listed material that uses them (see
/// <see cref="MaterialCatalog"/>). Each loader holds only a pak name and GUID: nothing is read or built until it's loaded,
/// and then through <see cref="GameMount.GetMaterial"/> and <see cref="GameMount.GetTexture"/>, the same cache models and
/// maps use (by GUID), so a material has one instance and one name whichever way it's reached.
/// <para>
/// Map paks (mp_*) aren't listed, as their models aren't. Their materials still load by GUID when a map uses them, named
/// <see cref="GameMount.MaterialPath"/>.
/// </para>
/// </summary>
public static class MaterialRegistration
{
	/// <summary>The key the catalog is kept under between mounts, in s&amp;box's cache key store, per pak by file size.</summary>
	public const string CacheKey = "apex_mount.material_catalog";

	/// <summary>What the last <see cref="Register"/> did and how long it took, for diagnostics.</summary>
	public static string LastReport { get; private set; } = "";

	/// <summary>The paks listed, in the order they claim GUIDs and paths: common.rpak and common_mp.rpak first.</summary>
	public static string[] ListedPaks( GameMount mount )
	{
		var first = new[] { "common.rpak", "common_mp.rpak" }.Concat( GameMount.TexturePaks );
		var all = mount.BasePaks.Where( p => ModelRegistration.IsCatalogPak( p ) || GameMount.TexturePaks.Contains( p, StringComparer.OrdinalIgnoreCase ) ).ToArray();
		var head = first.Where( p => all.Contains( p, StringComparer.OrdinalIgnoreCase ) ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		return head.Concat( all.Where( p => !head.Contains( p, StringComparer.OrdinalIgnoreCase ) ) ).ToArray();
	}

	public static void Register( GameMount mount, MountContext context )
	{
		var total = Stopwatch.StartNew();
		var paks = ListedPaks( mount );
		var sizes = paks.Select( mount.PakCacheSize ).ToArray();
		var cache = LoadCache();
		var found = new MaterialCatalog.PakEntries[paks.Length];
		var errors = new string[paks.Length];
		var read = new List<int>();
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( cache.TryGetValue( paks[i], out var entry ) && entry.Size == sizes[i] && sizes[i] >= 0 )
				found[i] = entry.Entries;
			else
				read.Add( i );
		}
		var cacheMs = total.ElapsedMilliseconds;

		// Paks not in the cache: the big common paks read by block in parallel, the many small ones a pak per worker.
		var readTimer = Stopwatch.StartNew();
		var big = read.Where( i => paks[i].StartsWith( "common", StringComparison.OrdinalIgnoreCase ) ).ToArray();
		var small = read.Where( i => !big.Contains( i ) ).ToArray();
		foreach ( var i in big )
			found[i] = ReadPak( mount, paks[i], parallel: true, out errors[i] );
		Sandbox.Utility.Parallel.For( 0, small.Length, j =>
		{
			var i = small[j];
			found[i] = ReadPak( mount, paks[i], parallel: false, out errors[i] );
		} );
		var readMs = readTimer.ElapsedMilliseconds;

		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( errors[i] is not null )
				context.AddError( $"{paks[i]}: materials and textures were not registered: {errors[i]}" );
		}

		if ( read.Count > 0 )
		{
			var keep = new Dictionary<string, (long, MaterialCatalog.PakEntries)>( StringComparer.OrdinalIgnoreCase );
			for ( var i = 0; i < paks.Length; i++ )
			{
				if ( found[i] is not null && sizes[i] >= 0 )
					keep[paks[i]] = (sizes[i], found[i]);
			}
			SaveCache( keep );
		}

		var pathTimer = Stopwatch.StartNew();
		var (materials, textures, effects, unloadable) = MaterialCatalog.MakePaths(
			Enumerable.Range( 0, paks.Length ).Where( i => found[i] is not null ).Select( i => (paks[i], found[i]) ) );
		var materialPaths = new Dictionary<ulong, string>( materials.Count );
		foreach ( var m in materials )
		{
			context.Add( ResourceType.Material, m.Path, new MaterialLoader( m.Pak, m.Guid ) );
			materialPaths[m.Guid] = m.Path;
		}
		var texturePaths = new Dictionary<ulong, string>( textures.Count );
		foreach ( var t in textures )
		{
			context.Add( ResourceType.Texture, t.Path, new TextureLoader( t.Pak, t.Guid ) );
			texturePaths[t.Guid] = t.Path;
		}
		mount.SetListedPaths( materialPaths, texturePaths );
		var pathMs = pathTimer.ElapsedMilliseconds;

		if ( materials.Count == 0 )
			context.AddError( "No Apex Legends materials were found." );

		LastReport = $"{materials.Count} materials ({effects} unlit effects) and {textures.Count} textures ({unloadable} in unsupported formats left out) "
			+ $"from {paks.Length} paks in {total.ElapsedMilliseconds} ms: {paks.Length - read.Count} from the catalog cache ({cacheMs} ms), "
			+ $"{read.Count} read ({readMs} ms), paths and registration {pathMs} ms";
	}

	/// <summary>A pak's catalog entries, or null (and an error) when it can't be read. Paks opened only for this are closed after.</summary>
	static MaterialCatalog.PakEntries ReadPak( GameMount mount, string pakName, bool parallel, out string error )
	{
		error = null;
		try
		{
			var pak = mount.GetPak( pakName );
			var entries = MaterialCatalog.Read( pak, parallel ? ( count, body ) => Sandbox.Utility.Parallel.For( 0, count, body ) : null );
			// Its handle isn't kept (there are ~1,700 such paks); its assets stay indexed by GUID, and a loader reopens it.
			if ( !GameMount.IsIndexedOnPurpose( pakName ) )
				mount.ReleasePak( pakName );
			return entries;
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
		{
			error = e.Message;
			return null;
		}
	}

	static Dictionary<string, (long Size, MaterialCatalog.PakEntries Entries)> LoadCache()
	{
		try
		{
			var fs = Sandbox.FileSystem.Cache;
			if ( fs is not null && fs.TryGet( CacheKey, out var data ) )
				return MaterialCatalog.Deserialize( data );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the material catalog cache was not read: {e.Message}" );
		}
		return new Dictionary<string, (long, MaterialCatalog.PakEntries)>( StringComparer.OrdinalIgnoreCase );
	}

	static void SaveCache( Dictionary<string, (long Size, MaterialCatalog.PakEntries Entries)> paks )
	{
		try
		{
			Sandbox.FileSystem.Cache?.Set( CacheKey, MaterialCatalog.Serialize( paks ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the material catalog cache was not written: {e.Message}" );
		}
	}
}
