using System;

namespace ApexMount;

/// <summary>Sounds mixed into one, for the voices of a sound event.</summary>
/// <param name="Samples">The mix, made quieter if it would clip otherwise.</param>
/// <param name="Scale">How much quieter: what to multiply it by to have it as loud as it should be. At least 1.</param>
internal readonly record struct SoundMix( SoundSamples Samples, float Scale )
{
	/// <summary>A sound that's played some times in a row, after a delay in seconds.</summary>
	public readonly record struct Part( SoundSamples Samples, float Gain, float Pitch, float Delay, int Plays );

	/// <summary>Sounds aren't repeated for longer than this many seconds.</summary>
	const float MaxLength = 60;

	/// <param name="loops">It will be played in a loop, so the shorter parts are repeated to the end of the longest.</param>
	public static SoundMix Create( Part[] parts, bool mono, bool loops )
	{
		var rate = parts.Max( p => p.Samples.Rate );
		var channels = mono || parts.All( p => p.Samples.Channels == 1 ) ? 1 : 2;
		var frames = parts.Max( p => Start( p, rate ) + (int)(Length( p, rate ) * (loops ? 1 : Repeats( p ))) );
		var mix = new float[frames * channels];
		foreach ( var part in parts )
		{
			var samples = part.Samples;
			var step = (double)samples.Rate * part.Pitch / rate;
			var start = Start( part, rate );
			// A loop fits a whole number of times, or it would click where the longest starts again.
			if ( loops )
				step = samples.Frames * Math.Max( Math.Round( frames / Length( part, rate ) ), 1 ) / frames;
			var end = loops ? frames : Math.Min( frames, start + (int)(Length( part, rate ) * Repeats( part )) );
			for ( var frame = start; frame < end; frame++ )
			{
				var at = (frame - start) * step % samples.Frames;
				var first = (int)at;
				var second = first + 1 < samples.Frames ? first + 1 : loops ? 0 : first;
				var t = (float)(at - first);
				if ( channels == 1 )
					mix[frame] += part.Gain * Lerp( Mono( samples, first ), Mono( samples, second ), t );
				else
					for ( var c = 0; c < channels; c++ )
						mix[frame * channels + c] += part.Gain * Lerp( Channel( samples, first, c ), Channel( samples, second, c ), t );
			}
		}

		var peak = 1f;
		foreach ( var sample in mix )
			peak = Math.Max( peak, Math.Abs( sample ) );
		if ( peak > 1 )
			for ( var i = 0; i < mix.Length; i++ )
				mix[i] /= peak;
		return new SoundMix( new SoundSamples( mix, channels, rate ), peak );
	}

	static int Start( Part part, int rate ) => (int)(part.Delay * rate);

	/// <summary>How many frames of the mix it takes to play it once.</summary>
	static double Length( Part part, int rate ) => Math.Max( part.Samples.Frames * (double)rate / (part.Samples.Rate * part.Pitch), 1 );

	static int Repeats( Part part ) => Math.Clamp( part.Plays, 1, Math.Max( 1, (int)(MaxLength * part.Samples.Rate * part.Pitch / part.Samples.Frames) ) );

	static float Mono( SoundSamples samples, int frame ) =>
		samples.Channels == 1 ? samples.Data[frame] : (samples.Data[frame * 2] + samples.Data[frame * 2 + 1]) * 0.5f;

	static float Channel( SoundSamples samples, int frame, int channel ) => samples.Data[samples.Channels == 1 ? frame : frame * 2 + channel];

	static float Lerp( float from, float to, float t ) => from + (to - from) * t;
}
