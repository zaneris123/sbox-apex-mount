using System;

namespace ApexMount;

/// <summary>
/// Plays the sounds of Apex's maps around the listener while the game runs. A map can have thousands: a part of them is looked
/// at each frame, and those that turn out to be near are updated each frame.
/// </summary>
public sealed class MapSoundSystem : GameObjectSystem<MapSoundSystem>
{
	/// <summary>In how many frames all sounds are looked at.</summary>
	const int Frames = 30;
	const int LoadsPerFrame = 2;
	const float AreaInterval = 0.2f;

	readonly List<MapSound> _sounds = [];
	readonly List<MapSound> _near = [];
	readonly List<MapSoundArea> _areas = [];
	int _next;
	RealTimeSince _sinceAreas = AreaInterval;

	/// <summary>How many sounds are near the listener now.</summary>
	public int NearCount => _near.Count;

	public MapSoundSystem( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 0, Update, "ApexMount.MapSounds" );

	internal void Add( MapSound sound ) => _sounds.Add( sound );
	internal void Add( MapSoundArea area ) => _areas.Add( area );
	internal void Remove( MapSoundArea area ) => _areas.Remove( area );

	internal void Remove( MapSound sound )
	{
		_sounds.Remove( sound );
		_near.Remove( sound );
	}

	void Update()
	{
		if ( (_sounds.Count == 0 && _areas.Count == 0) || Scene.IsEditor || !Game.IsPlaying || Application.IsHeadless )
			return;
		var listener = Sound.Listener.Position;
		var loads = LoadsPerFrame;

		for ( var i = _near.Count - 1; i >= 0; i-- )
		{
			if ( _near[i].Tick( listener, ref loads ) )
				continue;
			_near[i].Stop();
			_near.RemoveAt( i );
		}
		for ( var i = Math.Min( _sounds.Count, _sounds.Count / Frames + 1 ); i > 0; i-- )
		{
			_next = (_next + 1) % _sounds.Count;
			var sound = _sounds[_next];
			if ( sound.IsNear || !sound.Tick( listener, ref loads ) )
				continue;
			sound.IsNear = true;
			_near.Add( sound );
		}

		if ( _sinceAreas > AreaInterval )
		{
			_sinceAreas = 0;
			ChooseAreas( listener );
		}
		foreach ( var area in _areas )
			area.Tick();
	}

	void ChooseAreas( Vector3 listener )
	{
		MapSoundArea best = null;
		foreach ( var area in _areas )
		{
			area.IsHeard = area.Contains( listener );
			if ( !area.IsHeard || area.IsAddition )
				continue;
			if ( best is null || area.Priority > best.Priority )
			{
				if ( best is not null )
					best.IsHeard = false;
				best = area;
			}
			else
				area.IsHeard = false;
		}
	}
}
