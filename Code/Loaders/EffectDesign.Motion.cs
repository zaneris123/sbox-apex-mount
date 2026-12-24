using System;
using ApexMount.Formats;

namespace ApexMount;

// Where particles start, when, what pushes them, and how they're drawn.
partial class EffectDesign
{
	/// <summary>Where a control point is that nothing has put anywhere: beams run along the effect's forward axis.</summary>
	const float DefaultPointDistance = 256;

	/// <summary>Where the operator of this system or one above it puts a control point; null when the game does.</summary>
	(bool InWorld, (float X, float Y, float Z) Position)? FindPoint( int point )
	{
		foreach ( var o in Running( _asset.Operators ) )
			if ( o.Type == EffectOperatorType.SetControlPointPositions )
				for ( var i = 0; i < 4; i++ )
					if ( o.Int( i * 0x14 ) == point )
						return (o.Bool( 0x50 ), o.Vector( i * 0x14 + 8 ));
		return _parent?.FindPoint( point );
	}

	bool FollowsPlayer( int point ) =>
		_asset.Operators.Any( o => o.Type == EffectOperatorType.SetControlPointToPlayer && o.Int( 0 ) == point ) || _parent?.FollowsPlayer( point ) == true;

	/// <summary>Where a control point is until the game moves it, from the effect's origin.</summary>
	public (float X, float Y, float Z) PointPosition( int point ) =>
		point <= 0 ? default : FindPoint( point ) is { InWorld: false } set ? set.Position : (DefaultPointDistance, 0, 0);

	/// <summary>The control points it uses besides 0, its own position.</summary>
	public IEnumerable<int> ControlPoints => Placements.SelectMany( p => new[] { p.Point, p.EndPoint } ).Append( LockPoint ).Append( ColorPoint )
		.Concat( Forces.Select( f => f.Point ) ).Where( p => p > 0 ).Distinct();

	/// <summary>The one control point everything of it is at, so all of it can be put there; 0 when they differ.</summary>
	public int OnlyPoint => Placements.Select( p => p.Point ).Append( Lock is null ? Placements.Select( p => p.Point ).FirstOrDefault() : LockPoint )
		.Concat( Placements.Where( p => p.Kind is EffectPlacementKind.PathRandom or EffectPlacementKind.PathSequential ).Select( _ => 0 ) ).Distinct().ToArray() is [var only] ? only : 0;

	static Vector3 ToVector( (float X, float Y, float Z) v ) => new( v.X, v.Y, v.Z );

	/// <summary>A velocity along a control point's axes: its second is to the right, s&amp;box's to the left.</summary>
	static (Vector3 Min, Vector3 Max) LocalVelocity( EffectOperator o, int min, int max )
	{
		var (a, b) = (o.Vector( min ), o.Vector( max ));
		return (new Vector3( a.X, -b.Y, a.Z ), new Vector3( b.X, -a.Y, b.Z ));
	}

	void Place( EffectOperator o )
	{
		switch ( o.Type )
		{
			case EffectOperatorType.PositionWithinSphereRandom:
				var (localMin, localMax) = LocalVelocity( o, 0x3C, 0x48 );
				Placements.Add( new EffectPlacement
				{
					Kind = EffectPlacementKind.Sphere, Point = o.Int( 0x20 ),
					Distance = new Vector2( o.Float( 0 ), o.Float( 4 ) ), Bias = ToVector( o.Vector( 8 ) ), OneSided = ToVector( o.Vector( 0x14 ) ),
					Speed = new Vector2( o.Float( 0x28 ), o.Float( 0x2C ) ), SpeedExponent = o.Float( 0x30 ),
					InPointSpace = o.Bool( 0x34 ), Min = localMin, Max = localMax,
				} );
				break;
			case EffectOperatorType.PositionWithinBoxRandom:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.Box, Point = o.Int( 0x18 ), Min = ToVector( o.Vector( 0 ) ), Max = ToVector( o.Vector( 0x0C ) ) } );
				break;
			case EffectOperatorType.PositionAlongRing:
				Placements.Add( new EffectPlacement
				{
					Kind = EffectPlacementKind.Ring, Point = o.Int( 0 ), Distance = new Vector2( o.Float( 4 ), o.Float( 8 ) ),
					Speed = new Vector2( o.Float( 0x0C ), o.Float( 0x10 ) ), SpeedExponent = 1, Tilt = new Angles( o.Float( 0x14 ), o.Float( 0x1C ), o.Float( 0x18 ) ),
					Count = o.Bool( 0x20 ) ? o.Float( 0x24 ) > 0 ? o.Float( 0x24 ) : MaxParticles : 0,
				} );
				break;
			case EffectOperatorType.PositionAlongPathRandom:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.PathRandom, Point = o.Int( 4 ), EndPoint = o.Int( 8 ), Distance = new Vector2( 0, o.Float( 0 ) ), Midpoint = o.Float( 0x14 ) } );
				break;
			case EffectOperatorType.PositionAlongPathSequential:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.PathSequential, Point = o.Int( 0 ), EndPoint = o.Int( 4 ), Distance = new Vector2( 0, o.Float( 0x0C ) ), Midpoint = o.Float( 0x10 ), Count = o.Float( 0x18 ) } );
				break;
			case EffectOperatorType.PositionFromParentParticles:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.Parent, Speed = new Vector2( o.Float( 0 ), 0 ), IsRandom = o.Bool( 4 ) } );
				break;
			case EffectOperatorType.PositionModifyOffsetRandom:
				var scale = o.Bool( 0x1D ) ? _radius.Mean : 1;
				Placements.Add( new EffectPlacement
				{
					Kind = EffectPlacementKind.Offset, Point = o.Int( 0x18 ), InPointSpace = o.Bool( 0x1C ),
					Min = ToVector( o.Vector( 0 ) ) * scale, Max = ToVector( o.Vector( 0x0C ) ) * scale,
				} );
				break;
			case EffectOperatorType.PositionModifyWarpRandom:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.Warp, Point = o.Int( 0x18 ), Min = ToVector( o.Vector( 0 ) ), Max = ToVector( o.Vector( 0x0C ) ) } );
				break;
			case EffectOperatorType.VelocityRandom:
				var (min, max) = LocalVelocity( o, 0x0C, 0x18 );
				Placements.Add( new EffectPlacement
				{
					Kind = EffectPlacementKind.Velocity, Point = o.Int( 0 ), Speed = new Vector2( o.Float( 4 ), o.Float( 8 ) ), SpeedExponent = 1,
					InPointSpace = true, Min = min, Max = max,
				} );
				break;
			case EffectOperatorType.VelocityNoise:
				// Noise over time and place, taken as random within its range.
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.Velocity, InPointSpace = o.Bool( 0x50 ), Min = ToVector( o.Vector( 0x28 ) ), Max = ToVector( o.Vector( 0x34 ) ) } );
				break;
			case EffectOperatorType.VelocityInheritFromControlPoint:
				Placements.Add( new EffectPlacement { Kind = EffectPlacementKind.Inherit, Point = o.Int( 0 ), Speed = new Vector2( o.Float( 4 ), 0 ) } );
				break;
		}
	}

	void AddForce( EffectOperator o )
	{
		switch ( o.Type )
		{
			case EffectOperatorType.PullTowardsControlPoint:
				Forces.Add( new EffectForce { Kind = EffectForceKind.Pull, Amount = o.Float( 0 ), Falloff = o.Float( 4 ), Point = o.Int( 8 ) } );
				break;
			case EffectOperatorType.TwistAroundAxis:
				Forces.Add( new EffectForce { Kind = EffectForceKind.Twist, Amount = o.Float( 0 ), Min = ToVector( o.Vector( 4 ) ), InPointSpace = o.Bool( 0x10 ) } );
				break;
			case EffectOperatorType.RandomForce:
				Forces.Add( new EffectForce { Kind = EffectForceKind.Random, Min = ToVector( o.Vector( 0 ) ), Max = ToVector( o.Vector( 0x0C ) ) } );
				break;
			case EffectOperatorType.TurbulentForce:
				// Four layers of noise, of which the strongest is taken.
				var layer = Enumerable.Range( 0, 4 ).MaxBy( i => ToVector( o.Vector( 0x10 + i * 0x0C ) ).Length );
				Forces.Add( new EffectForce { Kind = EffectForceKind.Turbulence, Amount = o.Float( layer * 4 ), Max = ToVector( o.Vector( 0x10 + layer * 0x0C ) ) } );
				break;
			default:
				Drop( o );
				break;
		}
	}

	void AddRender( EffectOperator o )
	{
		switch ( o.Type )
		{
			case EffectOperatorType.RenderSprites:
				var inFrames = o.Bool( 0x0C );
				Renders.Add( new EffectRender( EffectLook.Sprite )
				{
					AnimationSpeed = inFrames ? 0 : o.Float( 0 ), FramesPerSecond = inFrames ? o.Float( 0 ) : 0, FitsLife = o.Bool( 4 ),
					Orientation = o.Int( 8 ), InWorldSpace = o.Int( 0x24 ) < 0,
				} );
				break;
			case EffectOperatorType.RenderSpriteTrail:
				Renders.Add( new EffectRender( EffectLook.Trail ) { AnimationSpeed = o.Float( 0 ), TrailLength = (o.Float( 0x0C ), o.Float( 8 )), TrailFadeIn = o.Float( 4 ) } );
				break;
			case EffectOperatorType.RenderRope:
				Renders.Add( new EffectRender( EffectLook.Rope ) { TexturePerUnit = o.Float( 0x10 ), Scroll = o.Float( 0x18 ) } );
				break;
			case EffectOperatorType.RenderLight:
				Renders.Add( new EffectRender( EffectLook.Light ) { LightBrightness = o.Float( 0 ), LightRadius = o.Float( 8 ) } );
				break;
			case EffectOperatorType.RenderModels:
				Renders.Add( new EffectRender( EffectLook.Model ) { Model = o.Text( 0, 256 ) } );
				break;
			default:
				Drop( o );
				break;
		}
	}

	void Emit( EffectOperator o )
	{
		// The effect starts over, or stops, after a while.
		var restart = Running( _asset.Operators ).FirstOrDefault( r => r.Type == EffectOperatorType.RestartEffect );
		var stop = Running( _asset.Operators ).FirstOrDefault( r => r.Type == EffectOperatorType.StopEffect );
		(float, float) Window( float duration ) => restart is not null ? (MathF.Max( restart.Float( 0 ), 0.02f ), MathF.Max( restart.Float( 4 ), 0.02f ))
			: duration > 0 ? (duration, duration) : stop is not null ? (stop.Float( 0 ), stop.Float( 0 )) : (Forever, Forever);
		var endless = restart is not null || stop is null;

		switch ( o.Type )
		{
			case EffectOperatorType.EmitInstantaneously:
				var least = o.Int( 8 ) >= 0 ? o.Int( 8 ) : o.Int( 0x0C );
				Emissions.Add( new EffectEmission { Start = o.Float( 0 ), Burst = (least, o.Int( 0x0C )), Loops = restart is not null, Duration = restart is null ? default : Window( 0 ) } );
				break;
			case EffectOperatorType.EmitContinuously:
				Emissions.Add( new EffectEmission { Start = o.Float( 0 ), Burst = (_asset.InitialParticles, _asset.InitialParticles), Rate = o.Float( 4 ), Duration = Window( o.Float( 8 ) ), Loops = o.Float( 8 ) <= 0 && endless || restart is not null } );
				break;
			case EffectOperatorType.EmitNoise:
				Emissions.Add( new EffectEmission { Start = o.Float( 0 ), Rate = (o.Float( 0x18 ) + o.Float( 0x1C )) / 2, Duration = Window( o.Float( 4 ) ), Loops = o.Float( 4 ) <= 0 && endless || restart is not null } );
				break;
			case EffectOperatorType.EmitMaintainCount:
				Emissions.Add( new EffectEmission { Start = o.Float( 0 ), Burst = (o.Int( 4 ), o.Int( 4 )), Duration = LivesForever ? default : (MeanLife, MeanLife), Loops = !LivesForever } );
				break;
			case EffectOperatorType.EmitOverDistance:
				Emissions.Add( new EffectEmission { Start = o.Float( 4 ), PerHundredUnits = 100 / MathF.Max( o.Float( 0 ), 0.1f ), Duration = Window( 0 ), Loops = endless } );
				break;
			default:
				Drop( o );
				break;
		}
	}
}
