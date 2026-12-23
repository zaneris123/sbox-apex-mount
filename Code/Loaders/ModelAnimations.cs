using System;
using System.Threading;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// One decoded animation for <see cref="ModelBuilder.AddAnimation"/>: per frame, one parent-local transform per model bone
/// (in <see cref="IModelSource.Bones"/> order). Checked in the editor: <c>AnimationBuilder.AddFrame</c> takes parent-local
/// transforms (a child given local (10,0,0) under a root at (5,0,3) yawed 90 ended up at model (5,10,3)).
/// <para>Stored compactly: bones listed in <see cref="Animated"/> have one transform per frame in <see cref="Samples"/>
/// (<c>[frame * Animated.Length + i]</c>); every other bone has <see cref="Base"/> in all frames. <see cref="GetFrame"/>
/// gives the full frame.</para>
/// </summary>
public sealed record ModelAnimationData( string Name, float Fps, bool Looping, bool Delta, int FrameCount, Transform[] Base, int[] Animated, Transform[] Samples )
{
	/// <summary>Writes frame <paramref name="frame"/> (one transform per bone) into <paramref name="pose"/>.</summary>
	public void GetFrame( int frame, Transform[] pose )
	{
		Base.CopyTo( pose, 0 );
		var row = frame * Animated.Length;
		for ( var i = 0; i < Animated.Length; i++ )
			pose[Animated[i]] = Samples[row + i];
	}
}

/// <summary>
/// Decodes the animation sequences a model uses: those listed on the model (<see cref="ModelAsset.AnimSequenceGuids"/>,
/// stored for the model's own skeleton) and those of its rigs (<see cref="ModelAsset.AnimRigGuids"/>, stored for the rig's
/// skeleton and remapped onto the model's bones by name). Sequences and rigs are found by GUID in any indexed pak.
/// Sequences decode in parallel; one that fails is skipped, counted and logged once per model.
/// </summary>
internal static class ModelAnimations
{
	/// <summary>Set to false to build models without animations (faster loads).</summary>
	public static bool Enabled { get; set; } = true;

	/// <summary>
	/// Frames kept per animation. 0 (the default) keeps every frame. A positive value resamples longer animations to at
	/// most this many frames over the same duration (the frame rate drops accordingly), for anyone who wants to bound the
	/// cost of the long cinematic sequences; it changes the data, so it is off unless set.
	/// </summary>
	public static int MaxFrames { get; set; } = 0;

	/// <summary>
	/// Also adds the other entries of blend grids (a run's strafe directions, an aim grid's up and down poses) as animations
	/// named <c>&lt;sequence&gt;_blend&lt;index&gt;</c>, the index being the entry's place in the grid
	/// (<c>row * columns + column</c>). The sequence's own name plays the entry at parameter values 0 (<see cref="DefaultEntry"/>).
	/// </summary>
	public static bool BlendEntries { get; set; } = true;

	/// <summary>Counts over every model built since the mount started, for the log.</summary>
	static int _models, _sequences, _failed, _frames;
	public static string LastReport => $"{_sequences} animations on {_models} models ({_frames} frames, {_failed} sequences failed)";

	static readonly Transform Identity = new( Vector3.Zero, Rotation.Identity, Vector3.One );
	static readonly uint Aseq = RPak.FourCC( "aseq" );
	static readonly uint Arig = RPak.FourCC( "arig" );

	/// <summary>The model's animations, or an empty list (never throws for a bad sequence or rig).</summary>
	public static IReadOnlyList<ModelAnimationData> Read( GameMount mount, RPak pak, ModelAsset model )
	{
		if ( !Enabled || model.Bones is not { Length: > 0 } )
			return Array.Empty<ModelAnimationData>();

		var errors = new List<string>();
		var jobs = new List<(ulong Guid, ModelAsset.Bone[] Skeleton)>();
		var seen = new HashSet<ulong>();
		foreach ( var guid in model.AnimSequenceGuids ?? Array.Empty<ulong>() )
			if ( guid != 0 && seen.Add( guid ) )
				jobs.Add( (guid, model.Bones) );
		foreach ( var rigGuid in model.AnimRigGuids ?? Array.Empty<ulong>() )
		{
			try
			{
				if ( Resolve( mount, pak, rigGuid ) is not { } found || found.Asset.Type != Arig )
					throw new InvalidDataException( $"anim rig {rigGuid:X16} not found." );
				var rig = AnimRig.Read( found.Pak, found.Asset );
				foreach ( var guid in rig.SequenceGuids )
					if ( guid != 0 && seen.Add( guid ) )
						jobs.Add( (guid, rig.Bones) );
			}
			catch ( Exception e )
			{
				errors.Add( e.Message );
			}
		}

		// Decode in pak order: pak reads go through Oodle blocks (16 MiB, decompressed on first use and cached), so sequences
		// next to each other in the pak share decompressed blocks instead of evicting each other's.
		jobs = jobs.Select( j => (Job: j, Key: mount.TryFindAsset( j.Guid, out var p, out var a ) ? (p ?? "", a.Header.Index, a.Header.Offset) : ("", int.MaxValue, 0)) )
			.OrderBy( x => x.Key.Item1, StringComparer.OrdinalIgnoreCase ).ThenBy( x => x.Key.Item2 ).ThenBy( x => x.Key.Item3 )
			.Select( x => x.Job ).ToList();

		// The sequence descriptions are read first (track data stays unread until decoded), so that delta sequences can find
		// the animation they were subtracted from (see AnimSequenceFormat, "Delta sequences") among their siblings.
		var results = new ModelAnimationData[jobs.Count];
		var blends = new List<ModelAnimationData>[jobs.Count];
		var failures = new string[jobs.Count];
		var sequences = new AnimSequence[jobs.Count];
		Sandbox.Utility.Parallel.For( 0, jobs.Count, i =>
		{
			try { sequences[i] = ReadSequence( mount, pak, jobs[i].Guid, jobs[i].Skeleton ); }
			catch ( Exception e ) { failures[i] = $"{jobs[i].Guid:X16}: {e.Message}"; }
		} );
		// One set per skeleton (the model's own, or a rig's); a model has a handful at most.
		var references = new DeltaReferences[jobs.Count];
		var sets = new List<DeltaReferences>();
		for ( var i = 0; i < jobs.Count; i++ )
		{
			if ( sequences[i] is null ) continue;
			var r = sets.Find( x => x.Skeleton == jobs[i].Skeleton );
			if ( r is null ) sets.Add( r = new DeltaReferences( jobs[i].Skeleton, model.Bones ) );
			r.Add( sequences[i] );
			references[i] = r;
		}
		// All descriptions are read first either way: a wanted delta's reference may be an animation the project left out.
		var wanted = AnimationChoice.For( model.Name );
		Sandbox.Utility.Parallel.For( 0, jobs.Count, i =>
		{
			if ( sequences[i] is null || wanted is not null && !wanted( ShortName( sequences[i].Name, jobs[i].Guid ) ) ) return;
			try
			{
				var seq = sequences[i];
				var main = DefaultEntry( seq );
				results[i] = Decode( seq, main, jobs[i].Guid, jobs[i].Skeleton, model.Bones, references[i] );
				if ( !BlendEntries || seq.Anims.Length < 2 ) return;
				// Entries often repeat one animation (a jump that looks the same in every direction): each is added once.
				var added = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { seq.Anims[main].Name };
				for ( var e = 0; e < seq.Anims.Length; e++ )
					if ( added.Add( seq.Anims[e].Name ) )
						(blends[i] ??= new()).Add( Decode( seq, e, jobs[i].Guid, jobs[i].Skeleton, model.Bones, references[i] ) with { Name = $"{results[i].Name}_blend{e}" } );
			}
			catch ( Exception e )
			{
				failures[i] = $"{jobs[i].Guid:X16}: {e.Message}";
			}
		} );
		errors.AddRange( failures.Where( f => f != null ) );

		// Readable, unique names: the sequence file name without folders or extension.
		var list = new List<ModelAnimationData>( results.Length );
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var frames = 0;
		foreach ( var anim in results.Concat( blends.Where( b => b != null ).SelectMany( b => b ) ) )
		{
			if ( anim is null ) continue;
			var name = anim.Name;
			for ( var suffix = 2; !used.Add( name ); suffix++ )
				name = $"{anim.Name}_{suffix}";
			list.Add( anim with { Name = name } );
			frames += anim.FrameCount;
		}

		Interlocked.Increment( ref _models );
		Interlocked.Add( ref _sequences, list.Count );
		Interlocked.Add( ref _failed, errors.Count );
		Interlocked.Add( ref _frames, frames );
		if ( errors.Count > 0 )
			Log.Warning( $"{model.Name}: {errors.Count} of {jobs.Count} animation sequences could not be read and were skipped (first: {errors[0]})" );
		return list;
	}

	static (RPak Pak, RPak.Asset Asset)? Resolve( GameMount mount, RPak pak, ulong guid )
	{
		if ( mount.TryFindAsset( guid, out var pakName, out var asset ) )
			return (mount.GetPak( pakName ), asset);
		var local = Array.Find( pak.Assets, a => a.Guid == guid );
		return local.Guid == guid ? (pak, local) : null;
	}

	/// <summary>Reads a sequence's description; <see cref="Decode"/> reads the track data of the animation it uses.</summary>
	static AnimSequence ReadSequence( GameMount mount, RPak pak, ulong guid, ModelAsset.Bone[] skeleton )
	{
		if ( Resolve( mount, pak, guid ) is not { } found || found.Asset.Type != Aseq )
			throw new InvalidDataException( $"anim sequence {guid:X16} not found." );
		AnimSequence seq;
		using ( LoadStats.Measure( "anim sequence read" ) )
			seq = AnimSequence.Read( found.Pak, found.Asset, skeleton, g => Resolve( mount, found.Pak, g ), mount.GetStarPak );
		if ( seq.Anims.Length == 0 )
			throw new InvalidDataException( $"{seq.Name}: no animations." );
		return seq;
	}

	/// <summary>
	/// The blend grid entry nearest parameter values 0, which the game shows with every parameter at rest: straight ahead for
	/// a run whose columns go from -90 to 90 degrees, hip fire and standing for a viewmodel whose parameters go from 0 to 1.
	/// </summary>
	static int DefaultEntry( AnimSequence seq )
	{
		static int Rest( float start, float end, int count ) =>
			count < 2 || !(Math.Abs( end - start ) > 1e-6f) ? 0 : (int)Math.Round( Math.Clamp( -start / (end - start), 0f, 1f ) * (count - 1) );
		var column = Rest( seq.BlendStart.X, seq.BlendEnd.X, seq.BlendGrid.X );
		var row = Rest( seq.BlendStart.Y, seq.BlendEnd.Y, seq.BlendGrid.Y );
		var index = row * seq.BlendGrid.X + column;
		return index < seq.Anims.Length ? index : 0;
	}

	static ModelAnimationData Decode( AnimSequence seq, int entry, ulong guid, ModelAsset.Bone[] skeleton, ModelAsset.Bone[] target, DeltaReferences references )
	{
		var anim = seq.Anims[entry];
		using ( LoadStats.Measure( "anim data read" ) )
			anim.LoadData();
		// A delta is composed onto frame 0 of the animation it was subtracted from, giving the animation as authored, which
		// plays on its own. Deltas whose reference isn't found stay deltas.
		// A grid entry that doesn't name its reference takes the default entry's, so that a grid shares one base.
		var source = references is null || references.NamesReference( anim ) ? anim : seq.Anims[DefaultEntry( seq )];
		var reference = anim.IsDelta ? references?.BasePose( source ) ?? references?.BasePose( anim ) : null;
		var delta = anim.IsDelta && reference is null;
		AnimBoneTransform Compose( AnimBoneTransform t, int j ) => reference is null ? t : DeltaReferences.Compose( reference[j], t );
		var fps = float.IsFinite( anim.Fps ) && anim.Fps > 0 ? anim.Fps : 30f;
		var count = Math.Max( 1, anim.FrameCount );
		var step = 1;
		if ( MaxFrames > 0 && count > MaxFrames )
			step = (count + MaxFrames - 1) / MaxFrames;
		var kept = (count - 1) / step + 1;

		// As AnimSequence.GetFrame( frame, target ): channels the animation doesn't store take the model's bind pose (some
		// rigs store theirs at 1/100 scale), and bones the sequence doesn't have stay at the model's bind pose (or no change
		// for a delta). The bone map and initial pose are built once per sequence.
		var map = seq.BoneMap( target );
		var initial = new AnimBoneTransform[skeleton.Length];
		for ( var i = 0; i < initial.Length; i++ ) initial[i] = AnimBoneTransform.FromBind( skeleton[i] );
		for ( var i = 0; i < target.Length; i++ )
			if ( map[i] >= 0 ) initial[map[i]] = AnimBoneTransform.FromBind( target[i] );
		var bind = new Transform[target.Length];
		for ( var i = 0; i < target.Length; i++ )
			bind[i] = delta ? Identity : ToTransform( AnimBoneTransform.FromBind( target[i] ), Identity, false );

		using var decodeScope = LoadStats.Measure( "anim frame decode" );
		var wanted = new int[kept];
		for ( var k = 0; k < kept; k++ ) wanted[k] = Math.Min( k * step, count - 1 );
		var decoded = anim.GetFrames( wanted, initial );

		// Bones whose transform is the same in every frame are converted once; the others once per frame, reusing the
		// previous frame's conversion while the decoded transform doesn't change (same input, same result).
		var slot = new int[skeleton.Length];
		Array.Fill( slot, -1 );
		for ( var v = 0; v < decoded.Varying.Length; v++ ) slot[decoded.Varying[v]] = v;
		var baseFrame = new Transform[target.Length];
		var animated = new List<int>();
		for ( var i = 0; i < target.Length; i++ )
		{
			var j = map[i];
			if ( j < 0 || j >= skeleton.Length ) { baseFrame[i] = bind[i]; continue; }
			if ( slot[j] >= 0 ) animated.Add( i );
			baseFrame[i] = ToTransform( Compose( decoded.Constant[j], j ), bind[i], delta );
		}
		var stride = animated.Count;
		var varying = decoded.Varying.Length;
		var samples = new Transform[kept * stride];
		for ( var a = 0; a < stride; a++ )
		{
			var i = animated[a];
			var j = map[i];
			var s = slot[j];
			var previous = default( AnimBoneTransform );
			var converted = default( Transform );
			for ( var k = 0; k < kept; k++ )
			{
				var t = decoded.Values[k * varying + s];
				if ( k == 0 || !AnimBoneTransform.SameBits( t, previous ) )
				{
					previous = t;
					converted = ToTransform( Compose( t, j ), bind[i], delta );
				}
				samples[k * stride + a] = converted;
			}
		}

		return new ModelAnimationData( ShortName( seq.Name, guid ), fps / step, seq.Looping, delta, kept, baseFrame, animated.ToArray(), samples );
	}

	/// <summary>
	/// A decoded transform as s&amp;box's. Non-finite channels fall back to <paramref name="fallback"/>. A delta's scale is
	/// stored as an offset from 1 (0 = unchanged), an absolute one as is; a zero or non-finite scale counts as 1.
	/// </summary>
	static Transform ToTransform( AnimBoneTransform t, Transform fallback, bool delta )
	{
		var p = t.Position;
		var q = t.Rotation;
		var s = t.Scale;
		var position = float.IsFinite( p.X ) && float.IsFinite( p.Y ) && float.IsFinite( p.Z ) ? new Vector3( p.X, p.Y, p.Z ) : fallback.Position;
		var rotation = float.IsFinite( q.X ) && float.IsFinite( q.Y ) && float.IsFinite( q.Z ) && float.IsFinite( q.W ) && q.LengthSquared() > 1e-8f
			? new Rotation( q.X, q.Y, q.Z, q.W ).Normal : fallback.Rotation;
		var scale = float.IsFinite( s.X ) && float.IsFinite( s.Y ) && float.IsFinite( s.Z ) ? new Vector3( s.X, s.Y, s.Z ) : Vector3.Zero;
		if ( delta )
			scale += Vector3.One;
		else if ( scale.x == 0 || scale.y == 0 || scale.z == 0 )
			scale = Vector3.One;
		return new Transform( position, rotation, scale );
	}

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
				&& string.Equals( ShortName( seq.Name, 0 ), "idle", StringComparison.OrdinalIgnoreCase ) )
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

	/// <summary>"animseq/humans/class/medium/pilot_medium_wraith/idle.rseq" to "idle".</summary>
	static string ShortName( string name, ulong guid )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return $"seq_{guid:X16}";
		name = name.Replace( '\\', '/' );
		var slash = name.LastIndexOf( '/' );
		if ( slash >= 0 ) name = name[(slash + 1)..];
		var dot = name.LastIndexOf( '.' );
		if ( dot > 0 ) name = name[..dot];
		return name.Length == 0 ? $"seq_{guid:X16}" : name;
	}
}
