using System;

namespace ApexMount;

/// <summary>
/// A sound of an Apex map that comes from a place, or from the nearest point of a line: a humming light, creaking metal, the
/// wind along an edge. It's loaded when someone comes near, by <see cref="MapSoundSystem"/>.
/// </summary>
[Title( "Apex Map Sound" ), Category( "Apex" ), Icon( "volume_up" )]
public sealed class MapSound : Component
{
	/// <summary>The sound event, as the map names it.</summary>
	[Property, ReadOnly] public string Event { get; set; }

	[Property] public List<MapSoundPart> Parts { get; set; } = [];

	/// <summary>The line it's along, as the ends of its pieces, two by two, from this object. Empty: it's at the object.</summary>
	[Property] public List<Vector3> Line { get; set; } = [];

	[Property, Range( 0, 2 )] public float Volume { get; set; } = 1;

	const float LoadBefore = 300, KeepUntil = 800, Fade = 0.5f;

	MapSoundPlayer[] _players;

	/// <summary>Whether someone is near enough for it to be kept up to date each frame.</summary>
	internal bool IsNear { get; set; }

	protected override void OnEnabled() => Scene.GetSystem<MapSoundSystem>()?.Add( this );

	protected override void OnDisabled()
	{
		Scene.GetSystem<MapSoundSystem>()?.Remove( this );
		Stop();
	}

	internal void Stop()
	{
		foreach ( var player in _players ?? [] )
			player.Stop( Fade );
		_players = null;
		IsNear = false;
	}

	/// <summary>Plays what's near enough. Whether anything is.</summary>
	/// <param name="loads">How many sound events may still be loaded this frame.</param>
	internal bool Tick( Vector3 listener, ref int loads )
	{
		var position = NearestPoint( listener );
		var distance = position.Distance( listener );
		var near = false;
		if ( _players is null )
		{
			if ( !Parts.Any( p => distance < p.Reach + LoadBefore ) )
				return false;
			_players = Parts.Select( p => new MapSoundPlayer( p ) ).ToArray();
		}
		foreach ( var player in _players )
		{
			if ( distance > player.Part.Reach + (player.NeedsLoading ? LoadBefore : KeepUntil) )
			{
				player.Stop( Fade );
				continue;
			}
			near = true;
			if ( player.NeedsLoading && --loads < 0 )
				continue;
			player.Play( position, Volume );
		}
		return near;
	}

	Vector3 NearestPoint( Vector3 listener )
	{
		if ( Line is not { Count: > 1 } )
			return WorldPosition;
		var local = WorldTransform.PointToLocal( listener );
		var nearest = Line[0];
		var least = float.MaxValue;
		for ( var i = 0; i + 1 < Line.Count; i += 2 )
		{
			var (start, along) = (Line[i], Line[i + 1] - Line[i]);
			var length = along.LengthSquared;
			var point = length > 0 ? start + along * Math.Clamp( Vector3.Dot( local - start, along ) / length, 0, 1 ) : start;
			if ( point.DistanceSquared( local ) is var distance && distance < least )
				(nearest, least) = (point, distance);
		}
		return WorldTransform.PointToWorld( nearest );
	}
}
