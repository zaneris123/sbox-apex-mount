using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>The game's surfaces by the numbers its collision data uses.</summary>
partial class GameMount
{
	SurfaceProperty[] _surfaceProperties = [];
	Surface[] _surfaces = [];

	/// <summary>Reads the game's list of surfaces, at registration. Empty when it has none.</summary>
	internal SurfaceProperty[] ReadSurfaceProperties()
	{
		if ( _basePaks.Contains( SurfaceProperties.PakName, StringComparer.OrdinalIgnoreCase ) )
			_surfaceProperties = SurfaceProperties.Read( GetPak( SurfaceProperties.PakName ) );
		_surfaces = new Surface[_surfaceProperties.Length];
		return _surfaceProperties;
	}

	/// <summary>
	/// A surface by number, or null (s&amp;box's default surface) when there's none. s&amp;box only makes them on the main thread, where
	/// <see cref="LoadSurfaces"/> does it ahead for a map.
	/// </summary>
	internal Surface GetSurface( byte id )
	{
		if ( id >= _surfaces.Length || _surfaceProperties[id] is not { } surface )
			return null;
		// They end with the game that's played: made again then.
		if ( !_surfaces[id].IsValid() && ThreadSafe.IsMainThread )
			_surfaces[id] = GameResource.Load<Surface>( $"mount://{Ident}/{SurfaceRegistration.PathOf( surface.Name )}" );
		return _surfaces[id];
	}

	/// <summary>Makes every surface that isn't there. Models that were built earlier only know theirs by number, and find them again so.</summary>
	internal void LoadSurfaces()
	{
		for ( var id = 0; id < _surfaces.Length; id++ )
			GetSurface( (byte)id );
	}
}
