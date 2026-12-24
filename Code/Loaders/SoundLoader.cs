using System;

namespace ApexMount;

/// <summary>
/// Decodes a sound (<see cref="SoundSamples"/>) when it's loaded. s&amp;box only makes sounds on the main thread, so a load on
/// another one decodes the sound, keeps the samples and returns null; the next load on the main thread then has little left to
/// do. A game can so prepare its sounds in the background, with <see cref="ResourceLoader.GetOrCreate()"/>.
/// </summary>
internal sealed class SoundLoader( SoundBank bank, int sound, int language ) : ResourceLoader<GameMount>
{
	(byte[] Pcm, int Channels, int Rate)? _decoded;
	bool _failed;

	protected override object Load()
	{
		if ( _failed || Application.IsHeadless )
			return null;

		try
		{
			_decoded ??= SoundSamples.Decode( bank, sound, language ) is var samples ? (samples.ToPcm(), samples.Channels, samples.Rate) : null;
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			_failed = true;
			Log.Warning( $"{Path} could not be read: {e.Message}" );
			return null;
		}
		if ( !ThreadSafe.IsMainThread )
			return null;

		var (pcm, channels, rate) = _decoded.Value;
		_decoded = null;
		return SoundFile.FromPcm( Path, pcm, new SoundFile.PcmOptions
		{
			Channels = channels,
			Rate = (uint)rate,
			Loop = IsLoop( Name ),
		} );
	}

	/// <summary>
	/// Whether a sound loops as a whole. Only the events that play it say, and may differ, so this goes by its name: one of the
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
