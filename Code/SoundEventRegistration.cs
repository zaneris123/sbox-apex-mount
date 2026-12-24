using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists the game's sound events, what it asks for when something makes a sound, as s&amp;box's own:
/// <c>sounds/events/&lt;name&gt;.sound</c>. As with the sounds, the voices aren't listed but load by name.
/// </summary>
internal static class SoundEventRegistration
{
	/// <summary>What the last <see cref="Register"/> did, for the mount's log line.</summary>
	public static string LastReport { get; private set; } = "";

	const string VoicePrefix = "diag_";

	public static void Register( GameMount mount, MountContext context )
	{
		LastReport = "no sound events";
		if ( mount.OpenSounds() is not { } bank )
			return;

		context.Add( ResourceType.None, SoundEventFolder.Path, new SoundEventFolder( bank ) { Flags = ResourceFlags.DeveloperOnly } );
		var names = bank.ReadEventNames();
		var count = 0;
		for ( var i = 0; i < names.Length; i++ )
		{
			var name = names[i].ToLowerInvariant();
			if ( name.Length == 0 || name.StartsWith( VoicePrefix ) )
				continue;
			context.Add( ResourceType.GameResource, $"{SoundEventFolder.Path}/{name}{SoundEventFolder.Extension}", new SoundEventLoader( bank, i, name ) );
			count++;
		}
		LastReport = $"{count} sound events";
	}
}

/// <summary>
/// Finds sound events by name for paths that aren't listed: <c>sounds/events/&lt;name&gt;.sound</c> is any there is, and
/// <c>sounds/events/&lt;name&gt;/&lt;n&gt;.sound</c> only its voice n, from 0, for games that play them separately.
/// </summary>
internal sealed class SoundEventFolder( SoundBank bank ) : ResourceLoader<GameMount>
{
	public new const string Path = "sounds/events";
	public const string Extension = ".sound";

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.GameResource;
		if ( !name.EndsWith( Extension, StringComparison.OrdinalIgnoreCase ) )
			return null;

		name = name[..^Extension.Length].ToLowerInvariant();
		var voice = SoundEventLoader.AllVoices;
		if ( name.LastIndexOf( '/' ) is var slash and > 0 )
		{
			if ( !int.TryParse( name[(slash + 1)..], out voice ) || voice < 0 )
				return null;
			name = name[..slash];
		}
		try
		{
			var number = bank.FindEvent( name );
			return number < 0 ? null : new SoundEventLoader( bank, number, name, voice );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"The sound bank could not be read: {e.Message}" );
			return null;
		}
	}
}
