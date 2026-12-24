using System;
using System.Diagnostics;
using System.Globalization;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists the game's interface images (icons, badges, banners, loading screens) as textures: <c>ui/&lt;name&gt;.vtex</c>, or
/// <c>ui/unnamed/&lt;pak&gt;/&lt;GUID&gt;.vtex</c> for those that nothing in the game's paks names (see <see cref="UiImageNames"/>). They're in
/// some 1,800 paks, so every pak is looked through, once: what was found is kept until a pak changes. Any image also loads by
/// its GUID or its name, listed or not (<see cref="UiImageFolder"/>).
/// </summary>
internal static class UiImageRegistration
{
	/// <summary>What the last <see cref="Register"/> did, for the mount's log line.</summary>
	public static string LastReport { get; private set; } = "";

	/// <summary>Raise when what's kept in the cache changes.</summary>
	const int CacheVersion = 1;
	const string CacheKey = "apex_mount.ui_images";
	const string Unnamed = "unnamed";

	/// <summary>A pak's images, with their names where known, and whether it may name images.</summary>
	sealed record PakImages( long Size, bool MayHaveNames, (ulong Guid, string Name)[] Images );

	public static void Register( GameMount mount, MountContext context )
	{
		var timer = Stopwatch.StartNew();
		context.Add( ResourceType.None, UiImageFolder.Path, new UiImageFolder { Flags = ResourceFlags.DeveloperOnly } );

		var paks = mount.BasePaks.ToArray();
		var sizes = paks.Select( mount.PakCacheSize ).ToArray();
		var cache = LoadCache();
		var found = new PakImages[paks.Length];
		var errors = new string[paks.Length];
		var read = new List<int>();
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( cache.TryGetValue( paks[i], out var entry ) && entry.Size == sizes[i] && sizes[i] >= 0 )
				found[i] = entry;
			else
				read.Add( i );
		}

		PakScan.Read( paks, read, found, errors, ( name, _ ) => mount.ReadPakOnce( name, pak =>
			new PakImages( mount.PakCacheSize( name ), UiImageNames.MayHaveNames( pak ), pak.Assets.Where( UiImageAsset.CanRead ).Select( a => (a.Guid, (string)null) ).ToArray() ) ) );
		for ( var i = 0; i < paks.Length; i++ )
		{
			if ( errors[i] is not null )
				context.AddError( $"{paks[i]}: interface images were not registered: {errors[i]}" );
		}
		if ( read.Count > 0 )
		{
			// A pak may name the images of any other.
			FindNames( mount, paks, found );
			SaveCache( paks, found );
		}

		var images = new Dictionary<ulong, string>();
		var named = 0;
		for ( var i = 0; i < paks.Length; i++ )
		{
			foreach ( var (guid, name) in found[i]?.Images ?? [] )
			{
				if ( !images.TryAdd( guid, paks[i] ) )
					continue;
				if ( name is not null )
					named++;
				var path = name ?? $"{Unnamed}/{GameMount.PakFolder( paks[i] )}/{guid:x16}";
				context.Add( ResourceType.Texture, $"{UiImageFolder.Path}/{path}.vtex", new UiImageLoader( paks[i], guid ) );
			}
		}
		mount.SetUiImages( images );
		LastReport = $"{images.Count} interface images ({named} named) in {timer.ElapsedMilliseconds} ms ({read.Count} paks read)";
	}

	static void FindNames( GameMount mount, string[] paks, PakImages[] found )
	{
		var images = found.Where( f => f is not null ).SelectMany( f => f.Images ).Select( i => i.Guid ).ToHashSet();
		var names = new Dictionary<ulong, string>();
		for ( var i = 0; i < paks.Length && images.Count > 0; i++ )
		{
			if ( found[i] is not { MayHaveNames: true } )
				continue;
			try
			{
				var more = mount.ReadPakOnce( paks[i], pak => UiImageNames.Find( pak, images, ( count, body ) => Sandbox.Utility.Parallel.For( 0, count, body ) ) );
				foreach ( var (guid, name) in more )
					names.TryAdd( guid, name );
			}
			catch ( Exception e ) when ( e.IsUnreadable() )
			{
				Log.Warning( $"Apex: {paks[i]} was not searched for names of interface images: {e.Message}" );
			}
		}
		for ( var i = 0; i < found.Length; i++ )
			if ( found[i] is { Images.Length: > 0 } pak )
				found[i] = pak with { Images = pak.Images.Select( image => (image.Guid, names.GetValueOrDefault( image.Guid )) ).ToArray() };
	}

	static Dictionary<string, PakImages> LoadCache()
	{
		var paks = new Dictionary<string, PakImages>( StringComparer.OrdinalIgnoreCase );
		try
		{
			if ( Sandbox.FileSystem.Cache is not { } cache || !cache.TryGet( CacheKey, out var data ) || data is null )
				return paks;
			// The version, then for each pak a line of its name, size, whether it may have names and its count of images, and
			// a line for each: the GUID, then the name when known.
			var lines = System.Text.Encoding.UTF8.GetString( data ).Split( '\n' );
			if ( lines[0] != $"{CacheVersion}" )
				return paks;
			for ( var i = 1; i < lines.Length; )
			{
				var parts = lines[i++].Split( '|' );
				var images = new (ulong, string)[int.Parse( parts[3] )];
				for ( var j = 0; j < images.Length; j++ )
				{
					var line = lines[i++];
					images[j] = (ulong.Parse( line.AsSpan( 0, 16 ), NumberStyles.HexNumber ), line.Length > 16 ? line[16..] : null);
				}
				paks[parts[0]] = new PakImages( long.Parse( parts[1] ), parts[2] == "1", images );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the interface image cache was not read: {e.Message}" );
			paks.Clear();
		}
		return paks;
	}

	static void SaveCache( string[] paks, PakImages[] found )
	{
		try
		{
			var lines = Enumerable.Range( 0, paks.Length ).Where( i => found[i] is { Size: >= 0 } )
				.SelectMany( i => found[i].Images.Select( image => $"{image.Guid:x16}{image.Name}" )
					.Prepend( $"{paks[i]}|{found[i].Size}|{(found[i].MayHaveNames ? 1 : 0)}|{found[i].Images.Length}" ) )
				.Prepend( $"{CacheVersion}" );
			Sandbox.FileSystem.Cache?.Set( CacheKey, System.Text.Encoding.UTF8.GetBytes( string.Join( '\n', lines ) ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the interface image cache was not written: {e.Message}" );
		}
	}
}

/// <summary>
/// Finds interface images at paths that aren't listed: <c>ui/&lt;name&gt;.vtex</c> by the name the game's scripts use, also when it
/// wasn't found in the paks, and <c>ui/&lt;GUID&gt;.vtex</c>, in whatever folder it's asked for.
/// </summary>
internal sealed class UiImageFolder : ResourceLoader<GameMount>
{
	public new const string Path = "ui";
	const string Extension = ".vtex";

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Texture;
		if ( !name.EndsWith( Extension, StringComparison.OrdinalIgnoreCase ) )
			return null;
		name = name[..^Extension.Length];
		var guid = UiImageNames.GuidFromName( name );
		if ( Host.FindUiImage( guid ) is { } pak )
			return new UiImageLoader( pak, guid );
		return ulong.TryParse( name[(name.LastIndexOf( '/' ) + 1)..], NumberStyles.HexNumber, null, out guid ) && Host.FindUiImage( guid ) is { } holder
			? new UiImageLoader( holder, guid ) : null;
	}
}
