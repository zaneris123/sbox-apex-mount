using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ApexMount.Formats;

/// <summary>A bone's local transform (relative to its parent), in the Source coordinate system of the model.</summary>
public readonly record struct AnimBoneTransform( System.Numerics.Vector3 Position, System.Numerics.Quaternion Rotation, System.Numerics.Vector3 Scale )
{
	public static AnimBoneTransform FromBind( ModelAsset.Bone bone ) => new( bone.Position, bone.Rotation, bone.Scale );

	/// <summary>Whether two transforms hold the same float bits (unlike ==, tells 0 from -0 and matches NaNs by bits).</summary>
	public static bool SameBits( in AnimBoneTransform a, in AnimBoneTransform b ) =>
		Bits( a.Position.X ) == Bits( b.Position.X ) && Bits( a.Position.Y ) == Bits( b.Position.Y ) && Bits( a.Position.Z ) == Bits( b.Position.Z )
		&& Bits( a.Rotation.X ) == Bits( b.Rotation.X ) && Bits( a.Rotation.Y ) == Bits( b.Rotation.Y ) && Bits( a.Rotation.Z ) == Bits( b.Rotation.Z )
		&& Bits( a.Rotation.W ) == Bits( b.Rotation.W )
		&& Bits( a.Scale.X ) == Bits( b.Scale.X ) && Bits( a.Scale.Y ) == Bits( b.Scale.Y ) && Bits( a.Scale.Z ) == Bits( b.Scale.Z );

	static int Bits( float f ) => BitConverter.SingleToInt32Bits( f );
}

/// <summary>
/// Many frames of one animation (<see cref="AnimDesc.GetFrames"/>), in skeleton order. Bones listed in
/// <see cref="Varying"/> have one transform per frame in <see cref="Values"/> (<c>[frame * Varying.Length + i]</c>); every
/// other bone has the same transform, <see cref="Constant"/>, in all frames.
/// </summary>
public sealed record AnimFrames( int Count, AnimBoneTransform[] Constant, int[] Varying, AnimBoneTransform[] Values )
{
	/// <summary>Writes the whole pose of frame <paramref name="frame"/> into <paramref name="pose"/>.</summary>
	public void GetPose( int frame, AnimBoneTransform[] pose )
	{
		Constant.CopyTo( pose, 0 );
		var row = frame * Varying.Length;
		for ( var i = 0; i < Varying.Length; i++ ) pose[Varying[i]] = Values[row + i];
	}
}

/// <summary>
/// An Apex Legends animation sequence (<c>aseq</c>, asset version 16): a Respawn <c>mstudioseqdesc</c> with its
/// animations (<c>mstudioanimdesc</c>), whose compressed bone tracks live in <c>asqd</c> assets and, for long
/// animations, in the starpak. See <see cref="AnimSequenceFormat"/> for the layouts.
/// <para>Bone data is stored per bone of the skeleton the sequence was authored for: the rig (<see cref="AnimRig"/>)
/// that lists it, or the model itself for sequences listed directly in <see cref="ModelAsset.AnimSequenceGuids"/>.
/// The sequence does not record its bone count, so a skeleton has to be given to <see cref="Read"/>.</para>
/// </summary>
public sealed class AnimSequence
{
	public const string TypeName = "aseq";
	public const int SupportedVersion = 16;
	public const int AssetHeaderSize = 0x40;

	/// <summary>Sequence flag: the sequence loops (Source <c>STUDIO_LOOPING</c>).</summary>
	public const uint FlagLooping = 0x1;
	/// <summary>Sequence/animation flag: the data is a delta (additive) on top of another pose (<c>STUDIO_DELTA</c>).</summary>
	public const uint FlagDelta = 0x4;
	/// <summary>Sequence flag: additive layer applied after the base pose (<c>STUDIO_POST</c>).</summary>
	public const uint FlagPost = 0x10;
	/// <summary>Animation flag: no data, every bone is at its reference pose (or zero for deltas) (<c>STUDIO_ALLZEROS</c>).</summary>
	public const uint FlagAllZeros = 0x20;

	public ulong Guid { get; private init; }
	/// <summary>Sequence name (label), e.g. <c>animseq/humans/class/medium/.../idle.rseq</c>.</summary>
	public string Name { get; private init; }
	/// <summary>Activity name, e.g. <c>ACT_MP_STAND_IDLE</c>, or empty.</summary>
	public string Activity { get; private init; }
	/// <summary>Activity id (-1 when none; resolved at runtime by name in Respawn's games).</summary>
	public int ActivityId { get; private init; }
	public int ActivityWeight { get; private init; }
	/// <summary>Sequence flags (Source <c>STUDIO_*</c> values, see the constants).</summary>
	public uint Flags { get; private init; }
	public bool Looping => (Flags & FlagLooping) != 0;
	public bool IsDelta => (Flags & FlagDelta) != 0;
	public System.Numerics.Vector3 BoundsMin { get; private init; }
	public System.Numerics.Vector3 BoundsMax { get; private init; }
	public float FadeIn { get; private init; }
	public float FadeOut { get; private init; }
	/// <summary>Blend grid size (columns, rows); <see cref="Anims"/> has columns * rows entries.</summary>
	public (int X, int Y) BlendGrid { get; private init; }
	/// <summary>Pose parameter indices driving the blend grid (-1 when unused).</summary>
	public (int X, int Y) BlendParams { get; private init; }
	/// <summary>Pose parameter values at the grid's first column and row.</summary>
	public (float X, float Y) BlendStart { get; private init; }
	/// <summary>Pose parameter values at the grid's last column and row.</summary>
	public (float X, float Y) BlendEnd { get; private init; }
	/// <summary>Per-bone weights for layered sequences (null when all bones weigh 1).</summary>
	public float[] BoneWeights { get; private init; }
	/// <summary>The blended animations; <c>Anims[0]</c> is the one played for a non-blended sequence.</summary>
	public AnimDesc[] Anims { get; private init; }
	/// <summary>Assets the sequence references (asset header +0x20), typically prop models.</summary>
	public ulong[] ReferencedGuids { get; private init; }
	public ModelAsset.Bone[] Skeleton { get; private init; }

	/// <summary>Frames per second of the first animation.</summary>
	public float Fps => Anims.Length > 0 ? Anims[0].Fps : 30f;
	/// <summary>Frame count of the first animation.</summary>
	public int FrameCount => Anims.Length > 0 ? Anims[0].FrameCount : 1;
	public float Duration => FrameCount > 1 && Fps > 0 ? (FrameCount - 1) / Fps : 0;

	public override string ToString() => $"{Name} ({FrameCount} frames @ {Fps} fps{(Looping ? ", looping" : "")}, {Anims.Length} anims)";

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == TypeName && asset.Version == SupportedVersion && asset.HeaderSize >= AssetHeaderSize;

	/// <summary>Local bone transforms of the first animation at a frame, in <see cref="Skeleton"/> order.</summary>
	public AnimBoneTransform[] GetFrame( int frame ) => GetFrame( frame, 0 );

	/// <summary>Local bone transforms of animation <paramref name="anim"/> at a frame, in <see cref="Skeleton"/> order.</summary>
	public AnimBoneTransform[] GetFrame( int frame, int anim ) => Anims[anim].GetFrame( frame );

	/// <summary>
	/// Local bone transforms at <paramref name="frame"/>, remapped by name onto another skeleton (typically the model's
	/// bones when the sequence comes from a rig). Bones the sequence does not have, and channels the animation does not
	/// store, take the target's bind pose (some rigs store their bind pose at 1/100 scale, so the target's is preferred).
	/// </summary>
	public AnimBoneTransform[] GetFrame( int frame, ModelAsset.Bone[] target, int anim = 0 )
	{
		var map = BoneMap( target );
		var initial = new AnimBoneTransform[Skeleton.Length];
		for ( var i = 0; i < initial.Length; i++ ) initial[i] = AnimBoneTransform.FromBind( Skeleton[i] );
		for ( var i = 0; i < target.Length; i++ )
			if ( map[i] >= 0 ) initial[map[i]] = AnimBoneTransform.FromBind( target[i] );
		return Remap( Anims[anim].GetFrame( frame, initial ), target );
	}

	/// <summary>Remaps transforms in <see cref="Skeleton"/> order onto <paramref name="target"/> by bone name.</summary>
	public AnimBoneTransform[] Remap( AnimBoneTransform[] pose, ModelAsset.Bone[] target )
	{
		var map = BoneMap( target );
		var result = new AnimBoneTransform[target.Length];
		for ( var i = 0; i < target.Length; i++ )
			result[i] = map[i] >= 0 ? pose[map[i]] : AnimBoneTransform.FromBind( target[i] );
		return result;
	}

	/// <summary>For each target bone, the index of the bone of the same name in <see cref="Skeleton"/>, or -1.</summary>
	public int[] BoneMap( ModelAsset.Bone[] target )
	{
		var byName = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < Skeleton.Length; i++ )
			byName.TryAdd( Skeleton[i].Name, i );
		var map = new int[target.Length];
		for ( var i = 0; i < target.Length; i++ )
			map[i] = byName.TryGetValue( target[i].Name, out var j ) ? j : -1;
		return map;
	}

	/// <summary>Reads a sequence using the bones of its rig.</summary>
	public static AnimSequence Read( RPak pak, RPak.Asset asset, AnimRig rig, Func<ulong, (RPak Pak, RPak.Asset Asset)?> resolveAsset,
		Func<string, StarPak> resolveStarPak ) => Read( pak, asset, rig.Bones, resolveAsset, resolveStarPak );

	/// <summary>
	/// Reads a sequence. <paramref name="skeleton"/> is the bone list the data is stored for (the rig's bones, or the
	/// model's for sequences listed in the model). <paramref name="resolveAsset"/> finds the <c>asqd</c> data assets by
	/// GUID (they are normally in the same pak; null uses <paramref name="pak"/> only). <paramref name="resolveStarPak"/>
	/// opens a starpak by its path in <see cref="RPak.StarPaks"/>, or returns null; without it the streamed
	/// frames of long animations show frame 0.
	/// </summary>
	public static AnimSequence Read( RPak pak, RPak.Asset asset, ModelAsset.Bone[] skeleton,
		Func<ulong, (RPak Pak, RPak.Asset Asset)?> resolveAsset, Func<string, StarPak> resolveStarPak )
	{
		var where = $"{pak.Name}: anim sequence {asset.Guid:X16}";
		if ( asset.TypeName != TypeName )
			throw new InvalidDataException( $"{where}: not an anim sequence ({asset.TypeName})." );
		if ( asset.Version != SupportedVersion )
			throw new NotSupportedException( $"{where}: anim sequence version {asset.Version} is not supported (only {SupportedVersion})." );
		skeleton ??= Array.Empty<ModelAsset.Bone>();

		var h = pak.Read( asset.Header, AssetHeaderSize );
		var dataPtr = AnimRead.Ptr( h, 0 );
		if ( !AnimRead.InPak( pak, dataPtr ) )
			throw new InvalidDataException( $"{where}: seqdesc pointer {dataPtr} is outside the pak." );
		// The seqdesc is read as far as its parts reach (it is a few hundred bytes; its page can be megabytes).
		var w = new AnimRead.Window( pak, dataPtr, 0x400 );
		var d = w.Need( 0x58 );
		var namePtr = AnimRead.Ptr( h, 8 );
		var name = AnimRead.InPak( pak, namePtr ) ? pak.ReadString( namePtr ) : null;
		where = $"{pak.Name}: anim sequence {name ?? asset.Guid.ToString( "X16" )}";

		var refs = AnimRead.Guids( pak, AnimRead.Ptr( h, 0x20 ), AnimRead.U16( h, 0x18 ), where );

		// Streamed data: the whole starpak entry is read on first use.
		var streamSize = AnimRead.I32( h, 0x1C );
		Func<byte[]> stream = null;
		if ( asset.StarpakOffset != -1 && streamSize > 0 && resolveStarPak != null )
		{
			byte[] cached = null;
			var path = asset.StarpakIndex < pak.StarPaks.Length ? pak.StarPaks[asset.StarpakIndex] : null;
			stream = () =>
			{
				if ( cached != null ) return cached;
				var sp = path == null ? null : resolveStarPak( path );
				var size = (long)streamSize;
				if ( sp != null && sp.TryGetEntry( asset.StarpakOffset, out var entry ) ) size = Math.Max( size, entry.Size );
				if ( sp != null ) size = Math.Min( size, sp.Length - asset.StarpakDataOffset );
				cached = sp?.ReadRaw( asset.StarpakDataOffset, (int)size ) ?? Array.Empty<byte>();
				return cached;
			};
		}

		int Off( int o ) => AnimRead.Off( d, o );
		System.Numerics.Vector3 V3( int o ) => new( AnimRead.F32( d, o ), AnimRead.F32( d, o + 4 ), AnimRead.F32( d, o + 8 ) );
		// Strings are read up to 512 bytes (AnimRead.String), so make that much available past their start.
		string Str( int o ) { d = w.Need( (long)o + 512 ); return AnimRead.String( d, o ); }

		var flags = (uint)AnimRead.I32( d, 0x04 );
		var blendCount = AnimRead.U16( d, 0x28 );
		var animIndex = Off( 0x2A );
		d = w.Need( (long)animIndex + blendCount * 2 );
		if ( blendCount > 1024 || animIndex + blendCount * 2 > d.Length )
			throw new InvalidDataException( $"{where}: bad animation index ({blendCount} at 0x{animIndex:X})." );
		var weightIndex = Off( 0x50 );

		float[] weights = null;
		if ( weightIndex != 0 && weightIndex != animIndex && skeleton.Length > 0 )
			d = w.Need( (long)weightIndex + skeleton.Length * 4 );
		if ( weightIndex != 0 && weightIndex != animIndex && skeleton.Length > 0 && weightIndex + skeleton.Length * 4 <= d.Length )
		{
			weights = new float[skeleton.Length];
			for ( var i = 0; i < weights.Length; i++ ) weights[i] = AnimRead.F32( d, weightIndex + i * 4 );
		}

		var anims = new AnimDesc[blendCount];
		for ( var i = 0; i < blendCount; i++ )
		{
			var ad = AnimRead.Off( d, animIndex + i * 2 );
			anims[i] = AnimDesc.Read( w, ad, skeleton, flags, pak, resolveAsset, stream, $"{where} anim {i}" );
		}

		var label = name ?? Str( Off( 0x00 ) );
		var activity = Str( Off( 0x02 ) ) ?? "";
		return new AnimSequence
		{
			Guid = asset.Guid,
			Name = label,
			Activity = activity,
			ActivityId = (short)AnimRead.U16( d, 0x08 ),
			ActivityWeight = (short)AnimRead.U16( d, 0x0A ),
			Flags = flags,
			BoundsMin = V3( 0x10 ),
			BoundsMax = V3( 0x1C ),
			BlendParams = ((short)AnimRead.U16( d, 0x2C ), (short)AnimRead.U16( d, 0x2E )),
			BlendStart = (AnimRead.F32( d, 0x30 ), AnimRead.F32( d, 0x34 )),
			BlendEnd = (AnimRead.F32( d, 0x38 ), AnimRead.F32( d, 0x3C )),
			FadeIn = AnimRead.F32( d, 0x40 ),
			FadeOut = AnimRead.F32( d, 0x44 ),
			BlendGrid = (d[0x54], d[0x55]),
			BoneWeights = weights,
			Anims = anims,
			ReferencedGuids = refs,
			Skeleton = skeleton,
		};
	}
}

/// <summary>One animation of a sequence (an <c>mstudioanimdesc</c>).</summary>
public sealed class AnimDesc
{
	public string Name { get; private init; }
	public float Fps { get; private init; }
	/// <summary>Animation flags (<c>STUDIO_*</c>): 0x1 looping, 0x4 delta, 0x20 all zeros, 0x40 unknown.</summary>
	public uint Flags { get; private init; }
	public int FrameCount { get; private init; }
	public bool IsDelta => (Flags & AnimSequence.FlagDelta) != 0;
	public bool AllZeros => (Flags & AnimSequence.FlagAllZeros) != 0;
	/// <summary>GUID of the <c>asqd</c> asset holding the in-pak track data, or 0.</summary>
	public ulong DataGuid { get; private init; }
	/// <summary>Frames per section (each section stores one more frame, the first of the next), or 0 when unsectioned.</summary>
	public int SectionFrames { get; private init; }
	/// <summary>
	/// Frames at the end of a sectioned animation that are stored in the in-pak data block at offset 0, which holds
	/// frames <c>[FrameCount - EndFrames, FrameCount - 1]</c> followed by a copy of frame 0 (for looping). Always 16.
	/// </summary>
	public int EndFrames { get; private init; }
	/// <summary>
	/// Section table: one entry per regular section, then one more entry (an in-pak block holding a single static pose;
	/// its use is unknown). &gt;= 0 is an offset in the <c>asqd</c> data, &lt; 0 is <c>~offset</c> in the streamed data.
	/// </summary>
	public int[] Sections { get; private init; }
	/// <summary>Number of regular sections (covering frames 0 to <c>FrameCount - EndFrames - 1</c>).</summary>
	public int RegularSections => Math.Max( 0, Sections.Length - 1 );
	public bool HasStreamedSections { get; private init; }
	/// <summary>True when streamed sections could not be loaded; those frames then show frame 0.</summary>
	public bool StreamMissing => HasStreamedSections && (_stream == null || _stream().Length == 0);

	/// <summary>
	/// The <c>asqd</c> asset holding the in-pak track data, or null. Its data is read the first time it is needed, so
	/// sequences can be read first and their data afterwards, in pak order (<see cref="LoadData"/>).
	/// </summary>
	public (RPak Pak, RPak.Asset Asset)? DataAsset { get; private init; }

	private ModelAsset.Bone[] _skeleton;
	internal byte[] InPakData => Data;
	internal byte[] StreamData => _stream?.Invoke();
	private byte[] _dataRead;
	private bool _dataLoaded;
	private readonly object _dataGate = new();

	/// <summary>The in-pak track data (null when there is none), read on first use.</summary>
	private byte[] Data
	{
		get
		{
			lock ( _dataGate )
			{
				if ( !_dataLoaded )
				{
					if ( DataAsset is { } f )
					{
						var p = AnimRead.Ptr( f.Pak.Read( f.Asset.Header, 8 ), 0 );
						if ( AnimRead.InPak( f.Pak, p ) ) _dataRead = ReadTrackData( f.Pak, p, Sections, _skeleton.Length );
					}
					_dataLoaded = true;
				}
				return _dataRead;
			}
		}
	}

	/// <summary>Reads the in-pak track data and the streamed data now, if not read yet.</summary>
	public void LoadData()
	{
		_ = Data;
		if ( HasStreamedSections ) _ = _stream?.Invoke();
	}
	private Func<byte[]> _stream;
	private string _where;

	internal static AnimDesc Read( AnimRead.Window w, int ad, ModelAsset.Bone[] skeleton, uint seqFlags, RPak pak,
		Func<ulong, (RPak Pak, RPak.Asset Asset)?> resolveAsset, Func<byte[]> stream, string where )
	{
		var d = w.Need( (long)ad + 0x30 );
		if ( ad <= 0 || ad + 0x30 > d.Length )
			throw new InvalidDataException( $"{where}: animdesc at 0x{ad:X} is outside the seqdesc." );
		var frames = AnimRead.I32( d, ad + 0x08 );
		if ( frames < 0 || frames > 1_000_000 )
			throw new InvalidDataException( $"{where}: {frames} frames." );
		var guid = BitConverter.ToUInt64( d, ad + 0x18 );
		var sectionIndex = AnimRead.Off( d, ad + 0x2A );
		var stall = AnimRead.U16( d, ad + 0x2C );
		var sectionFrames = AnimRead.U16( d, ad + 0x2E );

		int[] sections = Array.Empty<int>();
		if ( sectionIndex != 0 && sectionFrames > 0 )
		{
			// Regular sections cover frames [0, frames - stall - 1]; the last stall frames are in the in-pak block at
			// offset 0. The table has one extra entry after the regular sections.
			var count = Math.Max( 1, (frames - stall + sectionFrames - 1) / sectionFrames ) + 1;
			d = w.Need( (long)ad + sectionIndex + count * 4L );
			if ( ad + sectionIndex + count * 4 > d.Length )
				throw new InvalidDataException( $"{where}: section table is outside the seqdesc." );
			sections = new int[count];
			for ( var i = 0; i < count; i++ ) sections[i] = AnimRead.I32( d, ad + sectionIndex + i * 4 );
		}

		// The data asset is found now; its track data is read on first use (see DataAsset).
		(RPak Pak, RPak.Asset Asset)? dataAsset = null;
		if ( guid != 0 )
		{
			var found = resolveAsset?.Invoke( guid );
			if ( found == null )
			{
				var local = Array.Find( pak.Assets, a => a.Guid == guid );
				if ( local.Guid == guid && local.TypeName == "asqd" ) found = (pak, local);
			}
			if ( found == null )
				throw new InvalidDataException( $"{where}: data asset {guid:X16} not found." );
			dataAsset = found;
		}

		var hasStreamed = Array.Exists( sections, s => s < 0 );
		var nameAt = ad + AnimRead.Off( d, ad + 0x0C );
		d = w.Need( (long)nameAt + 512 );
		return new AnimDesc
		{
			Name = AnimRead.String( d, nameAt ) ?? "",
			Fps = AnimRead.F32( d, ad ),
			Flags = (uint)AnimRead.U16( d, ad + 0x04 ),
			FrameCount = frames,
			DataGuid = guid,
			SectionFrames = sections.Length > 0 ? sectionFrames : 0,
			EndFrames = sections.Length > 0 ? stall : 0,
			Sections = sections,
			HasStreamedSections = hasStreamed,
			_skeleton = skeleton,
			DataAsset = dataAsset,
			_stream = hasStreamed ? stream : null,
			_where = where,
		};
	}

	/// <summary>
	/// Reads the in-pak track data (<c>asqd</c>) as far as the blocks the animation uses reach: the block at offset 0
	/// and the in-pak sections, each a bone flag array followed by one sized record per flagged bone. The data's page
	/// can be megabytes long. When a block doesn't parse as that, the whole rest of the page is read, as before.
	/// </summary>
	static byte[] ReadTrackData( RPak pak, RPak.PagePtr p, int[] sections, int boneCount )
	{
		var w = new AnimRead.Window( pak, p, 0x1000 );
		if ( boneCount == 0 )
			return w.Data;
		long end = 0;
		var starts = new List<int> { 0 };
		foreach ( var s in sections )
			if ( s > 0 ) starts.Add( s );
		foreach ( var start in starts )
		{
			var e = TrackBlockEnd( w, start, boneCount );
			if ( e < 0 ) return w.Need( long.MaxValue );
			end = Math.Max( end, e );
		}
		return w.Need( end );
	}

	/// <summary>End of one block of track data (see <see cref="ReadTrackData"/>), or -1 when it doesn't parse.</summary>
	static long TrackBlockEnd( AnimRead.Window w, int start, int boneCount )
	{
		long off = start + AnimTrackDecoder.FlagBytes( boneCount );
		var d = w.Need( off );
		if ( off > d.Length ) return -1;
		for ( var b = 0; b < boneCount; b++ )
		{
			var f = AnimTrackDecoder.BoneFlags( d, start, b );
			if ( f == 0 ) continue;
			if ( (f & ~7) != 0 ) return -1;
			d = w.Need( off + 2 );
			if ( off + 2 > d.Length ) return -1;
			var size = AnimRead.U16( d, (int)off ) & 0x1FFF;
			if ( size < 2 ) return -1;
			off += size;
		}
		return off;
	}

	public override string ToString() => $"{Name} ({FrameCount} frames @ {Fps} fps, flags 0x{Flags:X})";

	/// <summary>First frame stored in the end block (frames from here on come from the in-pak block at offset 0).</summary>
	public int EndStart => Sections.Length > 0 ? Math.Max( FrameCount - EndFrames, 0 ) : FrameCount;

	/// <summary>Frames covered by regular section <paramref name="s"/>, inclusive (sections share their boundary frame).</summary>
	public (int First, int Last) SectionRange( int s )
	{
		var first = s * SectionFrames;
		return (first, Math.Min( first + SectionFrames, EndStart - 1 ));
	}

	/// <summary>
	/// Where a frame's data is: block (in-pak data or the streamed data), section start offset in it, and the frame
	/// within the section. Returns false when the data is not available (streamed data missing).
	/// </summary>
	private bool Locate( int frame, out byte[] block, out int start, out int local )
	{
		block = Data; start = 0; local = frame;
		if ( Sections.Length == 0 ) return Data != null;
		if ( frame >= EndStart ) { local = frame - EndStart; return Data != null; }
		var s = Math.Min( frame / SectionFrames, RegularSections - 1 );
		local = frame - s * SectionFrames;
		var v = Sections[s];
		if ( v >= 0 ) { start = v; return Data != null; }
		var streamed = _stream?.Invoke();
		if ( streamed == null || streamed.Length == 0 ) { block = null; return false; }
		block = streamed; start = ~v;
		return true;
	}

	/// <summary>
	/// Checks the structure of all the data this animation can reach (end block, in-pak and streamed sections).
	/// Returns null when every track decodes to the right number of frames, else the first problem found.
	/// </summary>
	public string Validate()
	{
		if ( AllZeros || _skeleton.Length == 0 ) return null;
		if ( Data == null && !HasStreamedSections ) return null; // no data at all: reference pose
		if ( Sections.Length == 0 )
			return Check( Data, 0, Math.Max( 1, FrameCount ), "data" );
		if ( Data != null )
		{
			var e = Check( Data, 0, FrameCount - EndStart + 1, "end block" );
			if ( e != null ) return e;
		}
		for ( var s = 0; s < Sections.Length; s++ )
		{
			var v = Sections[s];
			byte[] block = v >= 0 ? Data : _stream?.Invoke();
			if ( block == null || block.Length == 0 ) { if ( v >= 0 ) return $"section {s}: no in-pak data"; continue; }
			var (first, last) = s < RegularSections ? SectionRange( s ) : (0, 0);
			var e = Check( block, v >= 0 ? v : ~v, last - first + 1, s < RegularSections ? $"section {s}" : "pose section" );
			if ( e != null ) return e;
		}
		return null;
	}

	private string Check( byte[] block, int start, int frames, string what )
	{
		if ( block == null ) return $"{what}: no data";
		if ( start < 0 || start + AnimTrackDecoder.FlagBytes( _skeleton.Length ) > block.Length ) return $"{what}: offset 0x{start:X} is outside the data";
		var e = AnimTrackDecoder.ValidateSection( block, start, frames, _skeleton.Length, out _ );
		return e == null ? null : $"{what}: {e}";
	}

	/// <summary>
	/// Local bone transforms at many frames at once, in skeleton order: the same values as calling
	/// <see cref="GetFrame(int, AnimBoneTransform[])"/> for each, but each section's data is decoded in one pass.
	/// <paramref name="frames"/> are clamped to the animation, in any order.
	/// </summary>
	public AnimFrames GetFrames( int[] frames, AnimBoneTransform[] initial )
	{
		var bones = _skeleton;
		var delta = IsDelta;
		var template = new AnimBoneTransform[bones.Length];
		for ( var i = 0; i < bones.Length; i++ )
			template[i] = delta ? new AnimBoneTransform( System.Numerics.Vector3.Zero, System.Numerics.Quaternion.Identity, System.Numerics.Vector3.Zero )
				: initial != null && i < initial.Length ? initial[i] : AnimBoneTransform.FromBind( bones[i] );
		if ( AllZeros || Data == null && !HasStreamedSections || bones.Length == 0 )
			return new AnimFrames( frames.Length, template, Array.Empty<int>(), Array.Empty<AnimBoneTransform>() );

		// Group the frames by the block of data they are in (as GetFrame locates them).
		var groups = new List<(byte[] Block, int Start, List<(int Index, int Local)> Frames)>();
		var noData = new List<int>();
		for ( var k = 0; k < frames.Length; k++ )
		{
			var frame = Math.Clamp( frames[k], 0, Math.Max( 0, FrameCount - 1 ) );
			if ( !Locate( frame, out var block, out var start, out var local ) )
			{
				// Streamed data missing: show frame 0, which the end block repeats after the last frame.
				if ( Data == null ) { noData.Add( k ); continue; }
				block = Data; start = 0; local = FrameCount - EndStart;
			}
			var g = groups.Count - 1;
			if ( g < 0 || groups[g].Block != block || groups[g].Start != start )
				g = groups.FindIndex( x => x.Block == block && x.Start == start );
			if ( g < 0 ) { groups.Add( (block, start, new List<(int, int)>()) ); g = groups.Count - 1; }
			groups[g].Frames.Add( (k, local) );
		}

		// Parse each block's bone records once. A bone changes between frames if it is animated in some block, or its
		// static pose differs between blocks (or from the reference pose shown where streamed data is missing).
		var parsed = new (AnimBoneTransform[] Pose, AnimTrackDecoder.AnimatedRecord[] Records)[groups.Count];
		var animatedAnywhere = new bool[bones.Length];
		for ( var g = 0; g < groups.Count; g++ )
		{
			var pose = new AnimBoneTransform[template.Length];
			template.CopyTo( pose, 0 );
			var records = AnimTrackDecoder.ParseSection( groups[g].Block, groups[g].Start, bones, pose, _where );
			foreach ( var r in records ) animatedAnywhere[r.Bone] = true;
			parsed[g] = (pose, records);
		}
		var constant = groups.Count > 0 ? parsed[0].Pose : template;
		var varies = new bool[bones.Length];
		for ( var b = 0; b < bones.Length; b++ )
		{
			varies[b] = animatedAnywhere[b];
			for ( var g = 1; g < groups.Count && !varies[b]; g++ )
				varies[b] = !AnimBoneTransform.SameBits( parsed[g].Pose[b], constant[b] );
			if ( noData.Count > 0 && !AnimBoneTransform.SameBits( template[b], constant[b] ) )
				varies[b] = true;
		}
		var varying = Enumerable.Range( 0, bones.Length ).Where( b => varies[b] ).ToArray();
		var column = new int[bones.Length];
		for ( var v = 0; v < varying.Length; v++ ) column[varying[v]] = v;
		var stride = varying.Length;
		var result = new AnimBoneTransform[frames.Length * stride];

		// Then decode each block's frames, each track once, straight into the result.
		for ( var g = 0; g < groups.Count; g++ )
		{
			var (block, _, list) = groups[g];
			var (pose, records) = parsed[g];
			var locals = list.Select( x => x.Local ).Distinct().OrderBy( x => x ).ToArray();
			var rows = new int[list.Count];
			for ( var i = 0; i < list.Count; i++ ) rows[i] = Array.BinarySearch( locals, list[i].Local );
			foreach ( var b in varying )
			{
				var at = column[b];
				foreach ( var (index, _) in list )
					result[index * stride + at] = pose[b];
			}
			if ( records.Length == 0 ) continue;
			var x = new float[locals.Length];
			var y = new float[locals.Length];
			var z = new float[locals.Length];
			var values = new AnimBoneTransform[locals.Length];
			foreach ( var r in records )
			{
				AnimTrackDecoder.DecodeBone( block, r, locals, bones[r.Bone], pose[r.Bone], delta, x, y, z, values );
				var at = column[r.Bone];
				for ( var i = 0; i < list.Count; i++ )
					result[list[i].Index * stride + at] = values[rows[i]];
			}
		}
		foreach ( var k in noData )
			for ( var v = 0; v < stride; v++ )
				result[k * stride + v] = template[varying[v]];
		return new AnimFrames( frames.Length, constant, varying, result );
	}

	/// <summary>Local bone transforms at a frame (clamped to the animation), in skeleton order.</summary>
	public AnimBoneTransform[] GetFrame( int frame ) => GetFrame( frame, null );

	/// <summary>
	/// Local bone transforms at a frame, in skeleton order. Channels the animation does not store come from
	/// <paramref name="initial"/> (skeleton order), or the skeleton's bind pose when null. Deltas always start from zero.
	/// </summary>
	public AnimBoneTransform[] GetFrame( int frame, AnimBoneTransform[] initial )
	{
		var bones = _skeleton;
		var result = new AnimBoneTransform[bones.Length];
		var delta = IsDelta;
		for ( var i = 0; i < bones.Length; i++ )
			result[i] = delta ? new AnimBoneTransform( System.Numerics.Vector3.Zero, System.Numerics.Quaternion.Identity, System.Numerics.Vector3.Zero )
				: initial != null && i < initial.Length ? initial[i] : AnimBoneTransform.FromBind( bones[i] );
		if ( AllZeros || Data == null && !HasStreamedSections || bones.Length == 0 )
			return result;

		frame = Math.Clamp( frame, 0, Math.Max( 0, FrameCount - 1 ) );
		if ( !Locate( frame, out var block, out var start, out var local ) )
		{
			// Streamed data missing: show frame 0, which the end block repeats after the last frame.
			if ( Data == null ) return result;
			block = Data; start = 0; local = FrameCount - EndStart;
		}
		AnimTrackDecoder.DecodeSection( block, start, local, bones, result, delta, _where );
		return result;
	}
}
