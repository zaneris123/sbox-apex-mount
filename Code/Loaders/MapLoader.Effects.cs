using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>The particle effects a map places: dust, steam, lights, birds (<see cref="MapEffect"/>).</summary>
partial class MapLoader
{
	/// <summary>How far away an effect is drawn that has no draw distance set: Source's default is no limit.</summary>
	const float DefaultEffectReach = 10000;
	const int MaxEffectDepth = 8;

	/// <summary>How far away each of the map's effects is drawn, by name, as many entities have the same. 0: there is no such effect.</summary>
	readonly Dictionary<string, float> _effectReach = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Every info_particle_system, under an "effects" object. Those the game's scripts start, at once or by a flag, aren't enabled.
	/// The entity's scale isn't used: it's how big its marker is in Respawn's editor (P_oly_wind_light_1k has a 256 unit one, at 4).
	/// </summary>
	void BuildEffects( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var parent = new GameObject( false, "effects" ) { Parent = world };
		foreach ( var entity in entities )
		{
			if ( entity.GetClass() != "info_particle_system" || entity.GetValueOrDefault( "effect_name" ) is not { Length: > 0 } name || EffectReach( name ) is not (var reach and > 0) )
				continue;
			var go = PlaceEntity( entity, parent );
			go.Name = name;
			var effect = go.AddComponent<MapEffect>( entity.GetNumber( "start_active" ) != 0 && string.IsNullOrEmpty( entity.GetValueOrDefault( "script_flag" ) ) );
			effect.Effect = $"mount://{Host.Ident}/{EffectFolder.Path}/{name.ToLowerInvariant()}.prefab";
			effect.Reach = reach;
			effect.WarmUp = entity.GetNumber( "warmup_time" );
			MapEntity.Attach( go, entity );
		}
		parent.Enabled = true;
	}

	float EffectReach( string name )
	{
		if ( _effectReach.TryGetValue( name, out var reach ) )
			return reach;
		try
		{
			if ( Host.ReadEffect( EffectAsset.GuidFromName( name ) ) is { } asset )
				reach = Furthest( asset, 0 ) is var furthest and > 0 ? furthest : DefaultEffectReach;
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{MapName}: the effect {name} could not be read: {e.Message}" );
		}
		return _effectReach[name] = reach;

		// Each of the systems it's made of has its own distance. 0: nobody set any.
		float Furthest( EffectAsset asset, int depth )
		{
			var furthest = asset.DrawDistance < EffectAsset.NoDrawDistance ? asset.DrawDistance : 0;
			if ( depth < MaxEffectDepth )
				foreach ( var child in asset.Children )
					if ( Host.ReadEffect( child.Guid ) is { } system )
						furthest = MathF.Max( furthest, Furthest( system, depth + 1 ) );
			return furthest;
		}
	}
}
