using System;

namespace ApexMount;

/// <summary>
/// The areas a map gives a wind of their own: as data, since s&amp;box has one wind for the whole world. What the wind does is up
/// to the game.
/// </summary>
/// <remarks>
/// What the keyvalues mean, checked against the wind Respawn baked into the maps' plants (<see cref="Formats.MapEntities"/>):
/// <list type="bullet">
/// <item>windType: 0 blows along windDir, 1 towards the entity's origin, 2 away from it, 3 around windDir through the origin
/// (counterclockwise seen from its tip). Areas of type 4 have no speed, and plants blow as if they weren't there; what they're
/// for isn't known. windDir is in world space and of any length.</item>
/// <item>windSpeed: up to 50 in the maps, in a unit that isn't known. windGustScale: probably the size of the gusts.</item>
/// <item>sortPriority: where areas overlap the highest counts; those of the same priority are averaged. Often one of -1 covers the
/// whole map.</item>
/// <item>edgeFade: probably the units inside the edge over which the area fades into those below it.</item>
/// </list>
/// </remarks>
partial class MapLoader
{
	const string WindVolumeClass = "wind_volume", WindBrushClass = "wind_volume_brush", WindSettingsClass = "wind_global_settings";

	/// <summary>
	/// Every wind area as a trigger collider with the entity's data, under a "wind" object that has the map's own wind settings
	/// (the texture its gusts are read from). A map without any gets nothing.
	/// </summary>
	void BuildWind( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var areas = entities.Where( e => e.GetClass() is WindVolumeClass or WindBrushClass ).ToList();
		if ( areas.Count == 0 )
			return;
		var parent = new GameObject( false, "wind" ) { Parent = world };
		if ( entities.FirstOrDefault( e => e.GetClass() == WindSettingsClass ) is { } settings )
			MapEntity.Attach( parent, settings );
		var unreadable = 0;
		foreach ( var entity in areas )
		{
			var go = entity.GetClass() == WindBrushClass ? PlaceVolume( entity, parent ) : PlaceWindVolume( entity, parent );
			if ( go is null )
				unreadable++;
			else
				go.Tags.Add( "wind" );
		}
		if ( unreadable > 0 )
			Log.Warning( $"{MapName}: {unreadable} wind areas were left out, their shapes could not be read." );
		parent.Enabled = true;
	}

	/// <summary>
	/// A wind area that isn't a brush: a box (shapeType 1) or an upright cylinder (2) around its origin, volumeSize times scale
	/// across. Null when it's neither.
	/// </summary>
	static GameObject PlaceWindVolume( IReadOnlyDictionary<string, string> entity, GameObject parent )
	{
		var size = entity.GetVector( "volumeSize" ) * entity.GetNumber( "scale", 1 );
		var shape = entity.GetNumber( "shapeType" );
		if ( shape is not (1 or 2) || !(size.x > 0 && size.y > 0 && size.z > 0) )
			return null;

		var go = PlaceEntity( entity, parent );
		var collider = go.AddComponent<HullCollider>();
		if ( shape == 1 )
		{
			collider.Type = HullCollider.PrimitiveType.Box;
			collider.BoxSize = size;
		}
		else
		{
			collider.Type = HullCollider.PrimitiveType.Cylinder;
			collider.Radius = size.x / 2;
			collider.Height = size.z;
			collider.Slices = 32;
		}
		collider.Center = 0;
		collider.IsTrigger = true;
		collider.Static = true;
		MapEntity.Attach( go, entity );
		return go;
	}
}
