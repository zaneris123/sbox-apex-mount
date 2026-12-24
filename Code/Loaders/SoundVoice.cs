using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A voice of a sound event as loud and as high as it is without a game that runs: what depends on the game's variables is taken
/// for a full magazine, someone standing still and so on.
/// </summary>
internal sealed class SoundVoice
{
	/// <summary>dB from which on a voice counts as silent.</summary>
	const float Silent = -60, Loudest = 24;

	readonly MilesVoice _voice;
	readonly bool _full;
	readonly int _loopsFrom;

	/// <param name="full">Take variables that aren't known at their highest instead of at 0.</param>
	/// <param name="loopsFrom">How often it has to be played in a row to count as a loop.</param>
	SoundVoice( MilesVoice voice, bool full, int loopsFrom )
	{
		_voice = voice;
		_full = full;
		_loopsFrom = loopsFrom;
	}

	/// <summary>
	/// Those of an event's voices that are heard. If some go on until they're stopped, only these: the event is a loop then, and
	/// the others would come again each time around.
	/// </summary>
	/// <param name="name">The event's name. Guns' loops are played 2 or 40 times, not forever: longer than anyone fires. That they're loops is in the name.</param>
	/// <param name="only">Just this one of them, if it's heard, to be played apart from the others. Otherwise they'll be one sound: in a loop, that
	/// includes the voices that are played once since they're long enough.</param>
	public static SoundVoice[] Select( IReadOnlyList<MilesVoice> voices, string name, int? only = null )
	{
		var loopsFrom = !IsLoop( name ) ? int.MaxValue : only is null ? 1 : 2;
		var heard = Heard( false );
		// Silent while standing still, for example.
		if ( heard.Length == 0 )
			heard = Heard( true );
		if ( only is { } number )
			return heard.Where( v => v._voice == voices[number] ).ToArray();
		return heard.Any( v => v.Loops ) ? heard.Where( v => v.Loops ).ToArray() : heard;

		SoundVoice[] Heard( bool full ) => voices.Select( v => new SoundVoice( v, full, loopsFrom ) ).Where( v => v.IsHeard ).ToArray();
	}

	static bool IsLoop( string name )
	{
		name = name.ToLowerInvariant();
		var at = name.IndexOf( "loop" );
		return at < 0 ? name.EndsWith( "_lp" ) || name.Contains( "_lp_" )
			: name[(at + 4)..].TrimStart( '_' ) is var rest && !rest.StartsWith( "end" ) && !rest.StartsWith( "start" ) && !rest.StartsWith( "stop" );
	}

	public IReadOnlyList<int> Sounds => _voice.Sounds;
	public bool Loops => _voice.Plays <= 0 || _voice.Plays >= _loopsFrom || Pause is { Max: <= 0 };

	/// <summary>How many seconds after it ended it starts again. Null when it doesn't.</summary>
	public (float Min, float Max)? Pause => _voice.Pause is { } pause ? (Math.Max( pause.Min, 0 ) / 1000, Math.Max( pause.Max, 0 ) / 1000) : null;

	public int Plays => _voice.Plays;
	public bool HasFalloff => _voice.Falloff is not null;

	/// <summary>In seconds.</summary>
	public float Delay => Math.Max( Sum( _voice.Delay, 0 ) is var d ? (d.Min + d.Max) / 2 : 0, 0 ) / 1000;

	/// <summary>Whether it isn't the same each time.</summary>
	public bool Varies => Sounds.Count > 1 || _voice.Volume.Concat( _voice.Pitch ).Any( v => v.Min != v.Max );

	/// <summary>The distance after which its loudness doesn't change. 0 when it's the same everywhere.</summary>
	public float FalloffEnd
	{
		get
		{
			var end = _voice.Falloff is { } falloff && _voice.DistanceScale > 0 ? falloff.X[^1] / _voice.DistanceScale : 0;
			foreach ( var value in _voice.Volume )
				if ( value.Curve is { } curve && IsDistance( curve.Variable ) )
					end = Math.Max( end, curve.X[^1] );
			return end;
		}
	}

	bool IsHeard => _voice.Falloff is null && FalloffEnd == 0
		? Level( 0 ).Max > Silent
		: Enumerable.Range( 0, 50 ).Any( i => Level( FalloffEnd * i / 50 ).Max > Silent );

	/// <summary>How loud it is on average at a distance. 1 is as loud as it's recorded.</summary>
	public float Gain( float distance ) => GainRange( distance ) is var g ? (g.Min + g.Max) / 2 : 0;

	public (float Min, float Max) GainRange( float distance )
	{
		var (min, max) = Level( distance );
		return (ToGain( min ), ToGain( max ));

		static float ToGain( float level ) => level <= Silent ? 0 : MathF.Pow( 10, Math.Min( level, Loudest ) / 20 );
	}

	/// <summary>How fast it's played at a distance. 1 is as it's recorded.</summary>
	public (float Min, float Max) Pitch( float distance )
	{
		var (min, max) = Sum( _voice.Pitch, distance );
		return (ToRatio( min ), ToRatio( max ));

		float ToRatio( float semitones ) => Math.Clamp( _voice.PitchRatio * MathF.Pow( 2, semitones / 12 ), 0.05f, 16 );
	}

	/// <summary>In dB.</summary>
	(float Min, float Max) Level( float distance )
	{
		var (min, max) = Sum( _voice.Volume, distance );
		var level = 20 * MathF.Log10( Math.Max( _voice.Gain, 1e-5f ) ) + (_voice.Falloff?.At( distance * _voice.DistanceScale ) ?? 0);
		return (min + level, max + level);
	}

	(float Min, float Max) Sum( IReadOnlyList<MilesValue> values, float distance )
	{
		float min = 0, max = 0;
		foreach ( var value in values )
		{
			var curve = value.Curve?.At( Variable( value.Curve, distance ) ) ?? 0;
			min += Math.Min( value.Min, value.Max ) + curve;
			max += Math.Max( value.Min, value.Max ) + curve;
		}
		return (min, max);
	}

	float Variable( MilesCurve curve, float distance ) => curve.Variable switch
	{
		var name when IsDistance( name ) => distance,
		"AmmoClipPct" => 100,
		"ModelScale" or "WindSpeedMultiplier" => 1,
		// How long ago it started, in ms: past the fade.
		"FadeInTime" => curve.X[^1],
		_ => _full ? curve.X[^1] : 0,
	};

	static bool IsDistance( string name ) => name is null || name.StartsWith( "ManualDistance" );
}
