using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The animations that delta animations of one skeleton were subtracted from. Respawn's sequence compiler names a
/// delta after its source and the reference subtracted from it (<c>ptpov_vinson_idle_dmx__loop_sub_ptpov_vinson_ads_in_dmx_41AF97A6</c>
/// is <c>idle</c> minus frame 0 of <c>ads_in</c>), and the reference is a plain animation of the same rig. Some deltas
/// don't name it (<c>..._jump_02_dmx__sub_BE3001D5</c>, <c>zeroanim</c>); those take the named reference sharing the
/// longest name prefix with them, else the one most deltas of the skeleton use (the rig's rest pose, e.g. hip fire).
/// </summary>
internal sealed class DeltaReferences( ModelAsset.Bone[] skeleton, ModelAsset.Bone[] target )
{
	public ModelAsset.Bone[] Skeleton => skeleton;
	/// <summary>Plain animations by source name (the animation name up to its <c>__</c> options).</summary>
	readonly Dictionary<string, AnimDesc> _plain = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, int> _named = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<AnimDesc, AnimDesc> _resolved = new();
	readonly Dictionary<AnimDesc, AnimBoneTransform[]> _poses = new();
	readonly List<AnimDesc> _deltas = new();
	bool _indexed;

	/// <summary>The first animation of the skeleton's <c>idle</c> sequence, when plain: the base for unnamed deltas when no delta names one.</summary>
	AnimDesc _idle;

	public void Add( AnimSequence seq )
	{
		if ( _idle is null && seq.Anims.Length > 0 && !seq.Anims[0].IsDelta && !seq.Anims[0].AllZeros
			&& string.Equals( ModelAnimations.ShortName( seq.Name, 0 ), "idle", StringComparison.OrdinalIgnoreCase ) )
			_idle = seq.Anims[0];
		foreach ( var a in seq.Anims )
		{
			if ( a.IsDelta ) { _deltas.Add( a ); continue; }
			if ( a.AllZeros || a.Name.Length == 0 ) continue;
			var key = SourceName( a.Name );
			// Prefer the whole animation (name options are just a hash) over frame ranges of it ("__0_0_<hash>").
			if ( !_plain.TryGetValue( key, out var have ) || IsWhole( a.Name ) && !IsWhole( have.Name )
				|| IsWhole( a.Name ) == IsWhole( have.Name ) && a.FrameCount > have.FrameCount )
				_plain[key] = a;
		}
	}

	/// <summary>True when the delta's name says which animation was subtracted (and the skeleton has it).</summary>
	public bool NamesReference( AnimDesc delta )
	{
		lock ( this ) return Named( delta.Name ) is not null;
	}

	/// <summary>The reference pose (frame 0 of the reference, in skeleton order) for a delta animation, or null.</summary>
	public AnimBoneTransform[] BasePose( AnimDesc delta )
	{
		AnimDesc reference;
		lock ( this )
		{
			Index();
			if ( !_resolved.TryGetValue( delta, out reference ) ) return null;
			if ( _poses.TryGetValue( reference, out var cached ) ) return cached;
		}
		// As Decode: channels the reference doesn't store take the model's bind pose where the model has the bone.
		var initial = new AnimBoneTransform[skeleton.Length];
		for ( var i = 0; i < initial.Length; i++ ) initial[i] = AnimBoneTransform.FromBind( skeleton[i] );
		var byName = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < skeleton.Length; i++ ) byName.TryAdd( skeleton[i].Name, i );
		foreach ( var b in target )
			if ( byName.TryGetValue( b.Name, out var j ) ) initial[j] = AnimBoneTransform.FromBind( b );
		reference.LoadData();
		var pose = reference.GetFrame( 0, initial );
		lock ( this ) _poses[reference] = pose;
		return pose;
	}

	/// <summary>Respawn (as Source) applies a delta locally: position added, rotation base * delta, scale base * (1 + delta).</summary>
	public static AnimBoneTransform Compose( in AnimBoneTransform b, in AnimBoneTransform d ) => new(
		b.Position + d.Position,
		System.Numerics.Quaternion.Normalize( b.Rotation * d.Rotation ),
		(b.Scale == System.Numerics.Vector3.Zero ? System.Numerics.Vector3.One : b.Scale) * (System.Numerics.Vector3.One + d.Scale) );

	void Index()
	{
		if ( _indexed ) return;
		_indexed = true;
		var unnamed = new List<AnimDesc>();
		foreach ( var d in _deltas )
		{
			var r = Named( d.Name );
			if ( r is null ) { unnamed.Add( d ); continue; }
			_resolved[d] = r;
			var key = SourceName( r.Name );
			_named[key] = _named.GetValueOrDefault( key ) + 1;
		}
		foreach ( var d in unnamed )
		{
			var source = SourceName( d.Name );
			string best = null;
			int bestPrefix = -1, bestCount = 0;
			foreach ( var (key, count) in _named )
			{
				var prefix = CommonPrefix( source, key );
				if ( prefix > bestPrefix || prefix == bestPrefix && count > bestCount ) { best = key; bestPrefix = prefix; bestCount = count; }
			}
			if ( best != null ) _resolved[d] = _plain[best];
			else if ( _idle != null ) _resolved[d] = _idle;
		}
	}

	/// <summary>The plain animation named after <c>_sub_</c> in a delta's name (the longest source name that fits), or null.</summary>
	AnimDesc Named( string name )
	{
		var at = name.IndexOf( "_sub_", StringComparison.OrdinalIgnoreCase );
		if ( at < 0 ) return null;
		var rest = name[(at + 5)..];
		AnimDesc found = null;
		var length = 0;
		foreach ( var (key, a) in _plain )
			if ( key.Length > length && rest.StartsWith( key, StringComparison.OrdinalIgnoreCase )
				&& (rest.Length == key.Length || rest[key.Length] == '_') )
			{
				found = a;
				length = key.Length;
			}
		return found;
	}

	static string SourceName( string name )
	{
		var at = name.IndexOf( "__", StringComparison.Ordinal );
		return at > 0 ? name[..at] : name;
	}

	static bool IsWhole( string name )
	{
		var at = name.IndexOf( "__", StringComparison.Ordinal );
		return at < 0 || name.IndexOf( '_', at + 2 ) < 0;
	}

	static int CommonPrefix( string a, string b )
	{
		var n = 0;
		while ( n < a.Length && n < b.Length && char.ToLowerInvariant( a[n] ) == char.ToLowerInvariant( b[n] ) ) n++;
		return n;
	}
}
