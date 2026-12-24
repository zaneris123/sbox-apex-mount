using System;
using System.Threading.Tasks;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Makes an s&amp;box sound event of one of the game's (<see cref="MilesEvent"/>), or of one of its voices. An s&amp;box event plays
/// one sound at a time, so the voices are mixed, a few times with different choices for it to pick from. How Facepunch's
/// Titanfall 2 mount does it was the model. The event is there at once; its sounds are decoded in the background and added
/// when they're ready, and until then it's silent.
/// </summary>
/// <param name="voice">Which of the event's voices, or <see cref="AllVoices"/>.</param>
internal sealed class SoundEventLoader( SoundBank bank, int number, string name, int voice = SoundEventLoader.AllVoices ) : ResourceLoader<GameMount>
{
	public const int AllVoices = -1;

	/// <summary>How many mixes of several voices are made at most.</summary>
	const int MaxMixes = 4;
	/// <summary>How far a sound without a falloff is heard, if it's one that's in the world.</summary>
	internal const float DefaultDistance = 15000;
	const int FalloffPoints = 17;

	protected override object Load()
	{
		SoundVoice[] voices;
		try
		{
			var all = bank.ReadVoices( number );
			if ( voice >= all.Count )
				return null;
			// One asked for by itself is there even if it's silent at rest and others aren't.
			voices = voice == AllVoices ? SoundVoice.Select( all, name ) : SoundVoice.Select( [all[voice]], name, 0 );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{Path} could not be read: {e.Message}" );
			return null;
		}

		var inWorld = IsInWorld( name, voices );
		var sound = new SoundEvent { Sounds = [], Volume = 1, Pitch = 1, UI = !inWorld, SelectionMode = SoundEvent.SoundSelectionMode.Random, Distance = DefaultDistance };
		if ( voices.Length == 0 )
		{
			// Muted in the game, as some are, or with nothing to play. The volume tells it from one that isn't decoded yet.
			sound.Volume = 0;
			return sound;
		}

		var (loudestAt, reach) = Range( voices );
		if ( inWorld && reach > 0 )
		{
			var loudest = voices.Sum( v => v.Gain( loudestAt ) );
			sound.Distance = reach;
			sound.FalloffMode = SoundFalloffMode.Curve;
			sound.Falloff = new Curve( Enumerable.Range( 0, FalloffPoints ).Select( i => i / (FalloffPoints - 1f) )
				.Select( x => new Curve.Frame( x, voices.Sum( v => v.Gain( reach * x ) ) / loudest ) ).ToArray() );
		}
		if ( !Application.IsHeadless )
			_ = Fill( sound, voices, loudestAt, inWorld );
		return sound;
	}

	/// <summary>Whether it's heard from a place, not by the player it's about. The names of most say so.</summary>
	static bool IsInWorld( string name, SoundVoice[] voices )
	{
		if ( name.Contains( "_3p" ) || name.Contains( "npc" ) )
			return true;
		return !name.Contains( "_1p" ) && !name.StartsWith( "ui_" ) && !name.StartsWith( "music" ) && voices.Any( v => v.HasFalloff );
	}

	/// <summary>The distance at which the voices together are the loudest, and the one from which they aren't heard. 0: heard everywhere.</summary>
	internal static (float LoudestAt, float Reach) Range( SoundVoice[] voices )
	{
		const int steps = 400;
		const float inaudible = 0.01f;
		var end = voices.Max( v => v.FalloffEnd );
		if ( end <= 0 )
			return (0, 0);

		var gains = Enumerable.Range( 0, steps + 1 ).Select( i => voices.Sum( v => v.Gain( end * i / steps ) ) ).ToArray();
		var loudest = gains.Max();
		// Loud for some way: the nearest place that's practically as loud.
		var at = Array.FindIndex( gains, g => g >= loudest * 0.99f );
		var last = Array.FindLastIndex( gains, g => g > inaudible * Math.Min( loudest, 1 ) );
		return (end * at / steps, end * Math.Min( last + 1, steps ) / steps);
	}

	async Task Fill( SoundEvent sound, SoundVoice[] voices, float distance, bool mono )
	{
		try
		{
			if ( voices.Length == 1 )
				await FillSingle( sound, voices[0], distance, mono );
			else
				await FillMixed( sound, voices, distance, mono );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{Path} could not be mixed: {e.Message}" );
		}
	}

	/// <summary>One voice: its sounds as they are, shared with other events that play them, and its random loudness and pitch left to s&amp;box.</summary>
	async Task FillSingle( SoundEvent sound, SoundVoice voice, float distance, bool mono )
	{
		var pitch = voice.Pitch( distance );
		sound.Pitch = new RangedFloat( pitch.Min, pitch.Max );
		var volume = voice.GainRange( distance );
		sound.Volume = new RangedFloat( volume.Min, volume.Max );
		// The delay is silence before the sound, which is played at its pitch too.
		var delay = voice.Loops ? 0 : voice.Delay * (pitch.Min + pitch.Max) / 2;
		// A loop is made of the sound once: s&box repeats it.
		var plays = voice.Loops ? 1 : voice.Plays;

		var files = new List<SoundFile>();
		foreach ( var choice in voice.Sounds )
		{
			var path = $"{SoundEventFolder.Path}/.sounds/{bank.ReadName( choice )}{(mono ? ".mono" : "")}{(voice.Loops ? ".loop" : $".{plays}")}.{MathF.Round( delay * 1000 )}.vsnd";
			if ( SharedSounds.Find( path ) is not { } file )
			{
				var (pcm, channels, rate) = await GameTask.RunInThreadAsync( () =>
				{
					var mix = SoundMix.Create( [new SoundMix.Part( Decode( choice ), 1, 1, delay, plays )], mono, false );
					return (mix.Samples.ToPcm(), mix.Samples.Channels, mix.Samples.Rate);
				} );
				await GameTask.MainThread();
				file = SharedSounds.Find( path ) ?? SharedSounds.Add( path, Create( path, pcm, channels, rate, voice.Loops ) );
			}
			files.Add( file );
		}
		sound.Sounds = files;
	}

	async Task FillMixed( SoundEvent sound, SoundVoice[] voices, float distance, bool mono )
	{
		var loops = voices[0].Loops;
		var mixes = await GameTask.RunInThreadAsync( () =>
		{
			var decoded = new Dictionary<int, SoundSamples>();
			var random = new Random( number );
			var count = voices.Any( v => v.Varies ) ? MaxMixes : 1;
			var made = Enumerable.Range( 0, count ).Select( i => SoundMix.Create( voices.Select( v =>
				{
					var choice = v.Sounds[i % v.Sounds.Count];
					if ( !decoded.TryGetValue( choice, out var samples ) )
						decoded[choice] = samples = Decode( choice );
					var (gain, pitch) = (v.GainRange( distance ), v.Pitch( distance ));
					return new SoundMix.Part( samples, Pick( gain.Min, gain.Max ), Pick( pitch.Min, pitch.Max ), loops ? 0 : v.Delay, v.Plays );
				} ).ToArray(), mono, loops ) ).ToArray();
			// All as quiet as the one that had to be made the quietest, as they share the event's volume.
			var scale = made.Max( m => m.Scale );
			return made.Select( m => (Pcm: m.Samples.ToPcm( m.Scale / scale ), m.Samples.Channels, m.Samples.Rate, Scale: scale) ).ToArray();

			float Pick( float min, float max ) => min + (max - min) * random.NextSingle();
		} );
		await GameTask.MainThread();

		sound.Volume = mixes[0].Scale;
		sound.Sounds = mixes.Select( ( m, i ) => Create( $"{Path}.{i}.vsnd", m.Pcm, m.Channels, m.Rate, loops ) ).ToList();
	}

	SoundSamples Decode( int sound ) => SoundSamples.Decode( bank, sound, bank.DefaultLanguage );

	static SoundFile Create( string path, byte[] pcm, int channels, int rate, bool loops ) =>
		SoundFile.FromPcm( path, pcm, new SoundFile.PcmOptions { Channels = channels, Rate = (uint)rate, Loop = loops } );

	/// <summary>The sounds of single voices, held weakly: many events play the same ones. Main thread only.</summary>
	static class SharedSounds
	{
		static readonly Dictionary<string, WeakReference<SoundFile>> Files = new();

		public static SoundFile Find( string path ) =>
			Files.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var file ) && file.IsValid() ? file : null;

		public static SoundFile Add( string path, SoundFile file )
		{
			Files[path] = new WeakReference<SoundFile>( file );
			return file;
		}
	}
}
