using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using ApexMount.Oodle;

namespace ApexMount.Formats;

/// <summary>
/// An Apex Legends <c>mdl_</c> asset (asset version 21, RMDL "v16+" studiohdr), parsed into its structure: name,
/// bones, bodyparts/models/meshes, material GUIDs, bounds and a descriptor of the streamed geometry.
/// Vertex data itself is decoded by <see cref="ModelMesh"/>.
/// <para><b>Asset header</b> (0x60 bytes; pointers are 8 byte page pointers):</para>
/// <list type="table">
/// <item><term>+0x00</term><description>ptr studiohdr (the RMDL data, see below)</description></item>
/// <item><term>+0x08</term><description>ptr name, e.g. <c>mdl/weapons/arms/human_pov_cockpit.rmdl</c> (points into the studiohdr's string table)</description></item>
/// <item><term>+0x10</term><description>ptr, always null in the shipped files (unknown; physics?)</description></item>
/// <item><term>+0x18</term><description>ptr to an in-pak copy of the whole streamed geometry entry (same bytes as the
/// starpak entry, unaligned), or null. Set for 30,115 of the 36,500 models (a quarter in common.rpak, nearly all in
/// map paks).</description></item>
/// <item><term>+0x20</term><description>ptr u64[] anim rig GUIDs (<c>arig</c>)</description></item>
/// <item><term>+0x28</term><description>u32 anim rig count</description></item>
/// <item><term>+0x2C</term><description>u32 streamed geometry size in the starpak (4 KiB aligned; equals the starpak entry size)</description></item>
/// <item><term>+0x30</term><description>float3 bounds min, float3 bounds max (+0x3C)</description></item>
/// <item><term>+0x48</term><description>u16 unknown (always 0)</description></item>
/// <item><term>+0x4A</term><description>u16 anim sequence count</description></item>
/// <item><term>+0x50</term><description>ptr u64[] anim sequence GUIDs (<c>aseq</c>)</description></item>
/// <item><term>+0x58</term><description>ptr, always null (unknown)</description></item>
/// </list>
/// <para><b>Studiohdr offsets.</b> Offsets are u16. When bit 0 is set the offset is scaled: the real value is
/// <c>(v &amp; ~1) &lt;&lt; 4</c> (used by the larger, &gt; 64 KiB headers). Most header offsets are relative to the
/// studiohdr; the newer ones (+0xB0, +0xC4, +0xC8) are relative to the field. Offsets inside structures are relative
/// to the structure. See <see cref="DecodeOffset"/>.</para>
/// <list type="table">
/// <item><term>+0x00</term><description>u32 flags</description></item>
/// <item><term>+0x04</term><description>u32 checksum</description></item>
/// <item><term>+0x08</term><description>u16 name offset (full name); +0x0A char[32] last 32 characters of the name</description></item>
/// <item><term>+0x2C</term><description>float mass</description></item>
/// <item><term>+0x38</term><description>float3 illumination position</description></item>
/// <item><term>+0x44</term><description>float3 hull min, +0x50 hull max, +0x5C view bbox min, +0x68 view bbox max</description></item>
/// <item><term>+0x74</term><description>u16 bone count, +0x76 bone offset (0xC each), +0x78 bone data offset (0x10 each)</description></item>
/// <item><term>+0x7A</term><description>u16 local sequence count, +0x7C offset</description></item>
/// <item><term>+0x83</term><description>u8 attachment count, +0x84 u16 offset (see <see cref="ModelAttachment"/>)</description></item>
/// <item><term>+0x86</term><description>u16 node count, +0x88 node name offset, +0x8A node data offset</description></item>
/// <item><term>+0x8C</term><description>u16 IK chain count, +0x8E offset</description></item>
/// <item><term>+0x90</term><description>u16 texture (material) count, +0x92 offset of u64 material GUIDs</description></item>
/// <item><term>+0x94</term><description>u16 skin ref count, +0x96 skin family count, +0x98 skin table offset (u16
/// [families][refs]), followed by u16 name offsets (studiohdr relative) for families 1..n-1</description></item>
/// <item><term>+0x9A</term><description>u16 bodypart count, +0x9C offset</description></item>
/// <item><term>+0xA8</term><description>u16 key values offset (<c>mdlkeyvalue{...}</c>)</description></item>
/// <item><term>+0xB0</term><description>u16 offset (field relative) of the LOD bone list (u16 bone indices)</description></item>
/// <item><term>+0xB2</term><description>u16 LOD bone list length; +0xB4 u16[5] bones used per LOD (prefix of the list)</description></item>
/// <item><term>+0xC4</term><description>u16 offset (field relative) of the geometry group table, +0xC6 u16 group count</description></item>
/// <item><term>+0xC8</term><description>u16 offset (field relative) of the LOD switch distances, +0xCA u16 LOD count</description></item>
/// <item><term>+0xD8</term><description>u16 source file name offset (always 0xF4, the end of the header)</description></item>
/// <item><term>+0xDA</term><description>u16 linear bone table offset (bone transforms, structure of arrays)</description></item>
/// <item><term>+0xE6</term><description>u16 collision data offset, +0xE8 u8 movement shape index (see <see cref="ModelCollision"/>)</description></item>
/// </list>
/// <para>Bone (0xC): u32 contents, u8 unknown, u8 surface prop lookup, u16 surface prop name, u16 unknown, u16 name.
/// Bone data (0x10): i16 parent, u16 unknown, u32 flags, u8 unknown (0xFF or a small index), u8 procedural type, u16
/// procedural offset, u32 unknown. Linear bones: u16 count then u16 offsets (relative to the table) of: u32 flags, i16
/// parent, float3 position, float4 quaternion, float3 euler rotation, float3x4 pose-to-bone, float4 (always zero),
/// float3 scale.</para>
/// <para>Bodypart (0x10): u16 name, u16 model offset, i32 base, i32 model count, i32 offset of the first mesh.
/// Model (0xA): u16 name, u16 total mesh count (= A * (1 + B)), u16 A = meshes with geometry, u16 B = variant count
/// (extra copies of the A meshes, fx blend shapes), u16 mesh offset.
/// Mesh (0x14): u16 material (skin ref index), u16 mesh id (running index over the whole model), u32 unknown,
/// float3 center.</para>
/// <para><b>Geometry</b> (see <see cref="StreamedGeometry"/>): always in the asset's main starpak entry (the optional
/// starpak is never used by models), and in the pak too when the asset header +0x18 is set. The entry is the
/// geometry groups back to back; each group decompresses (or is stored) to one block that
/// <see cref="ModelMesh.DecodeGroup"/> reads. Every LOD has the same mesh count, and LOD mesh <c>i</c> is the
/// studiohdr mesh with <see cref="Mesh.MeshId"/> <c>i</c> (empty meshes are kept with 0 vertices). Use
/// <see cref="ReadGroup"/> to get a group's decompressed bytes.</para>
/// </summary>
public sealed class ModelAsset
{
	public const string TypeName = "mdl_";
	public const int SupportedVersion = 21;
	public const int AssetHeaderSize = 0x60;
	/// <summary>The fixed part of the studiohdr; the source file name follows it.</summary>
	public const int StudioHeaderSize = 0xF4;

	/// <summary>A bone, with its bind pose relative to its parent.</summary>
	public readonly record struct Bone( string Name, int Parent, Vector3 Position, Quaternion Rotation, Vector3 Scale );

	/// <param name="MaterialIndex">Skin ref index; the material GUID is <see cref="GetMaterialGuid"/>.</param>
	/// <param name="MeshId">Running mesh index over the whole model (bodyparts, models, meshes in order). This is
	/// the index of the matching mesh in each geometry LOD (see <see cref="ModelMesh"/>).</param>
	public readonly record struct Mesh( int MaterialIndex, int MeshId );

	/// <param name="Meshes">The model's meshes (studiohdr model +0x04 count). Their <see cref="Mesh.MeshId"/>s index
	/// the geometry LOD meshes.</param>
	public sealed record Model( string Name, Mesh[] Meshes );

	public sealed record BodyPart( string Name, int Base, Model[] Models );

	/// <summary>One independently compressed block of the streamed geometry, holding one or more LODs.</summary>
	/// <param name="Offset">Offset in the geometry entry (starpak entry or in-pak copy), 16 byte aligned.</param>
	/// <param name="StoredSize">Bytes stored (compressed size when <paramref name="Compression"/> is 3).</param>
	/// <param name="Size">Decompressed size.</param>
	/// <param name="Compression">0 = stored, 3 = Oodle (Kraken in practice).</param>
	/// <param name="FirstLod">First LOD in the group.</param>
	/// <param name="LodCount">Number of LODs in the group.</param>
	/// <param name="LodMask">Bit mask of the LODs in the group.</param>
	public readonly record struct GeometryGroup( int Offset, int StoredSize, int Size, int Compression, int FirstLod, int LodCount, int LodMask );

	/// <summary>Where a model's vertex data is and how to read it.</summary>
	public sealed class StreamedGeometry
	{
		/// <summary>Index into <see cref="RPak.StarPaks"/> (or <see cref="RPak.OptStarPaks"/> when <see cref="IsOptional"/>), or -1.</summary>
		public int StarpakIndex { get; init; } = -1;
		public bool IsOptional { get; init; }
		/// <summary>Absolute offset of the entry in the starpak file (4 KiB aligned), or -1.</summary>
		public long StarpakOffset { get; init; } = -1;
		/// <summary>Size of the starpak entry (asset header +0x2C, 4 KiB aligned).</summary>
		public int StarpakSize { get; init; }
		/// <summary>The in-pak copy of the entry (asset header +0x18), or an invalid pointer when there is none.</summary>
		public RPak.PagePtr InPakData { get; init; } = new( -1, -1 );
		public bool HasInPakData => InPakData.IsValid && (InPakData.Index != 0 || InPakData.Offset != 0);
		/// <summary>The groups, in order; group 0 holds LOD 0.</summary>
		public GeometryGroup[] Groups { get; init; } = Array.Empty<GeometryGroup>();
		/// <summary>LOD switch distances, one per LOD.</summary>
		public float[] LodDistances { get; init; } = Array.Empty<float>();
		public int LodCount => LodDistances.Length;
		/// <summary>Bytes used by the groups (end of the last group).</summary>
		public int DataSize { get; init; }
	}

	public ulong Guid { get; private init; }
	public string Name { get; private init; }
	/// <summary>
	/// The studiohdr (RMDL data) from its start to the end of its page. All studiohdr offsets index into this. The tail
	/// may hold unrelated data after the model.
	/// </summary>
	public byte[] RawStudioHdr { get; private init; }

	public Bone[] Bones { get; private init; }
	public BodyPart[] BodyParts { get; private init; }
	/// <summary>Material (<c>matl</c>) GUIDs, indexed by texture index.</summary>
	public ulong[] MaterialGuids { get; private init; }
	/// <summary>Skin table: [family][skin ref] = index into <see cref="MaterialGuids"/>.</summary>
	public int[][] Skins { get; private init; }
	/// <summary>Skin family names; family 0 is "default".</summary>
	public string[] SkinNames { get; private init; }
	public ulong[] AnimRigGuids { get; private init; }
	public ulong[] AnimSequenceGuids { get; private init; }
	/// <summary>Bone indices, those every LOD uses first (+0xB4 has how many each LOD uses).</summary>
	public int[] LodBoneOrder { get; private init; }
	public StreamedGeometry Geometry { get; private init; }

	/// <summary>All meshes in mesh id order (bodyparts, models, meshes).</summary>
	public IEnumerable<Mesh> AllMeshes
	{
		get
		{
			foreach ( var bp in BodyParts )
				foreach ( var m in bp.Models )
					foreach ( var mesh in m.Meshes )
						yield return mesh;
		}
	}

	/// <summary>Material GUID of a mesh for a skin family, or 0.</summary>
	public ulong GetMaterialGuid( Mesh mesh, int skin = 0 )
	{
		if ( Skins.Length == 0 || MaterialGuids.Length == 0 ) return 0;
		var family = Skins[Math.Clamp( skin, 0, Skins.Length - 1 )];
		var tex = (uint)mesh.MaterialIndex < (uint)family.Length ? family[mesh.MaterialIndex] : mesh.MaterialIndex;
		return (uint)tex < (uint)MaterialGuids.Length ? MaterialGuids[tex] : 0;
	}

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == TypeName && asset.Version == SupportedVersion && asset.HeaderSize >= AssetHeaderSize;

	/// <summary>
	/// Decodes a studiohdr u16 offset: bit 0 set means <c>(v &amp; ~1) &lt;&lt; 4</c>, else the value itself.
	/// </summary>
	public static int DecodeOffset( ushort v ) => (v & 1) != 0 ? (v & 0xFFFE) << 4 : v;

	public override string ToString() => $"{Name} ({Bones.Length} bones, {BodyParts.Length} bodyparts, {MaterialGuids.Length} materials)";

	// ------------------------------------------------------------------ parsing

	public static ModelAsset Read( RPak pak, RPak.Asset asset )
	{
		var where = $"{pak.Name}: model {asset.Guid:X16}";
		if ( asset.TypeName != TypeName )
			throw new InvalidDataException( $"{where}: not a model ({asset.TypeName})." );
		if ( asset.Version != SupportedVersion )
			throw new NotSupportedException( $"{where}: model version {asset.Version} is not supported (only {SupportedVersion})." );
		if ( asset.HeaderSize < AssetHeaderSize )
			throw new InvalidDataException( $"{where}: header is {asset.HeaderSize} bytes, expected {AssetHeaderSize}." );

		var h = pak.Read( asset.Header, AssetHeaderSize );
		RPak.PagePtr Ptr( int o ) => new( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o + 4 ) ) );
		bool InPak( RPak.PagePtr p ) => p.IsValid && p.Index < pak.PageCount && p.Offset < pak.PageSize( p.Index );

		var hdrPtr = Ptr( 0 );
		if ( !InPak( hdrPtr ) )
			throw new InvalidDataException( $"{where}: studiohdr pointer {hdrPtr} is outside the pak." );
		var studio = pak.Read( hdrPtr, pak.PageSize( hdrPtr.Index ) - hdrPtr.Offset );
		if ( studio.Length < StudioHeaderSize )
			throw new InvalidDataException( $"{where}: studiohdr is cut off by the end of its page ({studio.Length} bytes)." );

		var namePtr = Ptr( 8 );
		var name = InPak( namePtr ) ? pak.ReadString( namePtr ) : null;

		ulong[] Guids( RPak.PagePtr p, int count, string what )
		{
			if ( count == 0 ) return Array.Empty<ulong>();
			if ( count < 0 || count > 4096 || !InPak( p ) || p.Offset + count * 8L > pak.PageSize( p.Index ) )
				throw new InvalidDataException( $"{where}: bad {what} array ({count} at {p})." );
			var b = pak.Read( p, count * 8 );
			var r = new ulong[count];
			for ( var i = 0; i < count; i++ ) r[i] = BinaryPrimitives.ReadUInt64LittleEndian( b.AsSpan( i * 8 ) );
			return r;
		}

		var animRigs = Guids( Ptr( 0x20 ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x28 ) ), "anim rig" );
		var animSeqs = Guids( Ptr( 0x50 ), BinaryPrimitives.ReadUInt16LittleEndian( h.AsSpan( 0x4A ) ), "anim sequence" );

		var p = new StudioParser( studio, where );
		var skinRefs = p.U16( 0x94 );
		var (skins, skinNames) = p.ReadSkins( skinRefs );

		var inPak = Ptr( 0x18 );
		var hasInPak = inPak.Index != 0 || inPak.Offset != 0;
		var geometry = ReadGeometry( p, pak, asset, hasInPak ? inPak : new RPak.PagePtr( -1, -1 ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x2C ) ), where );
		if ( hasInPak && (!InPak( inPak ) || inPak.Offset + (long)geometry.DataSize > pak.PageSize( inPak.Index )) )
			throw new InvalidDataException( $"{where}: in-pak geometry {inPak} + {geometry.DataSize} is outside its page." );

		return new ModelAsset
		{
			Guid = asset.Guid,
			Name = name ?? p.TryString( p.Abs( 0x08 ) ),
			RawStudioHdr = studio,
			Bones = AnimRead.ReadStudioBones( studio, where ),
			BodyParts = p.ReadBodyParts( p.U16( 0x9A ), p.Abs( 0x9C ), skinRefs ),
			MaterialGuids = p.ReadMaterials(),
			Skins = skins,
			SkinNames = skinNames,
			AnimRigGuids = animRigs,
			AnimSequenceGuids = animSeqs,
			LodBoneOrder = p.ReadLodBoneOrder(),
			Geometry = geometry,
		};
	}

	/// <summary>Where the model's geometry is: its groups, and the starpak entry or in-pak copy that holds them.</summary>
	/// <param name="inPak">The in-pak copy, or an invalid pointer when there is none.</param>
	static StreamedGeometry ReadGeometry( StudioParser p, RPak pak, RPak.Asset asset, RPak.PagePtr inPak, int starpakSize, string where )
	{
		var groups = p.ReadGeometryGroups();
		var optional = asset.StarpakOffset == -1 && asset.OptStarpakOffset != -1;
		var offset = optional ? asset.OptStarpakOffset : asset.StarpakOffset;
		var geometry = new StreamedGeometry
		{
			StarpakIndex = offset == -1 ? -1 : StarPak.StarpakIndex( offset ),
			IsOptional = optional,
			StarpakOffset = offset == -1 ? -1 : StarPak.DataOffset( offset ),
			StarpakSize = starpakSize,
			InPakData = inPak,
			Groups = groups,
			LodDistances = p.ReadLodDistances(),
			DataSize = groups.Length == 0 ? 0 : groups.Max( g => g.Offset + g.StoredSize ),
		};
		if ( geometry.StarpakIndex >= (optional ? pak.OptStarPaks : pak.StarPaks).Length )
			throw new InvalidDataException( $"{where}: starpak index {geometry.StarpakIndex} is out of range." );
		if ( geometry.StarpakIndex >= 0 && geometry.DataSize > starpakSize )
			throw new InvalidDataException( $"{where}: geometry groups ({geometry.DataSize} bytes) overrun the starpak entry ({starpakSize} bytes)." );
		return geometry;
	}

	// ------------------------------------------------------------------ geometry reading

	/// <summary>
	/// Reads the stored (possibly compressed) bytes of a geometry group, from the in-pak copy when there is one, else
	/// from the starpak. <paramref name="resolveStarPak"/> maps a starpak path (as in <see cref="RPak.StarPaks"/>) to an
	/// open starpak, or null when missing.
	/// </summary>
	public byte[] ReadGroupStored( RPak pak, int group, Func<string, StarPak> resolveStarPak )
	{
		var g = Geometry.Groups[group];
		if ( Geometry.HasInPakData )
			return pak.Read( Geometry.InPakData with { Offset = Geometry.InPakData.Offset + g.Offset }, g.StoredSize );
		if ( Geometry.StarpakIndex < 0 )
			throw new InvalidDataException( $"{pak.Name}: model {Name} has no geometry data." );
		var path = (Geometry.IsOptional ? pak.OptStarPaks : pak.StarPaks)[Geometry.StarpakIndex];
		var starpak = resolveStarPak( path ) ?? throw new FileNotFoundException( $"starpak {path} is not loaded", path );
		return starpak.ReadRaw( Geometry.StarpakOffset + g.Offset, g.StoredSize );
	}

	/// <summary>Reads and decompresses a geometry group (the input of <c>ModelMesh.DecodeGroup</c>).</summary>
	public byte[] ReadGroup( RPak pak, int group, Func<string, StarPak> resolveStarPak ) =>
		DecompressGroup( ReadGroupStored( pak, group, resolveStarPak ), Geometry.Groups[group] );

	public static byte[] DecompressGroup( byte[] stored, GeometryGroup group )
	{
		if ( group.Compression == 0 )
		{
			if ( stored.Length == group.Size ) return stored;
			var copy = new byte[group.Size];
			Array.Copy( stored, copy, Math.Min( stored.Length, copy.Length ) );
			return copy;
		}
		if ( group.Compression != 3 )
			throw new NotSupportedException( $"geometry compression {group.Compression}" );
		var data = new byte[group.Size];
		OodleDecoder.Decompress( ( position, destination ) => stored.AsSpan( (int)position, destination.Length ).CopyTo( destination ), 0, stored.Length, data );
		return data;
	}

	// ------------------------------------------------------------------ studiohdr helpers

	private sealed class StudioParser
	{
		private readonly byte[] _data;
		private readonly string _where;

		public StudioParser( byte[] data, string where )
		{
			_data = data;
			_where = where;
		}

		public int U16( int o ) => BinaryPrimitives.ReadUInt16LittleEndian( _data.AsSpan( o ) );

		/// <summary>Studiohdr relative offset stored at <paramref name="field"/>.</summary>
		public int Abs( int field ) => DecodeOffset( (ushort)U16( field ) );

		/// <summary>Field relative offset stored at <paramref name="field"/>.</summary>
		public int Rel( int field ) => field + DecodeOffset( (ushort)U16( field ) );

		public int Check( int offset, long length, string what )
		{
			if ( offset < 0 || offset + length > _data.Length )
				throw new InvalidDataException( $"{_where}: {what} at studiohdr +0x{offset:X} ({length} bytes) is outside the data ({_data.Length} bytes)." );
			return offset;
		}

		public string TryString( int offset, int max = 512 )
		{
			if ( offset <= 0 || offset >= _data.Length ) return null;
			var n = Math.Min( max, _data.Length - offset );
			var end = Array.IndexOf( _data, (byte)0, offset, n );
			return Encoding.UTF8.GetString( _data, offset, (end < 0 ? offset + n : end) - offset );
		}

		public string String( int offset, string what ) =>
			TryString( Check( offset, 1, what ) ) ?? throw new InvalidDataException( $"{_where}: no {what} at +0x{offset:X}." );

		public ulong[] ReadMaterials()
		{
			var materials = new ulong[U16( 0x90 )];
			var offset = Check( Abs( 0x92 ), materials.Length * 8, "texture table" );
			for ( var i = 0; i < materials.Length; i++ )
				materials[i] = BinaryPrimitives.ReadUInt64LittleEndian( _data.AsSpan( offset + i * 8 ) );
			return materials;
		}

		/// <summary>Each skin family's material per slot, and the families' names (after the table; the first has none stored).</summary>
		public (int[][] Skins, string[] Names) ReadSkins( int slots )
		{
			var families = U16( 0x96 );
			var offset = Check( Abs( 0x98 ), slots * families * 2, "skin table" );
			var skins = new int[families][];
			for ( var f = 0; f < families; f++ )
				skins[f] = ReadU16s( offset + f * slots * 2, slots );

			var names = new string[families];
			if ( families > 0 ) names[0] = "default";
			var nameTable = offset + slots * families * 2;
			for ( var f = 1; f < families; f++ )
			{
				var o = nameTable + (f - 1) * 2;
				names[f] = o + 2 <= _data.Length ? TryString( Abs( o ) ) : null;
			}
			return (skins, names);
		}

		public int[] ReadLodBoneOrder()
		{
			var count = U16( 0xB2 );
			return ReadU16s( Check( Rel( 0xB0 ), count * 2, "LOD bone list" ), count );
		}

		public GeometryGroup[] ReadGeometryGroups()
		{
			var groups = new GeometryGroup[U16( 0xC6 )];
			var offset = Check( Rel( 0xC4 ), groups.Length * 16, "geometry group table" );
			for ( var i = 0; i < groups.Length; i++ )
			{
				var g = _data.AsSpan( offset + i * 16, 16 );
				var group = groups[i] = new GeometryGroup( BinaryPrimitives.ReadInt32LittleEndian( g ), BinaryPrimitives.ReadInt32LittleEndian( g[4..] ),
					BinaryPrimitives.ReadInt32LittleEndian( g[8..] ), g[12], g[13], g[14], g[15] );
				if ( group.Offset < 0 || group.StoredSize < 0 || group.Size < 0 || (group.Compression != 0 && group.Compression != 3) || group.LodMask == 0 )
					throw new InvalidDataException( $"{_where}: bad geometry group {i}: {group}." );
			}
			return groups;
		}

		public float[] ReadLodDistances()
		{
			var distances = new float[U16( 0xCA )];
			var offset = Check( Rel( 0xC8 ), distances.Length * 4, "LOD distance table" );
			for ( var i = 0; i < distances.Length; i++ )
				distances[i] = BinaryPrimitives.ReadSingleLittleEndian( _data.AsSpan( offset + i * 4 ) );
			return distances;
		}

		int[] ReadU16s( int offset, int count )
		{
			var values = new int[count];
			for ( var i = 0; i < count; i++ )
				values[i] = U16( offset + i * 2 );
			return values;
		}

		public BodyPart[] ReadBodyParts( int count, int offset, int skinRefs )
		{
			Check( offset, count * 0x10, "bodypart table" );
			var parts = new BodyPart[count];
			for ( var i = 0; i < count; i++ )
			{
				var bp = offset + i * 0x10;
				var modelCount = BinaryPrimitives.ReadInt32LittleEndian( _data.AsSpan( bp + 8 ) );
				if ( modelCount < 0 || modelCount > 256 )
					throw new InvalidDataException( $"{_where}: bodypart {i} has {modelCount} models." );
				var modelOffset = Check( bp + DecodeOffset( (ushort)U16( bp + 2 ) ), modelCount * 0xA, "model table" );
				var models = new Model[modelCount];
				for ( var m = 0; m < modelCount; m++ )
				{
					var mo = modelOffset + m * 0xA;
					var meshCount = U16( mo + 2 );
					var mainCount = U16( mo + 4 );
					var variants = U16( mo + 6 );
					if ( mainCount * (1 + variants) != meshCount )
						throw new InvalidDataException( $"{_where}: model has {meshCount} meshes, expected {mainCount} x {1 + variants}." );
					var meshOffset = Check( mo + DecodeOffset( (ushort)U16( mo + 8 ) ), meshCount * 0x14, "mesh table" );
					var all = new Mesh[meshCount];
					for ( var k = 0; k < meshCount; k++ )
					{
						var me = meshOffset + k * 0x14;
						all[k] = new Mesh( U16( me ), U16( me + 2 ) );
						if ( skinRefs > 0 && all[k].MaterialIndex >= skinRefs )
							throw new InvalidDataException( $"{_where}: mesh {all[k].MeshId} uses material {all[k].MaterialIndex} of {skinRefs}." );
					}
					// The variants after them have no geometry of their own.
					models[m] = new Model( TryString( mo + DecodeOffset( (ushort)U16( mo ) ) ) ?? "", all.AsSpan( 0, mainCount ).ToArray() );
				}
				parts[i] = new BodyPart( String( bp + DecodeOffset( (ushort)U16( bp ) ), "bodypart name" ),
					BinaryPrimitives.ReadInt32LittleEndian( _data.AsSpan( bp + 4 ) ), models );
			}
			return parts;
		}
	}
}
