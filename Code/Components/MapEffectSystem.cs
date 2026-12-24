using System;

namespace ApexMount;

/// <summary>
/// Runs the effects of Apex's maps around the camera while the game runs. A map can have over a thousand: a part of them is
/// looked at each frame, as <see cref="MapSoundSystem"/> does with the sounds.
/// </summary>
public sealed class MapEffectSystem : GameObjectSystem<MapEffectSystem>
{
	/// <summary>In how many frames all effects are looked at.</summary>
	const int Frames = 30;
	const int StartsPerFrame = 1;

	readonly List<MapEffect> _effects = [];
	readonly List<MapEffect> _near = [];
	int _next;

	/// <summary>How many effects are near the camera now.</summary>
	public int NearCount => _near.Count;

	public MapEffectSystem( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 0, Update, "ApexMount.MapEffects" );

	internal void Add( MapEffect effect ) => _effects.Add( effect );

	internal void Remove( MapEffect effect )
	{
		_effects.Remove( effect );
		_near.Remove( effect );
	}

	void Update()
	{
		if ( _effects.Count == 0 || Scene.IsEditor || !Game.IsPlaying || Application.IsHeadless || Scene.Camera is not { } view )
			return;
		var camera = view.WorldPosition;
		var starts = StartsPerFrame;

		for ( var i = _near.Count - 1; i >= 0; i-- )
		{
			if ( _near[i].IsInReach( camera ) )
			{
				_near[i].Start( ref starts );
				continue;
			}
			_near[i].Stop();
			_near.RemoveAt( i );
		}
		for ( var i = Math.Min( _effects.Count, _effects.Count / Frames + 1 ); i > 0; i-- )
		{
			_next = (_next + 1) % _effects.Count;
			var effect = _effects[_next];
			if ( effect.IsNear || !effect.IsInReach( camera ) )
				continue;
			effect.IsNear = true;
			_near.Add( effect );
		}
	}
}
