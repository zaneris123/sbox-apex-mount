using System;

namespace ApexMount.RadAudio;

/// <summary>Turns a frame's coefficients into samples: an inverse MDCT and its overlapping windows.</summary>
internal sealed class RadAudioTransform
{
	/// <summary>The coefficients of a long and of a short frame.</summary>
	public const int Long = 1024;
	public const int Short = 128;

	/// <summary>The factors of a transform: those of its FFT, and the turns before and after it.</summary>
	sealed class Factors
	{
		public readonly float[] Cos, Sin, TurnCos, TurnSin;

		public Factors( int size )
		{
			Cos = new float[size];
			Sin = new float[size];
			TurnCos = new float[size];
			TurnSin = new float[size];
			for ( var i = 0; i < size; i++ )
			{
				double angle = -2 * Math.PI * i / size, turn = -Math.PI * (4 * i + 1) / (8.0 * size);
				Cos[i] = (float)Math.Cos( angle );
				Sin[i] = (float)Math.Sin( angle );
				TurnCos[i] = (float)Math.Cos( turn );
				TurnSin[i] = (float)Math.Sin( turn );
			}
		}
	}

	static readonly Factors LongFactors = new( Long / 2 ), ShortFactors = new( Short / 2 );
	static readonly float[] LongSlope = CreateSlope( Long ), ShortSlope = CreateSlope( Short );

	readonly float[] _re = new float[Long / 2], _im = new float[Long / 2];

	/// <summary>The rising half of a window.</summary>
	static float[] CreateSlope( int size )
	{
		var slope = new float[size];
		for ( var i = 0; i < size; i++ )
		{
			var s = Math.Sin( Math.PI * (i + 0.5) / (2 * size) );
			slope[i] = (float)Math.Sin( Math.PI / 2 * s * s );
		}
		return slope;
	}

	/// <summary>A DCT-IV in place, through a complex FFT of half its size.</summary>
	public void Transform( float[] x, int size )
	{
		var half = size / 2;
		var factors = size == Long ? LongFactors : ShortFactors;
		float[] turnCos = factors.TurnCos, turnSin = factors.TurnSin, re = _re, im = _im;
		for ( var i = 0; i < half; i++ )
		{
			float a = x[2 * i], b = x[size - 1 - 2 * i];
			re[i] = a * turnCos[i] - b * turnSin[i];
			im[i] = a * turnSin[i] + b * turnCos[i];
		}

		Fft( half, factors );

		for ( var i = 0; i < half; i++ )
		{
			x[2 * i] = re[i] * turnCos[i] - im[i] * turnSin[i];
			x[size - 1 - 2 * i] = -(re[i] * turnSin[i] + im[i] * turnCos[i]);
		}
	}

	void Fft( int size, Factors factors )
	{
		float[] re = _re, im = _im;
		for ( int i = 1, j = 0; i < size; i++ )
		{
			var bit = size >> 1;
			for ( ; (j & bit) != 0; bit >>= 1 )
				j ^= bit;
			j ^= bit;
			if ( i < j )
			{
				(re[i], re[j]) = (re[j], re[i]);
				(im[i], im[j]) = (im[j], im[i]);
			}
		}

		for ( var span = 2; span <= size; span <<= 1 )
		{
			var step = size / span;
			for ( var k = 0; k < span / 2; k++ )
			{
				float cos = factors.Cos[k * step], sin = factors.Sin[k * step];
				for ( var i = k; i < size; i += span )
				{
					var j = i + span / 2;
					float a = re[j] * cos - im[j] * sin, b = re[j] * sin + im[j] * cos;
					re[j] = re[i] - a;
					im[j] = im[i] - b;
					re[i] += a;
					im[i] += b;
				}
			}
		}
	}

	/// <summary>
	/// Adds a transformed frame of <paramref name="size"/> to a channel, centered on a time. Each of its sides fades over the
	/// shorter of the two frames that meet there.
	/// </summary>
	public static void Overlap( float[] output, int channel, int channels, float[] x, int time, int size, int fadeIn, int fadeOut )
	{
		int half = size / 2, samples = output.Length / channels;
		var gain = (float)(Math.Sqrt( 2.0 / size ) / 32768);
		float[] rise = fadeIn == Long ? LongSlope : ShortSlope, fall = fadeOut == Long ? LongSlope : ShortSlope;
		int riseAt = half - fadeIn / 2, fallAt = size + half - fadeOut / 2;
		var end = Math.Min( fallAt + fadeOut, samples - time + size );
		for ( var i = Math.Max( riseAt, size - time ); i < end; i++ )
		{
			var window = i < riseAt + fadeIn ? rise[i - riseAt] : i < fallAt ? 1 : fall[fadeOut - 1 - (i - fallAt)];
			// The transform gives half of the frame's samples; the others mirror them.
			var value = i < half ? x[half + i]
				: i < size + half ? -x[size + half - 1 - i]
				: -x[i - size - half];
			output[(time - size + i) * channels + channel] += value * window * gain;
		}
	}
}
