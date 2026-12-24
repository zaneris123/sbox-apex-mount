using System;

namespace ApexMount;

/// <summary>What a step of <see cref="EffectEmitter"/> does to a new particle.</summary>
public enum EffectPlacementKind
{
	/// <summary>In a sphere around the point, flying out of it.</summary>
	Sphere,
	/// <summary>In a box at the point.</summary>
	Box,
	/// <summary>On a ring around the point, flying out of it.</summary>
	Ring,
	/// <summary>Anywhere on the way from the point to the end point.</summary>
	PathRandom,
	/// <summary>One after another from the point to the end point.</summary>
	PathSequential,
	/// <summary>Where a particle of the parent effect is.</summary>
	Parent,
	/// <summary>Moved from where it is.</summary>
	Offset,
	/// <summary>Moved closer to the point or further from it, per axis.</summary>
	Warp,
	/// <summary>Given a velocity.</summary>
	Velocity,
	/// <summary>Given a share of the point's velocity.</summary>
	Inherit,
}

/// <summary>One step of <see cref="EffectEmitter"/>. Which values matter depends on <see cref="Kind"/>.</summary>
public sealed class EffectPlacement
{
	public EffectPlacementKind Kind { get; set; }

	/// <summary>The control point, 0 being the emitter itself; else see <see cref="EffectEmitter.ControlPoints"/>.</summary>
	public int Point { get; set; }
	/// <summary>The control point a path ends at.</summary>
	public int EndPoint { get; set; }

	/// <summary>Min and max distance; a ring's radius and thickness; how far from a path (y).</summary>
	public Vector2 Distance { get; set; }
	/// <summary>Min and max speed away from the point; the share of the velocity taken over (x).</summary>
	public Vector2 Speed { get; set; }
	public float SpeedExponent { get; set; }

	/// <summary>How much each axis counts in the direction.</summary>
	public Vector3 Bias { get; set; }
	/// <summary>Axes on which the direction is always positive.</summary>
	public Vector3 OneSided { get; set; }

	/// <summary>The range of an offset, a box, a warp or a velocity along the axes.</summary>
	public Vector3 Min { get; set; }
	public Vector3 Max { get; set; }

	/// <summary>Along the point's axes, not the world's.</summary>
	public bool InPointSpace { get; set; }
	public Angles Tilt { get; set; }

	/// <summary>How many particles go around a ring or along a path; 0 spreads them at random.</summary>
	public float Count { get; set; }
	public float Midpoint { get; set; }
	public bool IsRandom { get; set; }
}

/// <summary>
/// Emits particles the way Apex's particle systems place them: its initializers one after another, each working on what the
/// ones before it did. s&amp;box's own emitters have one shape each.
/// </summary>
[Title( "Apex Effect Emitter" ), Category( "Apex Legends" ), Icon( "scatter_plot" )]
public sealed class EffectEmitter : ParticleEmitter
{
	[Property] public List<EffectPlacement> Steps { get; set; } = [];

	/// <summary>The effect's control points besides its own position, by number minus one. Move them to aim a beam and the like.</summary>
	[Property] public List<GameObject> ControlPoints { get; set; } = [];

	/// <summary>The effect whose particles <see cref="EffectPlacementKind.Parent"/> uses.</summary>
	[Property] public ParticleEffect ParentEffect { get; set; }

	int _emitted;
	Vector3 _lastPosition;
	Vector3 _velocity;
	bool _hasMoved;
	ParticleEffect _effect;
	/// <summary>Where the last particle over distance was due from, and how far it has moved since the last one.</summary>
	Vector3? _distanceFrom;
	float _travelled;
	/// <summary>Where on its way it is taken to be, while it emits over distance.</summary>
	Vector3? _onTheWay;

	protected override void OnEnabled()
	{
		_emitted = 0;
		_velocity = default;
		_hasMoved = false;
		_distanceFrom = null;
		_travelled = 0;
		_effect = Components.GetInAncestorsOrSelf<ParticleEffect>();
		base.OnEnabled();
	}

	protected override void OnUpdate()
	{
		var position = WorldPosition;
		if ( _hasMoved && Time.Delta > 0 )
			_velocity = (position - _lastPosition) / Time.Delta;
		_lastPosition = position;
		_hasMoved = true;
	}

	Transform PointTransform( int point )
	{
		if ( point > 0 && point <= ControlPoints.Count && ControlPoints[point - 1] is { } go && go.IsValid() )
			return go.WorldTransform.WithScale( 1 );
		var own = WorldTransform.WithScale( 1 );
		return _onTheWay is { } position ? own.WithPosition( position ) : own;
	}

	/// <summary>
	/// Spreads the particles over the way it moved. The base class makes them all where it is now, which for a bullet is one
	/// clump each frame.
	/// </summary>
	protected override void EmitOverDistance()
	{
		const int most = 64;
		var position = WorldPosition;
		if ( _distanceFrom is not { } from || !_effect.IsValid() )
		{
			_distanceFrom = position;
			return;
		}
		_distanceFrom = position;
		var way = position - from;
		var length = way.Length;
		var spacing = 100 / evaluatedRateOverDistance;
		// Too far for one step: it was put somewhere else.
		if ( length <= 0 || length > spacing * most )
			return;
		var next = spacing - _travelled;
		for ( ; next <= length && !_effect.IsFull; next += spacing )
		{
			_onTheWay = from + way * (next / length);
			Emit( _effect );
		}
		_onTheWay = null;
		_travelled = Math.Clamp( length - next + spacing, 0, spacing );
	}

	public override bool Emit( ParticleEffect target )
	{
		var particle = target.Emit( WorldPosition, Delta );
		if ( particle is null )
			return false;

		var scale = WorldScale.x;
		var position = _onTheWay ?? WorldPosition;
		var velocity = Vector3.Zero;
		foreach ( var step in Steps )
		{
			var point = PointTransform( step.Point );
			switch ( step.Kind )
			{
				case EffectPlacementKind.Sphere:
					var direction = Vector3.Random.Normal * step.Bias;
					if ( step.OneSided.x != 0 ) direction.x = MathF.Abs( direction.x );
					if ( step.OneSided.y != 0 ) direction.y = MathF.Abs( direction.y );
					if ( step.OneSided.z != 0 ) direction.z = MathF.Abs( direction.z );
					direction = direction.Normal;
					if ( step.InPointSpace ) direction = point.Rotation * direction;
					position = point.Position + direction * Pick( step.Distance, 1 ) * scale;
					velocity += (direction * Pick( step.Speed, step.SpeedExponent ) + point.Rotation * Between( step.Min, step.Max )) * scale;
					break;
				case EffectPlacementKind.Box:
					position = point.Position + point.Rotation * Between( step.Min, step.Max ) * scale;
					break;
				case EffectPlacementKind.Ring:
					var angle = (step.Count > 0 ? _emitted / step.Count : Random.Shared.Float()) * MathF.Tau;
					var outward = point.Rotation * (step.Tilt.ToRotation() * new Vector3( MathF.Cos( angle ), MathF.Sin( angle ), 0 ));
					position = point.Position + outward * (step.Distance.x + Random.Shared.Float( -step.Distance.y, step.Distance.y )) * scale;
					velocity += outward * Pick( step.Speed, step.SpeedExponent ) * scale;
					break;
				case EffectPlacementKind.PathRandom:
				case EffectPlacementKind.PathSequential:
					var end = PointTransform( step.EndPoint ).Position;
					var along = step.Kind == EffectPlacementKind.PathRandom || step.Count < 2 ? Random.Shared.Float() : _emitted % (int)step.Count / (step.Count - 1);
					position = point.Position + (end - point.Position) * (2 * (1 - along) * along * step.Midpoint + along * along) + Vector3.Random * step.Distance.y * scale;
					break;
				case EffectPlacementKind.Parent:
					if ( !ParentEffect.IsValid() || ParentEffect.Particles.Count == 0 )
					{
						particle.Kill();
						return true;
					}
					var parents = ParentEffect.Particles;
					var parent = parents[step.IsRandom ? Random.Shared.Int( 0, parents.Count - 1 ) : _emitted % parents.Count];
					position = parent.Position;
					velocity += parent.Velocity * step.Speed.x;
					break;
				case EffectPlacementKind.Offset:
					var offset = Between( step.Min, step.Max ) * scale;
					position += step.InPointSpace ? point.Rotation * offset : offset;
					break;
				case EffectPlacementKind.Warp:
					position = point.Position + point.Rotation * (point.Rotation.Inverse * (position - point.Position) * Between( step.Min, step.Max ));
					break;
				case EffectPlacementKind.Velocity:
					var along2 = Between( step.Min, step.Max );
					velocity += ((step.InPointSpace ? point.Rotation * along2 : along2) + Vector3.Random.Normal * Pick( step.Speed, step.SpeedExponent )) * scale;
					break;
				case EffectPlacementKind.Inherit:
					velocity += _velocity * step.Speed.x;
					break;
			}
		}
		_emitted++;
		particle.Position = particle.StartPosition = position;
		particle.Velocity += velocity;
		return true;
	}

	/// <summary>A random value of a range. A power crowds them at its lower end.</summary>
	static float Pick( Vector2 range, float exponent )
	{
		var random = Random.Shared.Float();
		return float.Lerp( range.x, range.y, exponent is 0 or 1 ? random : MathF.Pow( random, exponent ) );
	}

	static Vector3 Between( Vector3 min, Vector3 max ) =>
		new( Random.Shared.Float( min.x, max.x ), Random.Shared.Float( min.y, max.y ), Random.Shared.Float( min.z, max.z ) );
}
