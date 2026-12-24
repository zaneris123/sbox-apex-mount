using System;
using System.Diagnostics;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists the game's particle effects as prefabs, <c>particles/&lt;group&gt;/&lt;name&gt;.prefab</c>, the group being the name's first part
/// after the usual "p_" ("particles/wpn/p_wpn_...prefab"). Only those that no other one starts are listed: three quarters
/// are parts of others, which would bury the rest. They load by name all the same (<see cref="EffectFolder"/>).
/// </summary>
internal static class EffectRegistration
{
	/// <summary>What the last <see cref="Register"/> did, for the mount's log line.</summary>
	public static string LastReport { get; private set; } = "";

	/// <summary>Raise when what's kept in the name cache changes.</summary>
	const int CacheVersion = 1;
	const string CacheKey = "apex_mount.effect_names";

	/// <summary>Groups with fewer effects than this are listed as <see cref="SmallGroups"/>.</summary>
	const int MinGroupSize = 10;
	const string SmallGroups = "misc";
	const string CommonPrefix = "p_";

	static readonly uint Efct = RPak.FourCC( "efct" );

	/// <summary>The paks whose effects are listed. The maps' own are found once their paks are open.</summary>
	static readonly string[] ListedPaks = ["common.rpak", "common_mp.rpak"];

	public static void Register( GameMount mount, MountContext context )
	{
		var timer = Stopwatch.StartNew();
		context.Add( ResourceType.None, EffectFolder.Path, new EffectFolder { Flags = ResourceFlags.DeveloperOnly } );

		var names = new List<string>();
		var cached = LoadCache();
		var keep = new Dictionary<string, (long Size, string[] Names)>( StringComparer.OrdinalIgnoreCase );
		var read = 0;
		foreach ( var pak in ListedPaks.Where( p => mount.BasePaks.Contains( p, StringComparer.OrdinalIgnoreCase ) ) )
		{
			var size = mount.PakCacheSize( pak );
			if ( !cached.TryGetValue( pak, out var entry ) || entry.Size != size || size < 0 )
			{
				try { entry = (size, ReadNames( mount.GetPak( pak ) )); }
				catch ( Exception e ) when ( e.IsUnreadable() )
				{
					context.AddError( $"{pak}: effects were not registered: {e.Message}" );
					continue;
				}
				read++;
			}
			keep[pak] = entry;
			names.AddRange( entry.Names );
		}
		if ( read > 0 )
			SaveCache( keep );

		foreach ( var group in names.Distinct().GroupBy( Group ).GroupBy( g => g.Count() < MinGroupSize ? SmallGroups : g.Key, g => g ) )
			foreach ( var name in group.SelectMany( g => g ) )
				context.Add( ResourceType.PrefabFile, $"{EffectFolder.Path}/{group.Key}/{name}.prefab", new EffectLoader( name ) );
		LastReport = $"{names.Count} effects in {timer.ElapsedMilliseconds} ms ({read} paks read)";
	}

	static string Group( string name )
	{
		var start = name.StartsWith( CommonPrefix ) ? CommonPrefix.Length : 0;
		var end = name.IndexOf( '_', start );
		return end > start ? name[start..end] : name[start..];
	}

	/// <summary>The names, in lower case, of a pak's effects that none of its others start.</summary>
	static string[] ReadNames( RPak pak )
	{
		var effects = pak.Assets.Where( a => a.Type == Efct && EffectAsset.CanRead( a ) ).ToArray();
		var found = new (string Name, ulong[] Children)[effects.Length];
		pak.ForEachByBlock( effects.Length, i => effects[i].Data, ( count, body ) => Sandbox.Utility.Parallel.For( 0, count, body ), i =>
		{
			try { found[i] = EffectAsset.ReadName( pak, effects[i] ); }
			catch ( Exception e ) when ( e.IsUnreadable() ) { }
		} );
		var started = found.SelectMany( f => f.Children ?? [] ).ToHashSet();
		return found.Where( ( f, i ) => !string.IsNullOrEmpty( f.Name ) && !started.Contains( effects[i].Guid ) ).Select( f => f.Name.ToLowerInvariant() ).Order( StringComparer.Ordinal ).ToArray();
	}

	static Dictionary<string, (long Size, string[] Names)> LoadCache()
	{
		var paks = new Dictionary<string, (long, string[])>( StringComparer.OrdinalIgnoreCase );
		try
		{
			if ( Sandbox.FileSystem.Cache is not { } cache || !cache.TryGet( CacheKey, out var data ) )
				return paks;
			// The version, then a line of the pak's name and size before its effects' names.
			var lines = System.Text.Encoding.UTF8.GetString( data ).Split( '\n' );
			if ( lines[0] != $"{CacheVersion}" )
				return paks;
			for ( var i = 1; i < lines.Length; )
			{
				var parts = lines[i++].Split( '|' );
				var count = int.Parse( parts[2] );
				paks[parts[0]] = (long.Parse( parts[1] ), lines[i..(i + count)]);
				i += count;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the effect name cache was not read: {e.Message}" );
			paks.Clear();
		}
		return paks;
	}

	static void SaveCache( Dictionary<string, (long Size, string[] Names)> paks )
	{
		try
		{
			var lines = paks.SelectMany( p => p.Value.Names.Prepend( $"{p.Key}|{p.Value.Size}|{p.Value.Names.Length}" ) ).Prepend( $"{CacheVersion}" );
			Sandbox.FileSystem.Cache?.Set( CacheKey, System.Text.Encoding.UTF8.GetBytes( string.Join( '\n', lines ) ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Apex: the effect name cache was not written: {e.Message}" );
		}
	}
}

/// <summary>
/// Finds what effects need at paths that aren't listed: <c>particles/&lt;name&gt;.prefab</c> is any effect there is, in whatever folder
/// it's asked for, and <c>particles/sprites/&lt;material GUID&gt;.vtex</c> the picture of a particle material.
/// </summary>
internal sealed class EffectFolder : ResourceLoader<GameMount>
{
	public new const string Path = "particles";
	const string Sprites = "sprites/";
	const string FirstLayer = "_first";

	/// <summary>The mount-relative path any effect loads from.</summary>
	public static string PrefabPath( string effect ) => $"{Path}/{effect}.prefab";

	/// <summary>Whether there is an effect of that name in the paks known so far (those of maps are once the map has been opened).</summary>
	public static bool Exists( GameMount mount, string effect ) =>
		mount.TryFindAsset( EffectAsset.GuidFromName( effect ), out _, out var asset ) && EffectAsset.CanRead( asset );

	/// <summary>The mount-relative path of a particle material's picture (<see cref="EffectSpriteLoader"/>).</summary>
	public static string SpritePath( ulong material, bool firstLayerOnly ) => $"{Path}/{Sprites}{material:x16}{(firstLayerOnly ? FirstLayer : "")}.vtex";

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.PrefabFile;
		if ( name.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) )
		{
			var effect = name[(name.LastIndexOf( '/' ) + 1)..^".prefab".Length];
			return Exists( Host, effect ) ? new EffectLoader( effect ) : null;
		}

		type = ResourceType.Texture;
		if ( !name.StartsWith( Sprites, StringComparison.OrdinalIgnoreCase ) || !name.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) )
			return null;
		var guid = name[Sprites.Length..^".vtex".Length];
		var firstLayerOnly = guid.EndsWith( FirstLayer, StringComparison.OrdinalIgnoreCase );
		if ( firstLayerOnly )
			guid = guid[..^FirstLayer.Length];
		return ulong.TryParse( guid, System.Globalization.NumberStyles.HexNumber, null, out var material ) ? new EffectSpriteLoader( material, firstLayerOnly ) : null;
	}
}
