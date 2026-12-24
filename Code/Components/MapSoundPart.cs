using System;

namespace ApexMount;

/// <summary>One of the sounds a <see cref="MapSound"/> or <see cref="MapSoundArea"/> is made of.</summary>
public sealed class MapSoundPart
{
	/// <summary>The path of its sound event.</summary>
	public string Sound { get; set; }

	/// <summary>How far away it's heard.</summary>
	public float Reach { get; set; }

	/// <summary>Whether it goes on, as a loop or by starting again. If not, it's played once each time someone comes near.</summary>
	public bool Repeats { get; set; }

	/// <summary>How many seconds after it ended it starts again: at least, and at most.</summary>
	public Vector2 Pause { get; set; }
}

/// <summary>Plays a <see cref="MapSoundPart"/>. Its sound event is only loaded, and so in memory, while it's needed.</summary>
internal sealed class MapSoundPlayer( MapSoundPart part )
{
	SoundEvent _event;
	Task[] _loading;
	SoundHandle _handle;
	float _level;
	bool _hasPlayed;
	RealTimeUntil _next;

	public MapSoundPart Part => part;

	/// <summary>Whether it still has to load its sound event, which a few are allowed to per frame.</summary>
	public bool NeedsLoading => _event is null;

	/// <summary>Goes on playing. Call it each frame while it should be heard.</summary>
	/// <param name="position">Where it is. Null: all around.</param>
	public void Play( Vector3? position, float volume )
	{
		if ( _event is null )
		{
			_event = GameResource.Load<SoundEvent>( part.Sound );
			// Those that pause don't all begin when someone comes near.
			_next = Game.Random.Float( 0, part.Pause.y );
			return;
		}
		if ( _handle.IsValid() && _handle.IsPlaying )
		{
			Place( position, volume );
			return;
		}
		// The mount adds the sounds when they're decoded.
		if ( _event.Sounds is not { Count: > 0 } )
			return;
		_loading ??= _event.Sounds.Select( s => (Task)s.LoadAsync() ).ToArray();
		if ( !_loading.All( t => t.IsCompleted ) )
			return;

		if ( _handle is not null )
		{
			// It has just ended.
			_handle = null;
			_next = Game.Random.Float( part.Pause.x, part.Pause.y );
		}
		if ( _next > 0 || (_hasPlayed && !part.Repeats) )
			return;
		_hasPlayed = true;
		_handle = Sound.Play( _event );
		if ( !_handle.IsValid() )
			return;
		_level = _handle.Volume;
		if ( position is null )
		{
			_handle.ListenLocal = true;
			_handle.Position = Vector3.Forward;
			_handle.SpacialBlend = 0;
			_handle.DistanceAttenuation = false;
			_handle.OcclusionEnabled = false;
			_handle.ReverbEnabled = false;
		}
		Place( position, volume );
	}

	void Place( Vector3? position, float volume )
	{
		_handle.Volume = _level * volume;
		if ( position is { } place )
			_handle.Position = place;
	}

	/// <summary>Stops, and lets go of the sounds.</summary>
	public void Stop( float fade )
	{
		if ( _handle.IsValid() )
			_handle.Stop( fade );
		_handle = null;
		_event = null;
		_loading = null;
		_hasPlayed = false;
	}
}
