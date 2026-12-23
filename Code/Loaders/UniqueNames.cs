using System;

namespace ApexMount;

/// <summary>Names given out once each: one that's taken gets a number, "idle", "idle_2", "idle_3".</summary>
/// <param name="firstNumber">The number the first repeat gets.</param>
internal sealed class UniqueNames( StringComparer comparer, int firstNumber )
{
	readonly HashSet<string> _used = new( comparer );

	public string Take( string name )
	{
		var unique = name;
		for ( var number = firstNumber; !_used.Add( unique ); number++ )
			unique = $"{name}_{number}";
		return unique;
	}
}
