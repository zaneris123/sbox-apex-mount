using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The sounds of the map itself: those at a place or along a line, such as humming lights and wind at an edge
/// (<see cref="MapSound"/>), and those heard everywhere in an area (<see cref="MapSoundArea"/>).
/// </summary>
partial class MapLoader
{
	/// <summary>The keyvalues with the pieces of the line a sound is along: "(x y z) (x y z)", from the entity.</summary>
	const string LineKey = "polyline_segment_";

	/// <summary>What the map's sound events are made of, as many entities have the same.</summary>
	readonly Dictionary<string, List<MapSoundPart>> _soundParts = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Every ambient_generic, under a "sounds" object. One the game starts later itself is there too, but not enabled.</summary>
	void BuildSounds( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var parent = new GameObject( false, "sounds" ) { Parent = world };
		foreach ( var entity in entities )
		{
			if ( entity.GetClass() != "ambient_generic" )
				continue;
			var name = entity.GetValueOrDefault( "soundName" ) ?? entity.GetValueOrDefault( "sound" );
			if ( GetSoundParts( name ) is not { Count: > 0 } parts )
				continue;
			var go = PlaceEntity( entity, parent );
			go.Name = name;
			var sound = go.AddComponent<MapSound>( entity.GetNumber( "enabled", 1 ) != 0 );
			sound.Event = name;
			sound.Parts = parts;
			sound.Line = ReadLine( entity );
			// The line is in the component now, and is most of the entity's text.
			MapEntity.Attach( go, entity.Where( kv => !kv.Key.StartsWith( LineKey ) ).ToDictionary( kv => kv.Key, kv => kv.Value ) );
		}
		parent.Enabled = true;
	}

	/// <summary>Gives a trigger_soundscape its sound. Most have none: they only say what kind of room it is, which is left in the entity's data.</summary>
	void AddSoundArea( GameObject go, IReadOnlyDictionary<string, string> entity )
	{
		if ( entity.GetClass() != "trigger_soundscape" || GetSoundParts( entity.GetValueOrDefault( "play_event" ) ) is not { Count: > 0 } parts )
			return;
		var area = go.AddComponent<MapSoundArea>( entity.GetNumber( "StartDisabled" ) == 0 );
		area.Event = entity["play_event"];
		area.Parts = parts;
		area.Priority = (int)entity.GetNumber( "priority" );
		area.IsAddition = entity.GetValueOrDefault( "blend_mode" ) == "add";
		if ( entity.GetNumber( "fade_time_scale", 1 ) is var scale and > 0 )
			area.FadeTime *= scale;
	}

	/// <summary>The voices of a sound event that are heard, each as a sound of its own: they repeat after different pauses.</summary>
	List<MapSoundPart> GetSoundParts( string name )
	{
		if ( string.IsNullOrEmpty( name ) )
			return null;
		if ( _soundParts.TryGetValue( name, out var parts ) )
			return parts;

		_soundParts[name] = parts = [];
		try
		{
			if ( Host.OpenSounds() is not { } bank || bank.FindEvent( name ) is not (var number and >= 0) )
				return parts;
			var voices = bank.ReadVoices( number );
			for ( var i = 0; i < voices.Count; i++ )
			{
				foreach ( var voice in SoundVoice.Select( voices, name, i ) )
				{
					var (_, reach) = SoundEventLoader.Range( [voice] );
					var pause = voice.Loops ? null : voice.Pause;
					parts.Add( new MapSoundPart
					{
						Sound = $"mount://{Host.Ident}/{SoundEventFolder.Path}/{name.ToLowerInvariant()}/{i}{SoundEventFolder.Extension}",
						Reach = reach > 0 ? reach : SoundEventLoader.DefaultDistance,
						Repeats = voice.Loops || pause is not null,
						Pause = pause is { } p ? new Vector2( p.Min, p.Max ) : default,
					} );
				}
			}
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{MapName}: the sound event {name} could not be read: {e.Message}" );
		}
		return parts;
	}

	/// <summary>The line a sound is along, as the ends of its pieces, two by two. Empty when it's at a point.</summary>
	static List<Vector3> ReadLine( IReadOnlyDictionary<string, string> entity )
	{
		var line = new List<Vector3>();
		for ( var i = 0; entity.TryGetValue( $"{LineKey}{i}", out var piece ); i++ )
		{
			var ends = piece.Split( ") (" );
			if ( ends.Length != 2 )
				continue;
			line.Add( Vector3.Parse( ends[0].Trim( '(', ')', ' ' ) ) );
			line.Add( Vector3.Parse( ends[1].Trim( '(', ')', ' ' ) ) );
		}
		return line;
	}
}
