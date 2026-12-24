using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Lists the game's sounds as <c>sounds/&lt;group&gt;/&lt;name&gt;.vsnd</c>, the group being the first part of the name
/// ("sounds/wpn/wpn_r301_...vsnd"). The voices aren't listed: with their 270,000 sounds, five times all others together, they
/// would cost every mount time and memory, and bury the rest in the browser. They load by name all the same, like any
/// sound (see <see cref="SoundFolder"/>).
/// </summary>
internal static class SoundRegistration
{
	/// <summary>What the last <see cref="Register"/> did, for the mount's log line.</summary>
	public static string LastReport { get; private set; } = "";

	/// <summary>Groups with fewer sounds than this are listed as <see cref="SmallGroups"/>.</summary>
	const int MinGroupSize = 10;
	const string SmallGroups = "misc";
	const string VoicePrefix = "diag_";

	public static void Register( GameMount mount, MountContext context )
	{
		LastReport = "no sounds";
		if ( mount.OpenSounds() is not { } bank )
			return;

		var names = bank.ReadCommonNames();
		var groupSizes = new Dictionary<string, int>();
		for ( var i = 0; i < names.Length; i++ )
		{
			names[i] = names[i].ToLowerInvariant();
			if ( IsListed( names[i] ) )
				groupSizes[Group( names[i] )] = groupSizes.GetValueOrDefault( Group( names[i] ) ) + 1;
		}

		var count = 0;
		for ( var i = 0; i < names.Length; i++ )
		{
			if ( !IsListed( names[i] ) )
				continue;
			var group = Group( names[i] );
			if ( groupSizes[group] < MinGroupSize )
				group = SmallGroups;
			context.Add( ResourceType.Sound, $"{SoundFolder.Path}/{group}/{names[i]}.vsnd", new SoundLoader( bank, i, bank.DefaultLanguage ) );
			count++;
		}
		context.Add( ResourceType.None, SoundFolder.Path, new SoundFolder( bank ) { Flags = ResourceFlags.DeveloperOnly } );
		LastReport = $"{count} sounds";
	}

	static bool IsListed( string name ) => name.Length > 0 && !name.StartsWith( VoicePrefix );

	static string Group( string name ) => name.IndexOf( '_' ) is var end and > 0 ? name[..end] : name;
}

/// <summary>
/// Finds sounds by name for paths that aren't listed: <c>sounds/&lt;name&gt;.vsnd</c> is any sound there is, voices included, in
/// whatever folder it's asked for. Voices are in the first language installed, or that of the folder
/// (<c>sounds/japanese/&lt;name&gt;.vsnd</c>).
/// </summary>
internal sealed class SoundFolder( SoundBank bank ) : ResourceLoader<GameMount>
{
	public new const string Path = "sounds";
	const string Extension = ".vsnd";

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Sound;
		if ( !name.EndsWith( Extension, StringComparison.OrdinalIgnoreCase ) )
			return null;

		var start = name.LastIndexOf( '/' ) + 1;
		if ( start == 0 || !bank.TryFindLanguage( name[..(start - 1)], out var language ) )
			language = bank.DefaultLanguage;
		try
		{
			var sound = bank.Find( name[start..^Extension.Length] );
			return sound < 0 ? null : new SoundLoader( bank, sound, language );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"The sound bank could not be read: {e.Message}" );
			return null;
		}
	}
}
