using System;
using System.Buffers.Binary;
using ApexMount.RadAudio;

namespace ApexMount;

/// <summary>A decoded sound of one or two channels, which is what s&amp;box plays. Interleaved, from -1 to 1.</summary>
internal sealed record SoundSamples( float[] Data, int Channels, int Rate )
{
	public int Frames => Data.Length / Channels;

	public static SoundSamples Decode( SoundBank bank, int sound, int language )
	{
		var decoded = new RadAudioDecoder().Decode( bank.ReadSound( sound, language ), out var info );
		if ( decoded.Length == 0 )
			throw new InvalidDataException( "It has no samples." );
		return info.Channels > 2
			? new SoundSamples( MixToStereo( decoded, info.Channels ), 2, info.SampleRate )
			: new SoundSamples( decoded, info.Channels, info.SampleRate );
	}

	/// <summary>As 16 bit samples.</summary>
	public byte[] ToPcm( float gain = 1 )
	{
		var pcm = new byte[Data.Length * 2];
		for ( var i = 0; i < Data.Length; i++ )
			BinaryPrimitives.WriteInt16LittleEndian( pcm.AsSpan( i * 2 ), (short)MathF.Round( Math.Clamp( Data[i] * gain, -1f, 1f ) * short.MaxValue ) );
		return pcm;
	}

	/// <summary>
	/// The game's sounds have 4 (front and back), 6 (with center and bass after the front) or 8 channels
	/// (with side ones too), each pair left then right. As usual for a mix to stereo, the center and the ones behind are added
	/// 3 dB quieter and the bass channel is left out. Made quieter as a whole if that would clip.
	/// </summary>
	static float[] MixToStereo( float[] samples, int channels )
	{
		const float quieter = 0.7071f;
		var count = samples.Length / channels;
		var mixed = new float[count * 2];
		var peak = 1f;
		for ( var i = 0; i < count; i++ )
		{
			var frame = samples.AsSpan( i * channels, channels );
			float left = frame[0], right = frame[1];
			var surround = 2;
			if ( channels > 4 )
			{
				left += frame[2] * quieter;
				right += frame[2] * quieter;
				surround = 4;
			}
			for ( var c = surround; c + 1 < channels; c += 2 )
			{
				left += frame[c] * quieter;
				right += frame[c + 1] * quieter;
			}
			mixed[i * 2] = left;
			mixed[i * 2 + 1] = right;
			peak = MathF.Max( peak, MathF.Max( MathF.Abs( left ), MathF.Abs( right ) ) );
		}
		for ( var i = 0; i < mixed.Length; i++ )
			mixed[i] /= peak;
		return mixed;
	}
}
