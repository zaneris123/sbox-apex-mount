using System;

namespace ApexMount;

/// <summary>Reads something from many paks at registration, as fast as their sizes allow.</summary>
internal static class PakScan
{
	/// <summary>
	/// Reads each pak in <paramref name="wanted"/> (indexes into <paramref name="paks"/>) into the same index of
	/// <paramref name="found"/>. The big common paks go one at a time and read their blocks in parallel themselves; the many
	/// small ones are read a pak per worker. One that can't be read leaves its reason in <paramref name="errors"/>.
	/// </summary>
	/// <param name="read">Reads a pak by name; the flag is whether to work in parallel within it.</param>
	public static void Read<T>( string[] paks, IReadOnlyList<int> wanted, T[] found, string[] errors, Func<string, bool, T> read )
	{
		void ReadOne( int i, bool parallel )
		{
			try { found[i] = read( paks[i], parallel ); }
			catch ( Exception e ) when ( e.IsUnreadable() ) { errors[i] = e.Message; }
		}
		var big = wanted.Where( i => paks[i].StartsWith( "common", StringComparison.OrdinalIgnoreCase ) ).ToArray();
		var small = wanted.Except( big ).ToArray();
		foreach ( var i in big )
			ReadOne( i, parallel: true );
		Sandbox.Utility.Parallel.For( 0, small.Length, j => ReadOne( small[j], parallel: false ) );
	}
}
