using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;

namespace ApexMount;

/// <summary>
/// Per-stage timing for map loads: <c>using ( LoadStats.Measure( "stage" ) ) { ... }</c> adds the elapsed time to that
/// stage. Stages measured on worker threads add up across threads, so their sum can exceed the wall time.
/// </summary>
internal static class LoadStats
{
	static readonly ConcurrentDictionary<string, (long Ticks, int Count)> Stages = new();

	public static Scope Measure( string stage ) => new( stage, Stopwatch.GetTimestamp() );

	public static void Reset() => Stages.Clear();

	/// <summary>Each stage's total seconds and call count, slowest first.</summary>
	public static string Report() => string.Join( ", ", Stages.OrderByDescending( s => s.Value.Ticks )
		.Select( s => $"{s.Key} {s.Value.Ticks / (double)Stopwatch.Frequency:0.0}s/{s.Value.Count}" ) );

	public readonly struct Scope( string stage, long start ) : IDisposable
	{
		public void Dispose()
		{
			var ticks = Stopwatch.GetTimestamp() - start;
			Stages.AddOrUpdate( stage, (ticks, 1), ( _, v ) => (v.Ticks + ticks, v.Count + 1) );
		}
	}
}
