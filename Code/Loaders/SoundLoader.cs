using System;
using System.Buffers.Binary;
using ApexMount.RadAudio;

namespace ApexMount;

/// <summary>
/// Decodes a sound (<see cref="RadAudioDecoder"/>) when it's loaded. s&amp;box only makes sounds on the main thread, so a load on
/// another one decodes the sound, keeps the samples and returns null; the next load on the main thread then has little left to
/// do. A game can so prepare its sounds in the background, with <see cref="ResourceLoader.GetOrCreate()"/>.
/// </summary>
internal sealed class SoundLoader( SoundBank bank, int sound, int language ) : ResourceLoader<GameMount>
{
	readonly record struct Samples( byte[] Data, int Channels, int Rate );

	Samples? _decoded;
	bool _failed;

	protected override object Load()
	{
		if ( _failed || Application.IsHeadless )
			return null;

		try
		{
			_decoded ??= Decode();
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			_failed = true;
			Log.Warning( $"{Path} could not be read: {e.Message}" );
			return null;
		}
		if ( !ThreadSafe.IsMainThread )
			return null;

		var samples = _decoded.Value;
		_decoded = null;
		return SoundFile.FromPcm( Path, samples.Data, new SoundFile.PcmOptions
		{
			Channels = samples.Channels,
			Rate = (uint)samples.Rate,
			Loop = IsLoop( Name ),
		} );
	}

	Samples Decode()
	{
		var decoded = new RadAudioDecoder().Decode( bank.ReadSound( sound, language ), out var info );
		if ( decoded.Length == 0 )
			throw new InvalidDataException( "It has no samples." );
		var channels = Math.Min( info.Channels, 2 );
		if ( info.Channels > 2 )
			decoded = MixToStereo( decoded, info.Channels );

		var data = new byte[decoded.Length * 2];
		for ( var i = 0; i < decoded.Length; i++ )
			BinaryPrimitives.WriteInt16LittleEndian( data.AsSpan( i * 2 ), (short)MathF.Round( decoded[i] * short.MaxValue ) );
		return new Samples( data, channels, info.SampleRate );
	}

	/// <summary>
	/// s&amp;box plays one or two channels. The game's sounds have 4 (front and back), 6 (with center and bass after the front) or 8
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

	/// <summary>
	/// Whether a sound loops as a whole. Its data doesn't say in a way that's understood, so this goes by its name: one of the
	/// name's parts is "lp" or ends in "loop". Not when another says that it's how the loop starts or ends, or gives the frame of a
	/// looping animation it belongs to ("fr106").
	/// </summary>
	static bool IsLoop( string name )
	{
		var parts = name.ToLowerInvariant().Split( '_', '-', ' ' );
		return parts.Any( x => x == "lp" || x.EndsWith( "loop" ) ) && !parts.Any( x => x is "start" or "begin" or "intro" or "in"
			or "end" or "stop" or "out" or "outro" or "tail" || (x.Length > 2 && x.StartsWith( "fr" ) && char.IsAsciiDigit( x[2] )) );
	}
}
