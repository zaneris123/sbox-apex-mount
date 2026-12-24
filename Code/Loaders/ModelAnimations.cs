using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Decodes the animation sequences a model uses: those listed on the model (<see cref="ModelAsset.AnimSequenceGuids"/>,
/// stored for the model's own skeleton) and those of its rigs (<see cref="ModelAsset.AnimRigGuids"/>, stored for the rig's
/// skeleton and remapped onto the model's bones by name). Sequences and rigs are found by GUID in any indexed pak.
/// Sequences decode in parallel; one that fails is skipped, counted and logged once per model.
/// </summary>
internal static class ModelAnimations
{
	static readonly Transform Identity = new( Vector3.Zero, Rotation.Identity, Vector3.One );
	static readonly uint Aseq = RPak.FourCC( "aseq" );
	static readonly uint Arig = RPak.FourCC( "arig" );

	/// <summary>A sequence to decode: the skeleton it's stored for, and what has been read of it so far.</summary>
	sealed class Job( ulong guid, ModelAsset.Bone[] skeleton )
	{
		public ulong Guid => guid;
		public ModelAsset.Bone[] Skeleton => skeleton;
		public AnimSequence Sequence;
		public DeltaReferences References;
		public ModelAnimationData Animation;
		public readonly List<ModelAnimationData> Blends = [];
		public string Error;
	}

	/// <summary>The model's animations, or an empty list (never throws for a bad sequence or rig).</summary>
	public static IReadOnlyList<ModelAnimationData> Read( GameMount mount, RPak pak, ModelAsset model )
	{
		if ( model.Bones is not { Length: > 0 } )
			return [];

		var errors = new List<string>();
		var jobs = FindSequences( mount, pak, model, errors );

		// The sequence descriptions are read first (track data stays unread until decoded), so that delta sequences can find
		// the animation they were subtracted from (see AnimSequenceFormat, "Delta sequences") among their siblings. All of
		// them, wanted or not: a wanted delta's reference may be an animation the project left out.
		ForEach( jobs, job => job.Sequence = ReadSequence( mount, pak, job.Guid, job.Skeleton ) );
		FindReferences( jobs, model );
		var wanted = AnimationChoice.For( model.Name );
		ForEach( jobs, job =>
		{
			if ( job.Sequence is not null && (wanted is null || wanted( ShortName( job.Sequence.Name, job.Guid ) )) )
			{
				DecodeAll( job, model );
				if ( job.Sequence.Events.Length > 0 )
					job.Animation = job.Animation with { Events = ModelSequenceData.Convert( mount, job.Sequence.Events ) };
			}
		} );

		errors.AddRange( jobs.Where( j => j.Error is not null ).Select( j => j.Error ) );
		if ( errors.Count > 0 )
			Log.Warning( $"{model.Name}: {errors.Count} of {jobs.Length} animation sequences could not be read and were skipped (first: {errors[0]})" );

		// Unique names; blend grid entries come after every sequence, so those keep their plain names.
		var names = new UniqueNames( StringComparer.OrdinalIgnoreCase, 2 );
		return jobs.Select( j => j.Animation ).Concat( jobs.SelectMany( j => j.Blends ) )
			.Where( a => a is not null ).Select( a => a with { Name = names.Take( a.Name ) } ).ToList();
	}

	/// <summary>Does a step for every sequence in parallel. One that fails keeps the reason, and the others carry on.</summary>
	static void ForEach( Job[] jobs, Action<Job> step ) => Sandbox.Utility.Parallel.For( 0, jobs.Length, i =>
	{
		try { step( jobs[i] ); }
		catch ( Exception e ) { jobs[i].Error = $"{jobs[i].Guid:X16}: {e.Message}"; }
	} );

	/// <summary>
	/// The sequences of the model and its rigs, each once, in the order the paks hold them: neighbours share decompressed
	/// blocks instead of evicting each other's.
	/// </summary>
	static Job[] FindSequences( GameMount mount, RPak pak, ModelAsset model, List<string> errors )
	{
		var skeletons = new Dictionary<ulong, ModelAsset.Bone[]>();
		void Add( ulong[] guids, ModelAsset.Bone[] skeleton )
		{
			foreach ( var guid in guids ?? [] )
				if ( guid != 0 )
					skeletons.TryAdd( guid, skeleton );
		}
		Add( model.AnimSequenceGuids, model.Bones );
		foreach ( var rigGuid in model.AnimRigGuids ?? [] )
		{
			try
			{
				if ( Resolve( mount, pak, rigGuid ) is not { } found || found.Asset.Type != Arig )
					throw new InvalidDataException( $"anim rig {rigGuid:X16} not found." );
				var rig = AnimRig.Read( found.Pak, found.Asset );
				Add( rig.SequenceGuids, rig.Bones );
			}
			catch ( Exception e )
			{
				errors.Add( e.Message );
			}
		}
		return mount.InPakOrder( skeletons.Keys ).Select( guid => new Job( guid, skeletons[guid] ) ).ToArray();
	}

	/// <summary>Gives each sequence the delta references of its skeleton (the model's own, or a rig's; a handful at most).</summary>
	static void FindReferences( Job[] jobs, ModelAsset model )
	{
		var sets = new List<DeltaReferences>();
		foreach ( var job in jobs )
		{
			if ( job.Sequence is null )
				continue;
			job.References = sets.Find( s => s.Skeleton == job.Skeleton );
			if ( job.References is null )
				sets.Add( job.References = new DeltaReferences( job.Skeleton, model.Bones ) );
			job.References.Add( job.Sequence );
		}
	}

	/// <summary>
	/// Decodes a sequence, and the other entries of its blend grid (a run's strafe directions, an aim grid's up and down
	/// poses) as <c>&lt;sequence&gt;_blend&lt;index&gt;</c>, the index being the entry's place in the grid
	/// (row * columns + column). Entries often repeat one animation (a jump that looks the same in every direction): each
	/// is added once.
	/// </summary>
	static void DecodeAll( Job job, ModelAsset model )
	{
		var anims = job.Sequence.Anims;
		var main = DefaultEntry( job.Sequence );
		job.Animation = Decode( job.Sequence, main, job.Guid, job.Skeleton, model.Bones, job.References );
		var added = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { anims[main].Name };
		for ( var e = 0; e < anims.Length; e++ )
		{
			if ( added.Add( anims[e].Name ) )
				job.Blends.Add( Decode( job.Sequence, e, job.Guid, job.Skeleton, model.Bones, job.References ) with { Name = $"{job.Animation.Name}_blend{e}" } );
		}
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
		// Channels the animation doesn't store take the model's bind pose (some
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
		var wanted = new int[count];
		for ( var k = 0; k < count; k++ ) wanted[k] = k;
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
		var samples = new Transform[count * stride];
		for ( var a = 0; a < stride; a++ )
		{
			var i = animated[a];
			var j = map[i];
			var s = slot[j];
			var previous = default( AnimBoneTransform );
			var converted = default( Transform );
			for ( var k = 0; k < count; k++ )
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

		return new ModelAnimationData( ShortName( seq.Name, guid ), fps, seq.Looping, delta, count, baseFrame, animated.ToArray(), samples );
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

	/// <summary>"animseq/humans/class/medium/pilot_medium_wraith/idle.rseq" to "idle".</summary>
	internal static string ShortName( string name, ulong guid )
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
