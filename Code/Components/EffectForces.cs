using System;

namespace ApexMount;

public enum EffectForceKind
{
	/// <summary>Towards the point, or away from it when negative.</summary>
	Pull,
	/// <summary>Around an axis through the point.</summary>
	Twist,
	/// <summary>Another one each moment.</summary>
	Random,
	/// <summary>One that changes smoothly from place to place.</summary>
	Turbulence,
}

/// <summary>One force of <see cref="EffectForces"/>. Which values matter depends on <see cref="Kind"/>.</summary>
public sealed class EffectForce
{
	public EffectForceKind Kind { get; set; }
	/// <summary>The control point, 0 being the effect itself.</summary>
	public int Point { get; set; }
	/// <summary>The strength of a pull or twist; how fast turbulence changes over distance.</summary>
	public float Amount { get; set; }
	/// <summary>The power of the distance a pull gets weaker by.</summary>
	public float Falloff { get; set; }
	/// <summary>The least random force, or the axis of a twist.</summary>
	public Vector3 Min { get; set; }
	/// <summary>The greatest random force or turbulence.</summary>
	public Vector3 Max { get; set; }
	/// <summary>The axis is the point's own.</summary>
	public bool InPointSpace { get; set; }
}

/// <summary>Apex's particle forces that s&amp;box's particles don't have, each particle being pushed by all of them.</summary>
[Title( "Apex Effect Forces" ), Category( "Apex Legends" ), Icon( "air" )]
public sealed class EffectForces : ParticleController
{
	[Property] public List<EffectForce> Forces { get; set; } = [];

	/// <summary>See <see cref="EffectEmitter.ControlPoints"/>.</summary>
	[Property] public List<GameObject> ControlPoints { get; set; } = [];

	(EffectForce Force, Vector3 Origin, Vector3 Axis)[] _step = [];
	float _delta;

	protected override void OnBeforeStep( float delta )
	{
		// The particles are stepped on other threads, where transforms shouldn't be looked up.
		_delta = delta;
		if ( _step.Length != Forces.Count )
			_step = new (EffectForce, Vector3, Vector3)[Forces.Count];
		for ( var i = 0; i < _step.Length; i++ )
		{
			var force = Forces[i];
			var point = force.Point > 0 && force.Point <= ControlPoints.Count && ControlPoints[force.Point - 1].IsValid() ? ControlPoints[force.Point - 1] : GameObject;
			_step[i] = (force, point.WorldPosition, (force.InPointSpace ? point.WorldRotation * force.Min : force.Min).Normal);
		}
	}

	protected override void OnParticleStep( Particle particle, float life )
	{
		foreach ( var (force, origin, axis) in _step )
		{
			var push = Vector3.Zero;
			switch ( force.Kind )
			{
				case EffectForceKind.Pull:
				case EffectForceKind.Twist:
					var offset = particle.Position - origin;
					var distance = offset.Length;
					if ( distance < 0.01f )
						break;
					push = force.Kind == EffectForceKind.Twist ? offset.Cross( axis ).Normal * force.Amount
						: offset * (-force.Amount / distance * (force.Falloff == 0 ? 1 : MathF.Pow( MathF.Max( distance, 1 ), -force.Falloff )));
					break;
				case EffectForceKind.Random:
					push = new Vector3( Random.Shared.Float( force.Min.x, force.Max.x ), Random.Shared.Float( force.Min.y, force.Max.y ), Random.Shared.Float( force.Min.z, force.Max.z ) );
					break;
				case EffectForceKind.Turbulence:
					var at = particle.Position * force.Amount;
					push = new Vector3( Wave( at.y, at.z ), Wave( at.z, at.x ), Wave( at.x, at.y ) ) * force.Max;
					break;
			}
			particle.Velocity += push * (_delta * particle.TimeScale);
		}
	}

	/// <summary>Stands in for noise: smooth, between -1 and 1, and cheap for every particle in every frame.</summary>
	static float Wave( float a, float b ) => MathF.Sin( a * 1.7f + MathF.Sin( b * 1.3f ) * 2 );
}
