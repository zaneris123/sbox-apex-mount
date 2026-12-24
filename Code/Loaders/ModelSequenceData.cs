using System;
using System.Text.Json.Serialization;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The events of one of a model's animations, on the model for games to act on: <c>Model.GetData&lt;T[]&gt;()</c>, with this type or
/// the game's own with the same <c>GameData</c> name. s&amp;box's model builder has no events on animations, so nothing fires or
/// plays by itself. The name and members are those of Facepunch's Source mount, which keeps them the same way.
/// Animations without events have none of these.
/// </summary>
[Sandbox.ModelEditor.GameData( "sequence_data", AllowMultiple = true ), Hide]
public sealed class ModelSequenceData
{
	/// <summary>The animation's name on the model. The other entries of its blend grid ("&lt;name&gt;_blend&lt;n&gt;") share its events.</summary>
	public string Name { get; set; }

	[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )]
	public bool Looping { get; set; }

	/// <summary>In the order the game has them, which isn't always that of time.</summary>
	public Event[] Events { get; set; } = [];

	public sealed class Event
	{
		/// <summary>When it happens, 0 to 1 through the animation.</summary>
		public float Cycle { get; set; }

		/// <summary>The event's number, for the few that have no <see cref="Name"/> of their own.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )]
		public int Id { get; set; }

		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )]
		public int Type { get; set; }

		/// <summary>A number of Apex's whose use isn't known.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )]
		public int Extra { get; set; }

		/// <summary>What happens, e.g. "AE_CL_PLAYSOUND", "AE_FOOTSTEP_L" or "AE_WPN_READYTOFIRE".</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
		public string Name { get; set; }

		/// <summary>The event's options as Apex has them.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
		public string Options { get; set; }

		/// <summary>The mount's sound event that a sound cue plays, if there is one of that name.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
		public string Sound { get; set; }

		/// <summary>The mount's prefab of the effect that an effect cue starts, if there is one of that name.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
		public string Effect { get; set; }

		/// <summary>The attachment <see cref="Sound"/> or <see cref="Effect"/> is at, when it names one.</summary>
		[JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )]
		public string Attachment { get; set; }
	}

	/// <summary>A sequence's events. Sounds and effects that only some characters play ("_FOR_TYPE") keep just their options.</summary>
	internal static Event[] Convert( GameMount mount, AnimEvent[] events )
	{
		var converted = new Event[events.Length];
		for ( var i = 0; i < events.Length; i++ )
		{
			var e = events[i];
			var to = converted[i] = new Event
			{
				// A sequence of one frame has no cycle: its events happen as it starts.
				Cycle = float.IsFinite( e.Cycle ) ? Math.Clamp( e.Cycle, 0, 1 ) : 0,
				Id = e.Id, Type = e.Type, Extra = e.Extra,
				Name = e.Name.Length > 0 ? e.Name : null,
				Options = e.Options.Length > 0 ? e.Options : null
			};
			var words = e.Options.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			if ( words.Length == 0 )
				continue;
			switch ( e.Name )
			{
				// "<sound>" or "<sound> <attachment>"; a word with a dash is something else.
				case "AE_CL_PLAYSOUND" or "AE_SV_PLAYSOUND" when mount.OpenSounds() is { } bank && bank.FindEvent( words[0] ) >= 0:
					to.Sound = MountPath( $"{SoundEventFolder.Path}/{words[0]}{SoundEventFolder.Extension}" );
					to.Attachment = words.Length == 2 && !words[1].StartsWith( '-' ) ? words[1] : null;
					break;
				// "<effect> follow_attachment <attachment>", or start_at_attachment.
				case "AE_CL_CREATE_PARTICLE_EFFECT" when EffectFolder.Exists( mount, words[0] ):
					to.Effect = MountPath( EffectFolder.PrefabPath( words[0] ) );
					to.Attachment = words.Length >= 3 && words[1].EndsWith( "_attachment", StringComparison.OrdinalIgnoreCase ) ? words[2] : null;
					break;
			}
		}
		return converted;

		string MountPath( string path ) => $"mount://{mount.Ident}/{path.ToLowerInvariant()}";
	}
}
