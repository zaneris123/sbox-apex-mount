using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists what things in the game are made of (<see cref="SurfaceProperties"/>) as s&amp;box surfaces,
/// <c>surfaces/&lt;name&gt;.surface</c>. The collision of maps and props refers to them, so a trace says what it hit.
/// </summary>
internal static class SurfaceRegistration
{
	public static string PathOf( string name ) => $"surfaces/{name}.surface";

	public static void Register( GameMount mount, MountContext context )
	{
		var surfaces = mount.ReadSurfaceProperties();
		foreach ( var surface in surfaces )
			if ( surface is not null )
				context.Add( ResourceType.GameResource, PathOf( surface.Name ), new SurfaceLoader( surface, Bases( surface, surfaces ) ) );
	}

	/// <summary>A surface's own name, then what it's a kind of, what that is a kind of, and so on.</summary>
	static string[] Bases( SurfaceProperty surface, SurfaceProperty[] surfaces )
	{
		var names = new List<string>();
		while ( surface is not null && !names.Contains( surface.Name ) )
		{
			names.Add( surface.Name );
			var parent = surface.Base;
			surface = parent is null ? null : Array.Find( surfaces, s => s?.Name == parent );
		}
		return names.ToArray();
	}
}
