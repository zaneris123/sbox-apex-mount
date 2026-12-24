using System;

namespace ApexMount;

/// <summary>
/// A particle effect of an Apex map: steam from a vent, dust in the wind, butterflies. It's loaded and runs while the camera is
/// near enough to see it, by <see cref="MapEffectSystem"/>. One that the game's scripts start is there too, but not enabled.
/// </summary>
[Title( "Apex Map Effect" ), Category( "Apex" ), Icon( "auto_awesome" )]
public sealed class MapEffect : Component
{
	/// <summary>The effect's prefab.</summary>
	[Property] public string Effect { get; set; }

	/// <summary>How far away it's still drawn, as the effect itself says.</summary>
	[Property] public float Reach { get; set; }

	/// <summary>Seconds it has already been running for when it appears.</summary>
	[Property] public float WarmUp { get; set; }

	/// <summary>How much further away it stops than it starts, so that it doesn't flicker at the edge.</summary>
	const float KeepUntil = 1.1f;

	GameObject _instance;
	bool _started;

	/// <summary>Whether the camera is near enough for it to run.</summary>
	internal bool IsNear { get; set; }

	/// <summary>Whether there is anything of it in the scene now. Not when it's far away, or was a short one and is over.</summary>
	public bool IsRunning => _instance.IsValid();

	protected override void OnEnabled() => Scene.GetSystem<MapEffectSystem>()?.Add( this );

	protected override void OnDisabled()
	{
		Scene.GetSystem<MapEffectSystem>()?.Remove( this );
		Stop();
	}

	internal void Stop()
	{
		if ( _instance.IsValid() )
			_instance.Destroy();
		_instance = null;
		_started = false;
		IsNear = false;
	}

	internal bool IsInReach( Vector3 camera ) => WorldPosition.DistanceSquared( camera ) is var distance && distance < Square( IsNear ? Reach * KeepUntil : Reach );

	/// <summary>Starts it, unless it has been since the camera came near.</summary>
	/// <param name="starts">How many effects may still be started this frame.</param>
	internal void Start( ref int starts )
	{
		if ( _started || --starts < 0 )
			return;
		_started = true;
		if ( GameResource.Load<PrefabFile>( Effect ) is not { IsValid: true } prefab )
			return;
		_instance = GameObject.Clone( prefab, new CloneConfig( global::Transform.Zero, GameObject, startEnabled: false ) );
		// Everyone has their own, which comes and goes with their camera.
		_instance.NetworkMode = NetworkMode.Never;
		_instance.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		if ( WarmUp > 0 )
			foreach ( var effect in _instance.GetComponentsInChildren<ParticleEffect>( true ) )
				effect.PreWarm = WarmUp;
		_instance.Enabled = true;
	}

	static float Square( float value ) => value * value;
}
