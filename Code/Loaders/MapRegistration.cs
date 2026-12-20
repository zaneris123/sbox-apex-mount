using System;

namespace ApexMount;

/// <summary>
/// Registers every map as a scene at <c>maps/&lt;map&gt;</c>, which the engine serves as
/// <c>mount://apex/maps/&lt;map&gt;.scene</c>, as the Doom mount does (Titanfall 2's are its <c>maps/&lt;map&gt;.bsp</c> files).
/// A map is a base pak named <c>mp_*.rpak</c> with no <c>_client_perm</c>/<c>_client_temp</c>/<c>_loadscreen</c> suffix.
/// The paks are 60-160 MB, so none is opened here: <see cref="MapLoader"/> opens its pak and finds the rmap when the
/// map is loaded.
/// </summary>
public static class MapRegistration
{
	/// <summary>Suffixes of the paks that go with a map's pak but hold no rmap.</summary>
	static readonly string[] CompanionSuffixes = ["_client_perm", "_client_temp", "_loadscreen"];

	/// <summary>The mount-relative path a map is registered at (without the engine's ".scene").</summary>
	public static string MapPath( string mapName ) => $"maps/{mapName.ToLowerInvariant()}";

	/// <summary>The map's name ("mp_rr_olympus_mu3") if a base pak name is a map's pak, else null.</summary>
	public static string MapName( string pakName )
	{
		if ( !pakName.StartsWith( "mp_", StringComparison.OrdinalIgnoreCase ) || !pakName.EndsWith( ".rpak", StringComparison.OrdinalIgnoreCase )
			|| pakName.Contains( '(' ) )
			return null;
		var name = Path.GetFileNameWithoutExtension( pakName );
		foreach ( var suffix in CompanionSuffixes )
		{
			if ( name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
				return null;
		}
		return name.ToLowerInvariant();
	}

	/// <summary>
	/// Adds a scene for every map pak in <see cref="GameMount.BasePaks"/>, which must already be filled. Returns how many.
	/// </summary>
	public static int Register( GameMount mount, MountContext context )
	{
		var registered = 0;
		var maps = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase ); // map name -> pak
		foreach ( var pakName in mount.BasePaks )
		{
			if ( MapName( pakName ) is not { } mapName || !maps.TryAdd( mapName, pakName ) )
				continue;
			context.Add( ResourceType.Scene, MapPath( mapName ), new MapLoader( pakName ) );
			registered++;
		}
		if ( registered == 0 )
			context.AddError( "No Apex Legends maps (mp_*.rpak) were found." );

		// Apex replaces a map with its next version (mp_rr_desertlands_mu5 -> _mu6) and deletes the old one. So that
		// projects keep working across updates: a version-free name that always loads the newest installed version, and
		// the older version names, loading the installed one with a warning.
		foreach ( var family in maps.Keys.Select( Versioned ).Where( v => v is not null ).GroupBy( v => v.Value.Family, StringComparer.OrdinalIgnoreCase ) )
		{
			var newest = family.OrderByDescending( v => v.Value.Version ).First().Value;
			var pakName = maps[newest.Name];
			if ( !maps.ContainsKey( family.Key ) )
				context.Add( ResourceType.Scene, MapPath( family.Key ), new MapLoader( pakName, family.Key ) );
			for ( var version = 1; version < newest.Version; version++ )
			{
				var older = newest.WithVersion( version );
				if ( !maps.ContainsKey( older ) )
					context.Add( ResourceType.Scene, MapPath( older ), new MapLoader( pakName, older, redirect: true ) );
			}
		}
		return registered;
	}

	/// <summary>A map name with a version ("mp_rr_olympus_mu3_uh_winter"): its version-free name ("mp_rr_olympus_uh_winter").</summary>
	readonly record struct VersionedName( string Name, string Family, int Version, int Start, int Length )
	{
		public string WithVersion( int version ) => $"{Name[..Start]}_mu{version}{Name[(Start + Length)..]}";
	}

	static VersionedName? Versioned( string mapName )
	{
		var match = System.Text.RegularExpressions.Regex.Match( mapName, @"_mu(\d+)(?=_|$)" );
		if ( !match.Success || !int.TryParse( match.Groups[1].Value, out var version ) )
			return null;
		var family = mapName[..match.Index] + mapName[(match.Index + match.Length)..];
		return new VersionedName( mapName, family, version, match.Index, match.Length );
	}
}
