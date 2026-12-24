using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>How a particle system of an effect draws its particles.</summary>
internal enum EffectLook { Sprite, Trail, Rope, Light, Model }

/// <summary>One renderer of a system.</summary>
/// <param name="AnimationSpeed">How much of its sequence plays in a second, or in its life if <paramref name="FitsLife"/>.</param>
/// <param name="FramesPerSecond">Instead of <paramref name="AnimationSpeed"/>, or 0.</param>
/// <param name="Orientation">Source's: 0 faces the camera, 1 turns to it about the up axis, 2 lies flat, 3 follows the particle's normal.</param>
/// <param name="Model">The model's name, for <see cref="EffectLook.Model"/>.</param>
internal sealed record EffectRender( EffectLook Look )
{
	public float AnimationSpeed { get; init; }
	public float FramesPerSecond { get; init; }
	public bool FitsLife { get; init; }
	public int Orientation { get; init; }
	public bool InWorldSpace { get; init; }
	public (float Min, float Max) TrailLength { get; init; }
	public float TrailFadeIn { get; init; }
	public float TexturePerUnit { get; init; }
	public float Scroll { get; init; }
	public float LightBrightness { get; init; }
	public float LightRadius { get; init; }
	public string Model { get; init; }
}

/// <summary>When a system makes particles.</summary>
internal sealed record EffectEmission
{
	public float Start { get; init; }
	public (float Min, float Max) Burst { get; init; }
	public float Rate { get; init; }
	public float PerHundredUnits { get; init; }
	public (float Min, float Max) Duration { get; init; }
	public bool Loops { get; init; }
}

/// <summary>
/// A particle system as s&amp;box can do it: what <see cref="EffectBuilder"/> makes components from. Worked out from the asset's
/// operators here, with those that have no equivalent in <see cref="Dropped"/>. Operators that follow control points the game moves
/// (<see cref="ControlPoints"/>) take them where the effect itself or the defaults put them.
/// </summary>
internal sealed partial class EffectDesign
{
	/// <summary>Particles without a decay operator live until the effect is stopped. s&amp;box wants a lifetime all the same.</summary>
	public const float Forever = 3600;

	readonly EffectAsset _asset;
	readonly EffectDesign _parent;

	public string Name => _asset.Name;

	public SortedSet<string> Dropped { get; } = new( StringComparer.Ordinal );

	/// <summary>It makes particles that are drawn, or that its children may start from.</summary>
	public bool HasParticles => Emissions.Count > 0 && (Renders.Count > 0 || HasChildren);
	public bool HasChildren => _asset.Children.Count > 0;

	public List<EffectRender> Renders { get; } = [];
	public List<EffectEmission> Emissions { get; } = [];
	public List<EffectPlacement> Placements { get; } = [];
	public List<EffectForce> Forces { get; } = [];

	public int MaxParticles { get; }
	public bool LivesForever { get; }

	/// <summary>Seconds a particle's operators run over, on average.</summary>
	public float MeanLife => MathF.Max( _life.Mean, 0.001f );

	/// <summary>Seconds what is left takes to fade out once the effect is stopped.</summary>
	public float StopTime { get; private set; } = 0.1f;

	public (float X, float Y, float Z) Gravity { get; private set; }
	public float Drag { get; private set; }

	/// <summary>The control point it stays with, or 0, and how far through its life it lets go (1: never).</summary>
	public int LockPoint { get; private set; }
	public (float Start, float End)? Lock { get; private set; }

	/// <summary>The control point whose position is its color (red, green and blue from 0 to 255), or -1.</summary>
	public int ColorPoint { get; private set; } = -1;

	public (int Min, int Max) Sequence { get; private set; }

	/// <summary>Takes on the color of the light where it is, as smoke and dust do.</summary>
	public bool IsLit { get; private set; }

	public (float Bounce, float Friction, float Radius, bool Kills)? Collision { get; private set; }

	readonly EffectTrack _life = new( 1 ), _radius, _alpha, _alpha2 = new( 1 ), _brightness, _trailLength = new( 0.1f ), _roll, _spin = new( 0 ), _yaw = new( 0 ), _yawSpin = new( 0 );
	bool _hasAlpha2;
	(EffectColor A, EffectColor B) _color;
	(EffectColor Color, float Start, float End, bool Ease)? _colorFade;

	/// <summary>What share of a particle's life in s&amp;box its operators run over.</summary>
	float Share => LivesForever ? MeanLife / Forever : 1;

	public ParticleFloat Lifetime => LivesForever ? Forever : _life.Build( v => v );
	/// <summary>The sprite's full width.</summary>
	public ParticleFloat Size => _radius.Build( v => MathF.Max( v, 0 ) * 2, Share );
	/// <summary>The sprite's opacity: the product of the two alphas Apex has.</summary>
	public ParticleFloat Alpha => _alpha.Build( v => Math.Clamp( v, 0, 1 ), Share, _hasAlpha2 ? _alpha2 : null );
	public ParticleFloat TrailLength => _trailLength.Build( v => MathF.Max( v, 0 ), Share );
	public ParticleFloat Roll => _roll.Build( v => v, Share );
	public ParticleFloat Spin => _spin.Build( v => v, Share );
	/// <summary>Models turn by it. Sprites that face the camera can't be turned out of it.</summary>
	public ParticleFloat Yaw => _yaw.Build( v => v, Share );
	public ParticleFloat YawSpin => _yawSpin.Build( v => v, Share );
	public ParticleFloat Brightness( float scale ) => _brightness.Build( v => MathF.Max( v, 0 ) * scale, Share );

	/// <param name="parent">The system that starts this one, whose particles and control points it can use.</param>
	public EffectDesign( EffectAsset asset, EffectDesign parent )
	{
		_asset = asset;
		_parent = parent;
		MaxParticles = Math.Clamp( asset.MaxParticles, 1, 5000 );
		_radius = new EffectTrack( asset.Radius );
		_alpha = new EffectTrack( asset.Color.A );
		_brightness = new EffectTrack( asset.Brightness );
		_roll = new EffectTrack( asset.Rotation );
		_color = (asset.Color, asset.Color);
		Sequence = (asset.Sequence, asset.Sequence);
		LivesForever = !Running( asset.Operators ).Any( o => o.Type is EffectOperatorType.LifespanDecay or EffectOperatorType.AlphaFadeAndDecay
			or EffectOperatorType.LifespanMinimumAlphaDecay or EffectOperatorType.LifespanMinimumRadiusDecay or EffectOperatorType.LifespanMinimumVelocityDecay );

		foreach ( var o in Running( asset.Initializers ) )
			Initialize( o );
		foreach ( var o in Running( asset.Operators ) )
			Operate( o );
		foreach ( var o in Running( asset.Constraints ) )
			Constrain( o );
		foreach ( var o in Running( asset.Forces ) )
			AddForce( o );
		foreach ( var o in Running( asset.Renderers ) )
			AddRender( o );
		foreach ( var o in Running( asset.Emitters ) )
			Emit( o );
		foreach ( var o in asset.Operators )
			if ( o.EndCap == 1 && o.Type == EffectOperatorType.LerpEndCapScalar )
				StopTime = Math.Clamp( o.Float( 0 ), StopTime, 5 );
	}

	/// <summary>The operators that run before the effect is stopped.</summary>
	static IEnumerable<EffectOperator> Running( IReadOnlyList<EffectOperator> operators ) => operators.Where( o => o.EndCap != 1 );

	void Drop( EffectOperator o, string why = null ) => Dropped.Add( why is null ? $"{o.Type}" : $"{o.Type} ({why})" );

	/// <summary>The value an operator writes, or null for one that s&amp;box's particles don't have.</summary>
	EffectTrack Track( int field )
	{
		if ( (EffectField)field == EffectField.Alpha2 )
			_hasAlpha2 = true;
		return (EffectField)field switch
		{
			EffectField.Lifetime => _life,
			EffectField.Radius => _radius,
			EffectField.Rotation => _roll,
			EffectField.Alpha => _alpha,
			EffectField.Alpha2 => _alpha2,
			EffectField.TrailLength => _trailLength,
			EffectField.Yaw => _yaw,
			EffectField.Brightness => _brightness,
			_ => null,
		};
	}

	void Initialize( EffectOperator o )
	{
		switch ( o.Type )
		{
			case EffectOperatorType.LifetimeRandom:
				_life.SetInitial( o.Float( 0 ), o.Float( 4 ), o.Float( 8 ) );
				break;
			case EffectOperatorType.RadiusRandom:
				_radius.SetInitial( o.Float( 0 ), o.Float( 4 ), o.Float( 8 ) );
				break;
			case EffectOperatorType.AlphaRandom:
				_alpha.SetInitial( o.Int( 0 ) / 255f, o.Int( 4 ) / 255f, o.Float( 0x10 ) );
				break;
			case EffectOperatorType.TrailLengthRandom:
				_trailLength.SetInitial( o.Float( 0 ), o.Float( 4 ), o.Float( 8 ) );
				break;
			case EffectOperatorType.ScalarRandom:
				if ( Track( o.Int( 0x0C ) ) is { } random )
					random.SetInitial( o.Float( 0 ), o.Float( 4 ), o.Float( 8 ) );
				else
					Drop( o, $"field {o.Int( 0x0C )}" );
				break;
			case EffectOperatorType.ColorRandom or EffectOperatorType.ColorLitPerParticle:
				_color = (o.Color( 0x18 ), o.Color( 0x1C ));
				// Half or more from the light there: s&box lights such sprites themselves.
				IsLit = o.Float( 0x20 ) >= 0.5f;
				var brightness = o.Float( o.Type == EffectOperatorType.ColorRandom ? 0x34 : 0x28 );
				_brightness.ScaleInitial( brightness, brightness );
				break;
			case EffectOperatorType.RotationRandom:
				_roll.SetInitial( o.Float( 8 ) + o.Float( 0 ), o.Float( 8 ) + o.Float( 4 ) );
				break;
			case EffectOperatorType.RotationYawRandom:
				_yaw.SetInitial( o.Float( 8 ) + o.Float( 0 ), o.Float( 8 ) + o.Float( 4 ) );
				break;
			case EffectOperatorType.RotationSpeedRandom:
				var (slow, fast) = (o.Float( 8 ) + o.Float( 0 ), o.Float( 8 ) + o.Float( 4 ));
				_spin.SetInitial( o.Bool( 0x1C ) && slow >= 0 ? -fast : slow, fast );
				break;
			case EffectOperatorType.SequenceRandom:
				Sequence = (Math.Min( o.Int( 0 ), o.Int( 4 ) ), Math.Max( o.Int( 0 ), o.Int( 4 ) ));
				break;
			case EffectOperatorType.RemapNoiseToScalar:
				// Noise over time and place, taken as random within its range.
				if ( Track( o.Int( 0 ) ) is { } noisy )
					noisy.SetInitial( o.Float( 0x0C ), o.Float( 0x10 ) );
				else
					Drop( o, $"field {o.Int( 0 )}" );
				break;
			case EffectOperatorType.RemapParticleCountToScalar:
				// By how many came before it: a range over the particles.
				if ( Track( o.Int( 4 ) ) is not { } counted )
					Drop( o, $"field {o.Int( 4 )}" );
				else if ( o.Bool( 0x18 ) )
					counted.ScaleInitial( o.Float( 0x10 ), o.Float( 0x14 ) );
				else
					counted.SetInitial( o.Float( 0x10 ), o.Float( 0x14 ) );
				break;
			case EffectOperatorType.RemapInitialScalar:
				RemapInitial( o );
				break;
			case EffectOperatorType.RemapControlPointToScalar:
				RemapPoint( o, 0, 8, 0x0C, 4, 0x14 );
				break;
			case EffectOperatorType.InheritInitialValueFromParent:
				Inherit( o, o.Int( 4 ), o.Float( 0 ) );
				break;
			case EffectOperatorType.RemapControlPointToVector:
				ColorFromPoint( o );
				break;
			case EffectOperatorType.RotationYawFlipRandom:
			case EffectOperatorType.NormalAlignToControlPoint:
				// Mirrored sprites aren't, and those that follow the normal take the effect's up axis (EffectRender.Orientation).
				break;
			case EffectOperatorType.PositionWithinSphereRandom:
			case EffectOperatorType.PositionWithinBoxRandom:
			case EffectOperatorType.PositionAlongRing:
			case EffectOperatorType.PositionAlongPathRandom:
			case EffectOperatorType.PositionAlongPathSequential:
			case EffectOperatorType.PositionFromParentParticles:
			case EffectOperatorType.PositionModifyOffsetRandom:
			case EffectOperatorType.PositionModifyWarpRandom:
			case EffectOperatorType.VelocityRandom:
			case EffectOperatorType.VelocityNoise:
			case EffectOperatorType.VelocityInheritFromControlPoint:
				Place( o );
				break;
			default:
				Drop( o );
				break;
		}
	}

	void Operate( EffectOperator o )
	{
		switch ( o.Type )
		{
			case EffectOperatorType.LifespanDecay:
			case EffectOperatorType.RotationBasic:
			case EffectOperatorType.SetControlPointPositions:
			case EffectOperatorType.SetControlPointToPlayer:
			case EffectOperatorType.SetControlPointsFromParticles:
			case EffectOperatorType.RestartEffect:
			case EffectOperatorType.StopEffect:
			case EffectOperatorType.NormalLockToControlPoint:
			case EffectOperatorType.LerpEndCapScalar:
				// Used where they matter, or nothing to see.
				break;
			case EffectOperatorType.MovementBasic:
				Gravity = o.Vector( 0 );
				Drag = o.Float( 0x0C );
				break;
			case EffectOperatorType.MovementLockToControlPoint:
				LockPoint = o.Int( 0 );
				Lock = ((o.Float( 4 ) + o.Float( 8 )) / 2, (o.Float( 0x10 ) + o.Float( 0x14 )) / 2);
				break;
			case EffectOperatorType.MovementLockToBone:
				Lock = (1, 1);
				Drop( o, "stays with the effect instead" );
				break;
			case EffectOperatorType.AlphaFadeAndDecay:
				FadeAndDecay( o );
				break;
			case EffectOperatorType.AlphaFadeInSimple:
				FadeIn( o.Float( 0 ) );
				break;
			case EffectOperatorType.AlphaFadeInRandom:
				FadeIn( (o.Float( 0 ) + o.Float( 4 )) / 2 / (o.Bool( 0x0C ) ? 1 : MeanLife) );
				break;
			case EffectOperatorType.AlphaFadeOutSimple:
				FadeOut( o.Float( 0 ) );
				break;
			case EffectOperatorType.AlphaFadeOutRandom:
				FadeOut( (o.Float( 0 ) + o.Float( 4 )) / 2 / (o.Bool( 0x0C ) ? 1 : MeanLife) );
				break;
			case EffectOperatorType.RadiusScale:
				ScaleRadius( o );
				break;
			case EffectOperatorType.GraphScalar:
				Graph( o );
				break;
			case EffectOperatorType.RampScalarLinearSimple:
				Ramp( o );
				break;
			case EffectOperatorType.LerpInitialScalar:
				LerpInitial( o );
				break;
			case EffectOperatorType.RemapScalar:
				RemapAge( o );
				break;
			case EffectOperatorType.ColorFade:
				_colorFade = (o.Color( 0 ), o.Float( 4 ), o.Float( 8 ), o.Bool( 0x0C ));
				break;
			case EffectOperatorType.RemapControlPointToVector:
				ColorFromPoint( o );
				break;
			case EffectOperatorType.RemapControlPointToScalar:
				RemapPoint( o, 8, 0x14, 0x0C, 0x18, 0x1C );
				break;
			case EffectOperatorType.InheritAttributeFromParent:
				Inherit( o, o.Int( 0 ), o.Float( 4 ) );
				break;
			case EffectOperatorType.RotationSpinRoll:
				Turn( o, _spin );
				break;
			case EffectOperatorType.RotationSpinYaw:
				Turn( o, _yawSpin );
				break;
			case EffectOperatorType.RemapDistanceToControlPoint:
				RemapDistance( o, o.Int( 0x14 ), null, 0xA4 );
				break;
			case EffectOperatorType.RemapDistanceBetweenControlPoints:
				RemapDistance( o, o.Int( 0x14 ), o.Int( 0x18 ), 0xA8 );
				break;
			default:
				Drop( o );
				break;
		}
	}

	void Constrain( EffectOperator o )
	{
		if ( o.Type != EffectOperatorType.CollisionViaTraces )
		{
			Drop( o );
			return;
		}
		Collision = (o.Float( 8 ), 1 - Math.Clamp( o.Float( 0x0C ), 0, 1 ), MathF.Max( o.Float( 0x14 ) * _radius.Mean, 0.1f ), o.Bool( 0xAC ));
	}
}
