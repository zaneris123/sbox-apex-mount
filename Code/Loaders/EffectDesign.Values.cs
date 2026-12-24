using System;
using ApexMount.Formats;

namespace ApexMount;

// The operators that change a number or the color of the particles as they age.
partial class EffectDesign
{
	/// <summary>
	/// How far away the player is taken to be by operators that make things larger or fade them by it. They run on the
	/// player's own position in the game, which a mounted effect doesn't know.
	/// </summary>
	const float PlayerDistance = 500;

	static float Between( float value, float from, float to ) => from == to ? (value >= to ? 1 : 0) : Math.Clamp( (value - from) / (to - from), 0, 1 );
	static float Remap( float value, float inMin, float inMax, float outMin, float outMax ) => float.Lerp( outMin, outMax, Between( value, inMin, inMax ) );
	static float Ease( float t ) => t * t * (3 - 2 * t);

	void FadeIn( float end )
	{
		if ( end > 0 )
			_alpha.Add( EffectOutput.ScaleInitial, ( life, _ ) => life < end ? Ease( life / end ) : null, end / 2, end );
	}

	void FadeOut( float duration )
	{
		var start = 1 - Math.Clamp( duration, 0, 1 );
		if ( start < 1 )
			_alpha.Add( EffectOutput.ScaleInitial, ( life, _ ) => life > start ? 1 - Ease( Between( life, start, 1 ) ) : null, start, (1 + start) / 2 );
	}

	void FadeAndDecay( EffectOperator o )
	{
		float startAlpha = o.Float( 0 ), endAlpha = o.Float( 4 ), startIn = o.Float( 8 ), endIn = o.Float( 0x0C ), startOut = o.Float( 0x10 ), endOut = o.Float( 0x14 );
		_alpha.Add( EffectOutput.ScaleInitial, ( life, _ ) =>
			life < endIn && endIn > startIn ? float.Lerp( startAlpha, 1, Ease( Between( life, startIn, endIn ) ) )
			: life > startOut && endOut > startOut ? float.Lerp( 1, endAlpha, Ease( Between( life, startOut, endOut ) ) ) : 1,
			startIn, endIn, startOut, endOut );
	}

	void ScaleRadius( EffectOperator o )
	{
		float start = o.Float( 0 ), end = o.Float( 4 ), from = o.Float( 8 ), to = o.Float( 0x0C ), bias = o.Float( 0x14 );
		var ease = o.Bool( 0x10 );
		_radius.Add( EffectOutput.ScaleInitial, ( life, _ ) =>
		{
			if ( life < start || end <= start )
				return null;
			var t = Between( life, start, end );
			t = ease ? Ease( t ) : bias is <= 0 or 0.5f ? t : t / ((1 / bias - 2) * (1 - t) + 1);
			return float.Lerp( from, to, t );
		}, start, end );
	}

	void Graph( EffectOperator o )
	{
		const int count = 16;
		var points = new List<(float Time, float Value)>( count ) { (o.Float( 0 ), o.Float( 4 )) };
		for ( var i = 1; i < count && o.Float( i * 8 ) > points[^1].Time; i++ )
			points.Add( (o.Float( i * 8 ), o.Float( i * 8 + 4 )) );
		float low = o.Float( 0x98 ), high = o.Float( 0x9C );
		if ( Track( o.Int( 0x8C ) ) is not { } track )
		{
			Drop( o, $"field {o.Int( 0x8C )}" );
			return;
		}
		// Angles are set in radians.
		var output = (EffectOutput)o.Int( 0x90 );
		if ( (EffectField)o.Int( 0x8C ) is EffectField.Rotation or EffectField.Yaw && output is EffectOutput.Set or EffectOutput.AddInitial or EffectOutput.AddCurrent )
			(low, high) = (low.RadianToDegree(), high.RadianToDegree());

		float Value( float time )
		{
			var next = points.FindIndex( p => p.Time >= time );
			var value = next < 0 ? points[^1].Value : next == 0 ? points[0].Value
				: float.Lerp( points[next - 1].Value, points[next].Value, Between( time, points[next - 1].Time, points[next].Time ) );
			return float.Lerp( low, high, value );
		}

		var seconds = o.Float( 0x84 );
		if ( o.Bool( 0x88 ) || seconds <= 0 )
		{
			track.Add( output, ( life, _ ) => Value( life ), [.. points.Select( p => p.Time )] );
			return;
		}
		var loops = o.Bool( 0x80 );
		if ( LivesForever && loops )
		{
			// It pulses for good. s&box's curves run once over the life, so it stays at the average.
			var average = Enumerable.Range( 0, 32 ).Average( i => Value( i / 31f ) );
			track.Add( output, ( _, _ ) => average );
			Drop( o, "pulses for good" );
			return;
		}
		var times = points.Select( p => p.Time * seconds / MeanLife );
		if ( loops )
			times = Enumerable.Range( 0, Math.Clamp( (int)(MeanLife / seconds) + 1, 1, 8 ) ).SelectMany( i => points.Select( p => (p.Time + i) * seconds / MeanLife ) );
		track.Add( output, ( life, _ ) => life * MeanLife / seconds is var t && loops ? Value( t - MathF.Floor( t ) ) : Value( t ), [.. times] );
	}

	void Ramp( EffectOperator o )
	{
		if ( Track( o.Int( 0 ) ) is not { } track )
		{
			Drop( o, $"field {o.Int( 0 )}" );
			return;
		}
		float rate = o.Float( 4 ), start = o.Float( 8 ), end = MathF.Min( o.Float( 0x0C ), 1 );
		track.Add( EffectOutput.AddCurrent, ( life, _ ) => rate * MeanLife * Math.Clamp( life - start, 0, MathF.Max( end - start, 0 ) ), start, end );
	}

	void LerpInitial( EffectOperator o )
	{
		if ( Track( o.Int( 8 ) ) is not { } track )
		{
			Drop( o, $"field {o.Int( 8 )}" );
			return;
		}
		float start = o.Float( 0 ), end = o.Float( 4 ), target = o.Float( 0x0C );
		track.Add( EffectOutput.Set, ( life, initial ) => life < start ? null : float.Lerp( initial, target, Between( life, start, end ) ), start, end );
	}

	static EffectOutput Scaling( EffectOperator o, int flags ) =>
		o.Bool( flags ) ? EffectOutput.ScaleInitial : o.Bool( flags + 1 ) ? EffectOutput.ScaleCurrent : EffectOutput.Set;

	void RemapAge( EffectOperator o )
	{
		var input = (EffectField)o.Int( 0 );
		if ( Track( o.Int( 0x0C ) ) is not { } track || (input != EffectField.CreationTime && Track( o.Int( 0 ) ) is null) )
		{
			Drop( o, $"field {o.Int( 0 )} to {o.Int( 0x0C )}" );
			return;
		}
		float inMin = o.Float( 4 ), inMax = o.Float( 8 ), outMin = o.Float( 0x10 ), outMax = o.Float( 0x14 );
		if ( input == EffectField.CreationTime )
			track.Add( Scaling( o, 0x18 ), ( life, _ ) => Remap( life * MeanLife, inMin, inMax, outMin, outMax ), inMin / MeanLife, inMax / MeanLife );
		else
		{
			// As it is by now: later operators don't count, and it can be the one written.
			var from = Track( o.Int( 0 ) ).Copy();
			track.Add( Scaling( o, 0x18 ), ( life, _ ) => Remap( from.Evaluate( life, from.Mean ), inMin, inMax, outMin, outMax ) );
		}
	}

	void RemapInitial( EffectOperator o )
	{
		var input = (EffectField)o.Int( 0 );
		if ( Track( o.Int( 4 ) ) is not { } track || (input != EffectField.CreationTime && Track( o.Int( 0 ) ) is null) )
		{
			Drop( o, $"field {o.Int( 0 )} to {o.Int( 4 )}" );
			return;
		}
		// By when it was made, the range over all of them; else what the average one has.
		var (min, max) = (o.Float( 0x10 ), o.Float( 0x14 ));
		if ( input != EffectField.CreationTime )
			min = max = Remap( Track( o.Int( 0 ) ).Mean, o.Float( 8 ), o.Float( 0x0C ), min, max );
		else if ( _asset.Emitters.All( e => e.Type == EffectOperatorType.EmitInstantaneously ) )
			max = min;
		if ( o.Bool( 0x20 ) )
			track.ScaleInitial( min, max );
		else
			track.SetInitial( min, max );
	}

	/// <summary>Something that depends on how far a particle or a control point is from another.</summary>
	void RemapDistance( EffectOperator o, int point, int? other, int flags )
	{
		if ( Track( o.Int( 8 ) ) is not { } track )
		{
			Drop( o, $"field {o.Int( 8 )}" );
			return;
		}
		// From its own particles to a point: they're made there and move away, which is what these are for, so all the way.
		var distance = FollowsPlayer( point ) || (other is { } o1 && FollowsPlayer( o1 )) ? PlayerDistance
			: other is { } o2 ? Distance( PointPosition( point ), PointPosition( o2 ) ) : o.Float( 4 );
		var value = Remap( distance, o.Float( 0 ), o.Float( 4 ), o.Float( 0x0C ), o.Float( 0x10 ) );
		// One that would then never be seen, though it doesn't get that far on its own, as dust that fades out 3200 units away.
		if ( value == 0 && other is null && point == 0 && !FollowsPlayer( point ) && FurthestTravel() < o.Float( 0 ) )
			value = o.Float( 0x0C );
		track.Add( Scaling( o, flags ), ( _, _ ) => value );
		Drop( o, "fixed distance" );
	}

	/// <summary>How far from the effect its particles can get by where they start and how fast, without forces. Infinite if that depends on something else.</summary>
	float FurthestTravel()
	{
		float start = 0, speed = 0;
		foreach ( var place in Placements )
		{
			var most = MathF.Max( place.Min.Length, place.Max.Length );
			switch ( place.Kind )
			{
				case EffectPlacementKind.Sphere or EffectPlacementKind.Ring:
					start += place.Distance.y;
					speed += MathF.Max( MathF.Abs( place.Speed.x ), MathF.Abs( place.Speed.y ) ) + most;
					break;
				case EffectPlacementKind.Velocity:
					speed += MathF.Max( MathF.Abs( place.Speed.x ), MathF.Abs( place.Speed.y ) ) + most;
					break;
				case EffectPlacementKind.Box or EffectPlacementKind.Offset:
					start += most;
					break;
				case EffectPlacementKind.Warp:
					start *= MathF.Max( most, 1 );
					break;
				default:
					return float.PositiveInfinity;
			}
		}
		return LivesForever && speed > 0 ? float.PositiveInfinity : start + speed * _life.Max;
	}

	/// <summary>
	/// One axis of a control point as a number: where the effect puts it, else the far end of its range, as those the game sets
	/// mostly turn something up from nothing. Ranges over any position are something else, and at 0.
	/// </summary>
	void RemapPoint( EffectOperator o, int point, int axis, int range, int field, int output )
	{
		const float largest = 255;
		if ( Track( o.Int( field ) ) is not { } track )
		{
			Drop( o, $"field {o.Int( field )}" );
			return;
		}
		var set = FindPoint( o.Int( point ) )?.Position;
		if ( set is null )
			Drop( o, "set by the game" );
		var value = set is var (x, y, z) ? o.Int( axis ) switch { 0 => x, 1 => y, _ => z } : o.Float( range + 4 ) <= largest ? o.Float( range + 4 ) : 0;
		value = Remap( value, o.Float( range ), o.Float( range + 4 ), o.Float( output ), o.Float( output + 4 ) );
		track.Add( Scaling( o, 0x24 ), ( _, _ ) => value );
	}

	/// <summary>What the parent's particles have: the average one's, as it isn't known which.</summary>
	void Inherit( EffectOperator o, int field, float scale )
	{
		if ( _parent is null )
			return;
		if ( (EffectField)field == EffectField.Color )
		{
			_color = _parent._color;
			_colorFade = _parent._colorFade;
		}
		else if ( Track( field ) is { } track )
			track.SetInitial( _parent.Track( field ).Mean * scale, _parent.Track( field ).Mean * scale );
		else
			Drop( o, $"field {field}" );
	}

	static float Distance( (float X, float Y, float Z) a, (float X, float Y, float Z) b ) =>
		MathF.Sqrt( (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z) );

	static void Turn( EffectOperator o, EffectTrack spin )
	{
		// Source turns the degrees into radians and then takes them for whole turns.
		const float turns = MathF.Tau;
		float rate = o.Float( 0 ) * turns, stop = o.Float( 4 ), min = MathF.Abs( o.Float( 8 ) ) * turns;
		if ( stop <= 0 )
			spin.Add( EffectOutput.AddCurrent, ( _, _ ) => rate );
		else
			spin.Add( EffectOutput.AddCurrent, ( life, _ ) => rate * MathF.Max( 0, 1 - life / stop ) is var r && MathF.Abs( r ) < min ? min * MathF.Sign( rate ) : r, stop );
	}

	void ColorFromPoint( EffectOperator o )
	{
		if ( (EffectField)o.Int( 0x24 ) != EffectField.Color )
		{
			Drop( o, $"field {o.Int( 0x24 )}" );
			return;
		}
		var point = o.Int( 8 );
		if ( FindPoint( point ) is not { } set )
		{
			// The game puts a color there. Until someone does, it's the effect's own.
			ColorPoint = point;
			return;
		}
		var (inMin, inMax, outMin, outMax) = (o.Vector( 0x0C ), o.Vector( 0x18 ), o.Vector( 0x28 ), o.Vector( 0x34 ));
		var r = Remap( set.Position.X, inMin.X, inMax.X, outMin.X, outMax.X );
		var g = Remap( set.Position.Y, inMin.Y, inMax.Y, outMin.Y, outMax.Y );
		var b = Remap( set.Position.Z, inMin.Z, inMax.Z, outMin.Z, outMax.Z );
		var brightest = MathF.Max( 1, MathF.Max( r, MathF.Max( g, b ) ) );
		uint Byte( float v ) => (uint)Math.Clamp( v / brightest * 255, 0, 255 );
		var color = new EffectColor( Byte( r ) | Byte( g ) << 8 | Byte( b ) << 16 | 0xFF000000 );
		_color = (color, color);
		_brightness.ScaleInitial( brightest, brightest );
	}

	static Color ToColor( EffectColor color ) => new( color.R, color.G, color.B, 1 );

	/// <summary>The color over a particle's life, linear. The alpha is separate.</summary>
	public ParticleGradient Color
	{
		get
		{
			if ( _colorFade is not { } fade || fade.End <= fade.Start )
				return _color.A == _color.B ? ToColor( _color.A ) : new ParticleGradient
				{
					Type = ParticleGradient.ValueType.Range,
					Evaluation = ParticleGradient.EvaluationType.Particle,
					ConstantA = ToColor( _color.A ),
					ConstantB = ToColor( _color.B ),
				};

			// Fades from the color between the two each particle could have.
			const int steps = 8;
			var from = global::Color.Lerp( ToColor( _color.A ), ToColor( _color.B ), 0.5f );
			var frames = Enumerable.Range( 0, steps + 1 ).Select( i =>
			{
				var t = i / (float)steps;
				return new Gradient.ColorFrame( Math.Clamp( float.Lerp( fade.Start, fade.End, t ) * Share, 0, 1 ), global::Color.Lerp( from, ToColor( fade.Color ), fade.Ease ? Ease( t ) : t ) );
			} );
			return new ParticleGradient
			{
				Type = ParticleGradient.ValueType.Gradient,
				Evaluation = ParticleGradient.EvaluationType.Life,
				GradientA = new Gradient( frames.ToArray() ),
			};
		}
	}
}
