using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// One number of an effect's particles (radius, alpha, ...): a random value each starts with, and what the operators make of it
/// over its life. s&amp;box draws the same as a curve between two, picked by the particle's own random number.
/// </summary>
internal sealed class EffectTrack
{
	readonly record struct Step( EffectOutput Output, Func<float, float, float?> Value );

	readonly List<Step> _steps = [];
	readonly SortedSet<float> _times = [];
	float _min, _max;

	public EffectTrack( float value ) => _min = _max = value;

	public EffectTrack Copy()
	{
		var copy = new EffectTrack( 0 ) { _min = _min, _max = _max };
		copy._steps.AddRange( _steps );
		return copy;
	}

	/// <summary>The average it starts with.</summary>
	public float Mean => (_min + _max) / 2;
	public float Max => MathF.Max( _min, _max );

	public void SetInitial( float min, float max, float exponent = 1 )
	{
		(_min, _max) = (min, max);
		// A power of the random number crowds the values at one end; s&box's curves have none, so the range is narrowed to one
		// with the same average.
		exponent = MathF.Max( exponent, 0 );
		var mean = 1 / (1 + exponent);
		if ( mean < 0.5f )
			_max = min + (max - min) * 2 * mean;
		else
			_min = max - (max - min) * 2 * (1 - mean);
	}

	public void ScaleInitial( float min, float max ) => (_min, _max) = (_min * min, _max * max);

	/// <summary>
	/// Adds an operator. <paramref name="value"/> gives its value from the share of the life that's over and what the particle
	/// started with, or null when it does nothing then.
	/// </summary>
	/// <param name="times">Where its curve has corners.</param>
	public void Add( EffectOutput output, Func<float, float, float?> value, params ReadOnlySpan<float> times )
	{
		_steps.Add( new Step( output, value ) );
		foreach ( var time in times )
			if ( time is > 0 and < 1 )
				_times.Add( time );
	}

	public float Evaluate( float life, float initial )
	{
		var result = initial;
		foreach ( var step in _steps )
			if ( step.Value( life, initial ) is { } value )
				result = step.Output switch
				{
					EffectOutput.ScaleInitial => initial * value,
					EffectOutput.AddInitial => initial + value,
					EffectOutput.ScaleCurrent => result * value,
					EffectOutput.AddCurrent => result + value,
					_ => value,
				};
		return result;
	}

	/// <summary>The value over life as s&amp;box has it.</summary>
	/// <param name="convert">From the game's unit to s&amp;box's.</param>
	/// <param name="share">How much of the s&amp;box particle's life the operators run over; it keeps the last value after.</param>
	/// <param name="factor">Another one it's multiplied by, of which the average is taken.</param>
	public ParticleFloat Build( Func<float, float> convert, float share = 1, EffectTrack factor = null )
	{
		if ( factor is not null )
		{
			Add( EffectOutput.ScaleCurrent, ( life, _ ) => factor.Evaluate( life, factor.Mean ), [.. factor._times] );
			var product = Build( convert, share );
			_steps.RemoveAt( _steps.Count - 1 );
			return product;
		}
		if ( _steps.Count == 0 )
			return _min == _max ? convert( _min ) : new ParticleFloat( convert( _min ), convert( _max ) );

		var a = ToCurve( _min, convert, share );
		if ( _min == _max )
			return new ParticleFloat { Type = ParticleFloat.ValueType.Curve, Evaluation = ParticleFloat.EvaluationType.Life, CurveA = a };
		return new ParticleFloat { Type = ParticleFloat.ValueType.CurveRange, Evaluation = ParticleFloat.EvaluationType.Life, CurveA = a, CurveB = ToCurve( _max, convert, share ) };
	}

	Curve ToCurve( float initial, Func<float, float> convert, float share )
	{
		const int samples = 16;
		const float corner = 0.0005f;
		var times = new SortedSet<float>( Enumerable.Range( 0, samples + 1 ).Select( i => i / (float)samples ) );
		foreach ( var time in _times )
		{
			// Both sides of a corner, as a value can jump there.
			times.Add( MathF.Max( 0, time - corner ) );
			times.Add( time );
		}

		var points = new List<(float Time, float Value)>();
		foreach ( var time in times )
		{
			var point = (time, convert( Evaluate( MathF.Min( time, 1 - corner ), initial ) ));
			// Points in line with the two before them add nothing.
			if ( points.Count > 1 && IsBetween( points[^2], points[^1], point ) )
				points[^1] = point;
			else
				points.Add( point );
		}
		if ( share < 1 )
			points = [.. points.Select( p => (p.Time * share, p.Value) ), (1, points[^1].Value)];
		return new Curve( points.Select( p => new Curve.Frame( p.Time, p.Value ) { Mode = Curve.HandleMode.Linear } ) );
	}

	static bool IsBetween( (float Time, float Value) a, (float Time, float Value) middle, (float Time, float Value) b )
	{
		var expected = a.Value + (b.Value - a.Value) * (middle.Time - a.Time) / (b.Time - a.Time);
		return MathF.Abs( expected - middle.Value ) <= 0.004f * MathF.Max( MathF.Abs( middle.Value ), 0.01f );
	}
}
