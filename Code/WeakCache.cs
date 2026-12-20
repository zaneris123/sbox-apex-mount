using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace ApexMount;

/// <summary>
/// Built resources (models, materials, textures) by GUID, held weakly: the mount hands out the same instance while
/// anything uses it, and lets it go once nothing does, the way s&amp;box's own resources are freed. Threads asking for
/// the same key while it's being built share one build. A build that returns null is remembered, so a failing asset
/// isn't retried (and logged) on every request.
/// </summary>
internal sealed class WeakCache<T> where T : class
{
	readonly ConcurrentDictionary<ulong, WeakReference<T>> _built = new();
	readonly ConcurrentDictionary<ulong, Lazy<T>> _building = new();
	readonly ConcurrentDictionary<ulong, bool> _failed = new();

	/// <summary>Whether the key is built and still alive, being built, or known to fail.</summary>
	public bool Contains( ulong key ) =>
		_failed.ContainsKey( key ) || _building.ContainsKey( key ) || (_built.TryGetValue( key, out var weak ) && weak.TryGetTarget( out _ ));

	/// <summary>How many built entries are still alive.</summary>
	public int AliveCount
	{
		get
		{
			var count = 0;
			foreach ( var entry in _built )
				if ( entry.Value.TryGetTarget( out _ ) ) count++;
			return count;
		}
	}

	public T Get( ulong key, Func<T> build )
	{
		if ( _built.TryGetValue( key, out var weak ) && weak.TryGetTarget( out var alive ) )
			return alive;
		if ( _failed.ContainsKey( key ) )
			return null;

		var lazy = _building.GetOrAdd( key, _ => new Lazy<T>( build ) );
		try
		{
			var value = lazy.Value;
			if ( value is null )
				_failed[key] = true;
			else
				_built[key] = new WeakReference<T>( value );
			return value;
		}
		finally
		{
			_building.TryRemove( new KeyValuePair<ulong, Lazy<T>>( key, lazy ) );
		}
	}

	/// <summary>Forgets entries whose resource has been freed.</summary>
	public void Prune()
	{
		foreach ( var entry in _built )
			if ( !entry.Value.TryGetTarget( out _ ) )
				_built.TryRemove( entry );
	}

	public void Clear()
	{
		_built.Clear();
		_building.Clear();
		_failed.Clear();
	}
}
