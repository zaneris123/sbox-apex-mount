using System;

namespace ApexMount;

internal static class ReadErrors
{
	/// <summary>
	/// Whether this is what the format readers throw for a file that's missing, broken or of a kind they don't know. Such an
	/// asset is skipped or replaced by a placeholder; anything else is a bug, and isn't caught.
	/// </summary>
	public static bool IsUnreadable( this Exception e ) => e is IOException or InvalidDataException or NotSupportedException;
}
