using System;
using System.Globalization;

namespace ApexMount;

/// <summary>Reads a map entity's keyvalues, which the map stores as text.</summary>
internal static class EntityValues
{
	/// <summary>The entity's class ("prop_door"); empty when it has none.</summary>
	public static string GetClass( this IReadOnlyDictionary<string, string> entity ) => entity.GetValueOrDefault( "classname" ) ?? "";

	/// <summary>What to call the entity's object: its targetname, else its script name, else its class.</summary>
	public static string GetDisplayName( this IReadOnlyDictionary<string, string> entity ) =>
		entity.GetValueOrDefault( "targetname" ) ?? entity.GetValueOrDefault( "script_name" ) ?? entity.GetClass();

	/// <summary>Whether it's its kind's master entity (spawnflag 1), such as the map's own fog rather than a spot's.</summary>
	public static bool IsMaster( this IReadOnlyDictionary<string, string> entity ) => ((int)entity.GetNumber( "spawnflags" ) & 1) != 0;

	public static float GetNumber( this IReadOnlyDictionary<string, string> entity, string key, float fallback = 0 ) =>
		TryParse( entity.GetValueOrDefault( key ), out var value ) ? value : fallback;

	/// <summary>A number in stops, which some maps write with their unit ("-.5ev"). 0 when there is none.</summary>
	public static float GetStops( this IReadOnlyDictionary<string, string> entity, string key )
	{
		var text = (entity.GetValueOrDefault( key ) ?? "").Trim();
		if ( text.EndsWith( "ev", StringComparison.OrdinalIgnoreCase ) )
			text = text[..^2];
		return TryParse( text, out var value ) ? value : 0;
	}

	/// <summary>An "x y z" value; what's missing is 0.</summary>
	public static Vector3 GetVector( this IReadOnlyDictionary<string, string> entity, string key )
	{
		var parts = Split( entity.GetValueOrDefault( key ) );
		return new Vector3( Part( parts, 0 ), Part( parts, 1 ), Part( parts, 2 ) );
	}

	/// <summary>The entity's "angles" (pitch, yaw, roll).</summary>
	public static Angles GetAngles( this IReadOnlyDictionary<string, string> entity )
	{
		var angles = entity.GetVector( "angles" );
		return new Angles( angles.x, angles.y, angles.z );
	}

	/// <summary>A light's "r g b brightness" made linear as Source does (as RespawnMapLoader.ParseColor).</summary>
	public static Color GetColor( this IReadOnlyDictionary<string, string> entity, string key, float scale )
	{
		static float Linear( float v ) => MathF.Pow( Math.Clamp( v, 0, 255 ) / 255f, 2.2f );
		var parts = Split( entity.GetValueOrDefault( key ) );
		var brightness = parts.Length > 3 && TryParse( parts[3], out var b ) ? b / 255f : 1f;
		var k = brightness * scale;
		return new Color( Linear( Part( parts, 0 ) ) * k, Linear( Part( parts, 1 ) ) * k, Linear( Part( parts, 2 ) ) * k, 1 );
	}

	static string[] Split( string text ) => (text ?? "").Split( ' ', StringSplitOptions.RemoveEmptyEntries );

	static float Part( string[] parts, int index ) => index < parts.Length && TryParse( parts[index], out var value ) ? value : 0;

	static bool TryParse( string text, out float value ) => float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out value );
}
