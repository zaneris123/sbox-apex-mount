using System;

namespace ApexMount;

/// <summary>
/// Lets the project that uses the mount say which animations it wants. A legend has some 4000, and s&amp;box needs about 7 GB for
/// a moment to build a model with all of them. Every model has all its animations unless the project has a text file
/// <see cref="FileName"/> in its assets folder with lines like
/// <code>pilot_light_wraith: wraith_run_*, wraith_idle_*</code>
/// that is a model's file name, a colon and the names to build, separated by commas; * stands for anything in both. Lines for the
/// same model add up, a wanted animation brings its blend entries, and # starts a comment.
/// </summary>
internal static class AnimationChoice
{
	public const string FileName = "apex_animations.txt";

	/// <summary>Whether to build an animation of this model, by its name; null when the project wants them all.</summary>
	public static Predicate<string> For( string modelName )
	{
		var file = Path.GetFileNameWithoutExtension( (modelName ?? "").Replace( '\\', '/' ) );
		string[] lines;
		try
		{
			var files = Sandbox.FileSystem.Mounted;
			if ( file.Length == 0 || files is null || !files.FileExists( FileName ) )
				return null;
			lines = files.ReadAllText( FileName ).Split( '\n' );
		}
		catch ( Exception e )
		{
			Log.Warning( $"{FileName} can't be read, building every animation: {e.Message}" );
			return null;
		}

		List<string> names = null;
		foreach ( var line in lines )
		{
			var text = line.Split( '#' )[0];
			var colon = text.IndexOf( ':' );
			if ( colon < 0 || !Matches( text[..colon].Trim(), file ) )
				continue;
			(names ??= new()).AddRange( text[(colon + 1)..].Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) );
		}
		return names is null ? null : animation => names.Exists( n => Matches( n, animation ) );
	}

	/// <summary>Whether a name fits a pattern in which * stands for any number of characters, ignoring case.</summary>
	static bool Matches( string pattern, string name )
	{
		var parts = pattern.Split( '*' );
		if ( parts.Length == 1 )
			return name.Equals( pattern, StringComparison.OrdinalIgnoreCase );
		if ( !name.StartsWith( parts[0], StringComparison.OrdinalIgnoreCase ) )
			return false;
		var at = parts[0].Length;
		foreach ( var part in parts[1..^1] )
		{
			var found = name.IndexOf( part, at, StringComparison.OrdinalIgnoreCase );
			if ( found < 0 )
				return false;
			at = found + part.Length;
		}
		return name.Length - at >= parts[^1].Length && name.EndsWith( parts[^1], StringComparison.OrdinalIgnoreCase );
	}
}
