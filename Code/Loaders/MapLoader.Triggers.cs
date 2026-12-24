using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The map's trigger volumes: where lava burns, a fall kills, ziplines or grapples aren't allowed, and so on.
/// </summary>
partial class MapLoader
{
	/// <summary>The keyvalues holding a trigger's shape in base 64, in pieces: "*coll0", "*coll1", ...</summary>
	const string TriggerShapeKey = "*coll";

	/// <summary>
	/// Every trigger brush as trigger colliders with the entity's data ("damage", "damageSourceName", ...) and tags ("trigger" and
	/// the classname, such as "trigger_hurt"), under a "triggers" object. What they do is up to the game.
	/// </summary>
	void BuildTriggers( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var parent = new GameObject( false, "triggers" ) { Parent = world };
		var unreadable = 0;
		foreach ( var entity in entities )
		{
			if ( !entity.GetClass().StartsWith( "trigger_" ) || !entity.ContainsKey( TriggerShapeKey + "0" ) )
				continue;
			if ( PlaceVolume( entity, parent ) is not { } go )
			{
				unreadable++;
				continue;
			}
			go.Tags.Add( "trigger" );
			AddSoundArea( go, entity );
		}
		if ( unreadable > 0 )
			Log.Warning( $"{MapName}: {unreadable} triggers were left out, their shapes could not be read." );
		parent.Enabled = true;
	}

	/// <summary>A brush entity that isn't drawn, as trigger colliders with the entity's data, or null when its shape can't be read.</summary>
	static GameObject PlaceVolume( IReadOnlyDictionary<string, string> entity, GameObject parent )
	{
		List<float[]> hulls;
		try
		{
			hulls = ModelCollision.ReadHulls( ReadTriggerShape( entity ) );
		}
		catch ( Exception e ) when ( e.IsUnreadable() || e is FormatException )
		{
			return null;
		}

		var go = PlaceEntity( entity, parent );
		foreach ( var hull in hulls )
		{
			var collider = go.AddComponent<HullCollider>();
			collider.Type = HullCollider.PrimitiveType.Points;
			collider.Points = [.. ModelSource.Vec3( hull )];
			collider.IsTrigger = true;
			collider.Static = true;
		}
		// The shape is in the colliders now, and is most of the entity's text.
		MapEntity.Attach( go, entity.Where( kv => !kv.Key.StartsWith( TriggerShapeKey ) ).ToDictionary( kv => kv.Key, kv => kv.Value ) );
		return go;
	}

	static byte[] ReadTriggerShape( IReadOnlyDictionary<string, string> entity )
	{
		var data = new List<byte>();
		for ( var i = 0; entity.TryGetValue( TriggerShapeKey + i, out var piece ); i++ )
			data.AddRange( Convert.FromBase64String( piece ) );
		return data.ToArray();
	}
}
