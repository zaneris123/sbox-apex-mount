namespace ApexMount;

/// <summary>
/// The background sound of an area of an Apex map, whose shape is the trigger colliders of this object. Of the areas one is
/// in, the one with the highest priority is heard, besides all that are additions.
/// </summary>
[Title( "Apex Map Sound Area" ), Category( "Apex" ), Icon( "surround_sound" )]
public sealed class MapSoundArea : Component
{
	/// <summary>The sound event, as the map names it.</summary>
	[Property, ReadOnly] public string Event { get; set; }

	[Property] public List<MapSoundPart> Parts { get; set; } = [];

	[Property] public int Priority { get; set; }

	/// <summary>Heard besides the area with the highest priority, not instead of others.</summary>
	[Property] public bool IsAddition { get; set; }

	[Property, Range( 0, 2 )] public float Volume { get; set; } = 1;

	/// <summary>How many seconds it takes to fade in or out.</summary>
	[Property] public float FadeTime { get; set; } = 1.5f;

	MapSoundPlayer[] _players;
	Collider[] _shapes;
	float _level;

	/// <summary>Whether it's the one to hear, or should fade out.</summary>
	internal bool IsHeard { get; set; }

	protected override void OnEnabled() => Scene.GetSystem<MapSoundSystem>()?.Add( this );

	protected override void OnDisabled()
	{
		Scene.GetSystem<MapSoundSystem>()?.Remove( this );
		Stop( 0.5f );
	}

	void Stop( float fade )
	{
		foreach ( var player in _players ?? [] )
			player.Stop( fade );
		_players = null;
		_level = 0;
		IsHeard = false;
	}

	internal bool Contains( Vector3 position )
	{
		_shapes ??= GetComponents<Collider>().ToArray();
		foreach ( var shape in _shapes )
			if ( shape.IsValid() && shape.GetWorldBounds().Contains( position ) && shape.FindClosestPoint( position ).AlmostEqual( position, 1 ) )
				return true;
		return false;
	}

	internal void Tick()
	{
		if ( !IsHeard && _players is null )
			return;
		_level = MathX.Approach( _level, IsHeard ? 1 : 0, FadeTime > 0 ? RealTime.Delta / FadeTime : 1 );
		if ( _level <= 0 && !IsHeard )
		{
			Stop( 0 );
			return;
		}
		_players ??= Parts.Select( p => new MapSoundPlayer( p ) ).ToArray();
		foreach ( var player in _players )
			player.Play( null, _level * Volume );
	}
}
