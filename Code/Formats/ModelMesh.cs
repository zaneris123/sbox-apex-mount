using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// Geometry (vertex group / "VG") decoding for Apex Legends <c>mdl_</c> v21 assets (RMDL "v16+" layout, no <c>0tVG</c>
/// magic).
/// <para><b>Where the geometry is</b> (parsed by <see cref="ModelAsset"/>, see <see cref="ModelAsset.StreamedGeometry"/>):
/// the asset's main starpak entry holds one or more independently compressed LOD <i>groups</i> back to back; the
/// group table (offset, stored size, size, compression 0 = stored / 3 = Oodle Kraken, first LOD, LOD count, LOD mask)
/// and the LOD distances come from the studiohdr (+0xC4 / +0xC8, offsets encoded as in
/// <see cref="ModelAsset.DecodeOffset"/>). <see cref="ModelAsset.ReadGroup"/> returns a group's decompressed bytes and
/// <see cref="DecodeGroup"/> decodes them.</para>
/// <para><b>Group data</b> (decompressed). Offsets are relative to the field they are stored in.</para>
/// <list type="table">
/// <item><term>+0x00</term><description>u8 first LOD, u8 LOD count, u8 group index, u8 LOD bit mask.</description></item>
/// <item><term>+0x04</term><description>u32 offset of the LOD table (relative to +0x04).</description></item>
/// <item><term>LOD entry (8 bytes)</term><description>u16 mesh count, u8 LOD index, u8 unknown (0 for LOD 0, else 1),
/// u32 offset of the mesh table (relative to the field at +4).</description></item>
/// <item><term>mesh (0x30 bytes)</term><description>+0x00 u64 vertex flags; +0x08 u32 vertex count; +0x0C u16 vertex
/// stride; +0x0E u16 unknown; +0x10 u32 index offset (rel); +0x14 u32 index count in the low 28 bits (top nibble is 1
/// in every file seen); +0x18 u32 vertex offset (rel); +0x1C u32 vertex buffer size; +0x20 u32 extra weight table
/// offset (rel); +0x24 u32 extra weight table size; +0x28 u32 offset (rel) and +0x2C u32 size of an unknown block
/// (always empty so far).</description></item>
/// </list>
/// <para><b>Vertex layout</b>, in order, each element present when its flag is set:</para>
/// <list type="table">
/// <item><term>0x1</term><description>position, float3 (12 bytes)</description></item>
/// <item><term>0x2</term><description>position, packed u64: x = bits 0-20, y = bits 21-41, z = bits 42-63; x,y = v/1024 - 1024, z = v/1024 - 2048</description></item>
/// <item><term>0x4000</term><description>packed weights, u16 weight0 (/32767) + u16 extra weight table index (4 bytes)</description></item>
/// <item><term>0x1000</term><description>bone indices, u32: bits 0-7 bone0, bits 8-9 unknown, bits 10-19 bone1, bits 20-23 unknown, bits 24-31 bone count - 1 (4 bytes)</description></item>
/// <item><term>0x200</term><description>packed normal + tangent (4 bytes), see <see cref="UnpackNormal"/></description></item>
/// <item><term>0x10</term><description>color, RGBA8 (4 bytes)</description></item>
/// <item><term>bits 24 + 4n</term><description>texcoord slot n format: 0 = absent, 2 = float2 (8 bytes), 1 = half2
/// (4 bytes, assumed, never seen). Slot 0 is UV0; the second UV is in slot 2 (bit 33) on most models and slot 3
/// (bit 37) on some map models; it is exposed as <see cref="Uv1"/>.</description></item>
/// <item><term>0x40, 0x800</term><description>no data (always set alongside 0x200)</description></item>
/// </list>
/// <para><b>Weights</b> (n = bone count from the index field). Every bone number below (bone0, bone1 and the extra
/// table's) is a bone-state index into <see cref="ModelAsset.LodBoneOrder"/>, not a skeleton bone index. n = 1: bone0 (bits 0-7), weight 1. n = 2: bone0 gets
/// weight0, bone1 (bits 10-19) gets 1 - weight0. n &gt; 2 with an extra weight table: bone0 gets weight0, n - 2 table
/// entries from the vertex's cursor (the second u16; u16 weight /32767, u16 bone) add bones, and bone1 gets what is
/// left; the cursor advances by n - 2 per such vertex, so each entry is used exactly once. n = 3 without a table:
/// the classic layout, bones in bytes 0, 1, 2 with weights weight0, second u16 /32767, and the rest. Output keeps
/// the 4 largest, renormalized.</para>
/// <para><b>Winding:</b> triangles are clockwise when seen from the front (the stored normals point away from the
/// counter-clockwise face normal), as in Source / D3D.</para>
/// <para>LOD mesh <c>i</c> is the studiohdr mesh with <see cref="ModelAsset.Mesh.MeshId"/> <c>i</c>;
/// <see cref="ReadGroup"/> fills <see cref="MaterialIndex"/> from it.</para>
/// </summary>
public sealed class ModelMesh
{
	public const ulong FlagPositionFloat = 0x1;
	public const ulong FlagPositionPacked = 0x2;
	public const ulong FlagColor = 0x10;
	public const ulong FlagNormalPacked = 0x200;
	public const ulong FlagBoneIndices = 0x1000;
	public const ulong FlagWeightsPacked = 0x4000;

	/// <summary>Index of this mesh in its LOD (maps to the studiohdr mesh with the same index).</summary>
	public int MeshIndex { get; init; }
	public ulong VertexFlags { get; init; }
	public int VertexCount { get; init; }
	public int Stride { get; init; }
	/// <summary>Unknown u16 at mesh +0x0E (kept for merging with the studiohdr side).</summary>
	public int Unknown0E { get; init; }

	/// <summary>xyz per vertex.</summary>
	public float[] Positions { get; init; }
	/// <summary>xyz per vertex (unit length), or null.</summary>
	public float[] Normals { get; init; }
	/// <summary>xyzw per vertex (w = bitangent sign), or null.</summary>
	public float[] Tangents { get; init; }
	/// <summary>RGBA8 per vertex, or null.</summary>
	public byte[] Colors { get; init; }
	public float[] Uv0 { get; init; }
	public float[] Uv1 { get; init; }
	/// <summary>
	/// 4 per vertex, or null when the mesh is not skinned. These are bone-<i>state</i> indices: they index the studiohdr
	/// bone-state list (<see cref="ModelAsset.LodBoneOrder"/>, +0xB0), which maps them to skeleton bones.
	/// </summary>
	public ushort[] BoneIndices { get; init; }
	/// <summary>4 per vertex summing to 1, or null when the mesh is not skinned.</summary>
	public float[] BoneWeights { get; init; }
	/// <summary>Triangle list.</summary>
	public uint[] Indices { get; init; }
	/// <summary>Material index if known (set by the caller from the studiohdr), else -1.</summary>
	public int MaterialIndex { get; set; } = -1;

	public override string ToString() => $"mesh {MeshIndex}: flags {VertexFlags:X} {VertexCount} verts, {Indices.Length / 3} tris";

	// ------------------------------------------------------------------ reading (studiohdr side lives in ModelAsset)

	/// <summary>Reads and decodes geometry group <paramref name="group"/> of a model (group 0 holds LOD 0).</summary>
	public static Lod[] ReadGroup( RPak pak, ModelAsset model, int group, Func<string, StarPak> resolveStarPak )
	{
		var lods = DecodeGroup( model.ReadGroup( pak, group, resolveStarPak ) );
		var meshes = new List<ModelAsset.Mesh>( model.AllMeshes );
		foreach ( var lod in lods )
			foreach ( var m in lod.Meshes )
				if ( m.MeshIndex < meshes.Count )
					m.MaterialIndex = meshes[m.MeshIndex].MaterialIndex;
		return lods;
	}

	/// <summary>
	/// The meshes of one LOD (default LOD 0). <see cref="MaterialIndex"/> is set from the studiohdr mesh with the same
	/// mesh id (a skin ref index; use <see cref="ModelAsset.GetMaterialGuid"/> for the material).
	/// </summary>
	public static ModelMesh[] ReadLod( RPak pak, ModelAsset model, Func<string, StarPak> resolveStarPak, int lod = 0 )
	{
		var group = model.Geometry.GroupForLod( lod );
		if ( group < 0 )
			throw new InvalidDataException( $"{model.Name}: no geometry group holds LOD {lod}." );
		foreach ( var l in ReadGroup( pak, model, group, resolveStarPak ) )
			if ( l.LodIndex == lod )
				return l.Meshes;
		throw new InvalidDataException( $"{model.Name}: group {group} does not contain LOD {lod}." );
	}

	/// <summary>Convenience: parses the asset with <see cref="ModelAsset.Read"/> and returns LOD 0.</summary>
	public static ModelMesh[] ReadLod0( RPak pak, RPak.Asset asset, Func<string, StarPak> resolveStarPak ) =>
		ReadLod( pak, ModelAsset.Read( pak, asset ), resolveStarPak, 0 );

	// ------------------------------------------------------------------ group data

	public sealed record Lod( int LodIndex, ModelMesh[] Meshes );

	/// <summary>Decodes every LOD in a decompressed group.</summary>
	public static Lod[] DecodeGroup( byte[] data )
	{
		var d = data.AsSpan();
		var lodCount = d[1];
		var lodTable = 4 + BinaryPrimitives.ReadInt32LittleEndian( d[4..] );
		var lods = new Lod[lodCount];
		for ( var l = 0; l < lodCount; l++ )
		{
			var e = lodTable + l * 8;
			var meshCount = BinaryPrimitives.ReadUInt16LittleEndian( d[e..] );
			var meshTable = e + 4 + BinaryPrimitives.ReadInt32LittleEndian( d[(e + 4)..] );
			var meshes = new ModelMesh[meshCount];
			for ( var m = 0; m < meshCount; m++ )
				meshes[m] = DecodeMesh( data, meshTable + m * 0x30, m );
			lods[l] = new Lod( d[e + 2], meshes );
		}
		return lods;
	}

	/// <summary>Texcoord slots: a 4 bit format per slot starting at flag bit 24 (0 = absent).</summary>
	public const int TexcoordSlots = 10;
	public static int TexcoordFormat( ulong flags, int slot ) => (int)((flags >> (24 + 4 * slot)) & 0xF);

	public static int UvSize( int format ) => format switch { 0 => 0, 1 => 4, 2 => 8, _ => throw new NotSupportedException( $"UV format {format}" ) };

	/// <summary>Vertex stride implied by a set of flags.</summary>
	public static int StrideFor( ulong flags )
	{
		var size = 0;
		if ( (flags & FlagPositionFloat) != 0 ) size += 12;
		if ( (flags & FlagPositionPacked) != 0 ) size += 8;
		if ( (flags & FlagWeightsPacked) != 0 ) size += 4;
		if ( (flags & FlagBoneIndices) != 0 ) size += 4;
		if ( (flags & FlagNormalPacked) != 0 ) size += 4;
		if ( (flags & FlagColor) != 0 ) size += 4;
		for ( var slot = 0; slot < TexcoordSlots; slot++ )
			size += UvSize( TexcoordFormat( flags, slot ) );
		return size;
	}

	private static ModelMesh DecodeMesh( byte[] data, int m, int meshIndex )
	{
		var d = data.AsSpan();
		var flags = BinaryPrimitives.ReadUInt64LittleEndian( d[m..] );
		var vertexCount = BinaryPrimitives.ReadInt32LittleEndian( d[(m + 8)..] );
		int stride = BinaryPrimitives.ReadUInt16LittleEndian( d[(m + 0xC)..] );
		int unknown = BinaryPrimitives.ReadUInt16LittleEndian( d[(m + 0xE)..] );
		var indexOffset = m + 0x10 + BinaryPrimitives.ReadInt32LittleEndian( d[(m + 0x10)..] );
		var indexCount = (int)(BinaryPrimitives.ReadUInt32LittleEndian( d[(m + 0x14)..] ) & 0x0FFFFFFF);
		var vertexOffset = m + 0x18 + BinaryPrimitives.ReadInt32LittleEndian( d[(m + 0x18)..] );
		var extraOffset = m + 0x20 + BinaryPrimitives.ReadInt32LittleEndian( d[(m + 0x20)..] );
		var extraSize = BinaryPrimitives.ReadInt32LittleEndian( d[(m + 0x24)..] );

		if ( StrideFor( flags ) != stride )
			throw new InvalidDataException( $"vertex flags {flags:X} imply stride {StrideFor( flags )}, mesh says {stride}" );
		if ( vertexOffset + (long)vertexCount * stride > data.Length || indexOffset + (long)indexCount * 2 > data.Length )
			throw new InvalidDataException( "mesh buffers run past the group data" );

		var indices = new uint[indexCount];
		for ( var i = 0; i < indexCount; i++ )
			indices[i] = BinaryPrimitives.ReadUInt16LittleEndian( d[(indexOffset + i * 2)..] );

		// UV0 is texcoord slot 0; UV1 is the next slot present (slot 2 in practice, slot 3 on some map models).
		var uv0Format = TexcoordFormat( flags, 0 );
		var uv1Slot = -1;
		for ( var slot = 1; slot < TexcoordSlots && uv1Slot < 0; slot++ )
			if ( TexcoordFormat( flags, slot ) != 0 ) uv1Slot = slot;
		var uv1Format = uv1Slot < 0 ? 0 : TexcoordFormat( flags, uv1Slot );
		var positions = new float[vertexCount * 3];
		var normals = (flags & FlagNormalPacked) != 0 ? new float[vertexCount * 3] : null;
		var tangents = normals != null ? new float[vertexCount * 4] : null;
		var colors = (flags & FlagColor) != 0 ? new byte[vertexCount * 4] : null;
		var uv0 = uv0Format != 0 ? new float[vertexCount * 2] : null;
		var uv1 = uv1Format != 0 ? new float[vertexCount * 2] : null;
		var skinned = (flags & (FlagBoneIndices | FlagWeightsPacked)) != 0;
		var bones = skinned ? new ushort[vertexCount * 4] : null;
		var weights = skinned ? new float[vertexCount * 4] : null;
		var extra = extraSize > 0 ? d.Slice( extraOffset, extraSize ) : default;

		Span<float> n = stackalloc float[3];
		Span<float> t = stackalloc float[4];
		Span<float> w = stackalloc float[8];
		Span<int> b = stackalloc int[8];
		for ( var v = 0; v < vertexCount; v++ )
		{
			var p = vertexOffset + v * stride;
			if ( (flags & FlagPositionFloat) != 0 )
			{
				positions[v * 3] = BinaryPrimitives.ReadSingleLittleEndian( d[p..] );
				positions[v * 3 + 1] = BinaryPrimitives.ReadSingleLittleEndian( d[(p + 4)..] );
				positions[v * 3 + 2] = BinaryPrimitives.ReadSingleLittleEndian( d[(p + 8)..] );
				p += 12;
			}
			if ( (flags & FlagPositionPacked) != 0 )
			{
				var u = BinaryPrimitives.ReadUInt64LittleEndian( d[p..] );
				positions[v * 3] = (u & 0x1FFFFF) * (1f / 1024) - 1024f;
				positions[v * 3 + 1] = ((u >> 21) & 0x1FFFFF) * (1f / 1024) - 1024f;
				positions[v * 3 + 2] = (u >> 42) * (1f / 1024) - 2048f;
				p += 8;
			}
			int weight0 = 0x7FFF, extraIndex = 0;
			if ( (flags & FlagWeightsPacked) != 0 )
			{
				weight0 = BinaryPrimitives.ReadUInt16LittleEndian( d[p..] );
				extraIndex = BinaryPrimitives.ReadUInt16LittleEndian( d[(p + 2)..] );
				p += 4;
			}
			if ( (flags & FlagBoneIndices) != 0 )
			{
				var packed = BinaryPrimitives.ReadUInt32LittleEndian( d[p..] );
				int bone0 = (int)(packed & 0xFF), bone1 = (int)((packed >> 10) & 0x3FF), count = (int)(packed >> 24) + 1;
				p += 4;
				var k = 0;
				if ( count == 1 || (flags & FlagWeightsPacked) == 0 )
				{
					b[k] = bone0; w[k++] = 1;
				}
				else if ( count >= 3 && extra.Length == 0 )
				{
					// No extra weight table: classic 3 bone layout, bones in bytes 0-2, weights weight0, weight1, rest.
					var w0 = weight0 / 32767f;
					var w1 = extraIndex / 32767f;
					b[k] = (int)(packed & 0xFF); w[k++] = w0;
					b[k] = (int)((packed >> 8) & 0xFF); w[k++] = w1;
					b[k] = (int)((packed >> 16) & 0xFF); w[k++] = Math.Max( 0, 1 - w0 - w1 );
				}
				else
				{
					// bone0 gets weight0, entries count-2 of the extra table (from the vertex's cursor) add more bones, and
					// bone1 gets whatever weight is left.
					var w0 = weight0 / 32767f;
					var rest = 1 - w0;
					b[k] = bone0; w[k++] = w0;
					for ( var j = 0; j < count - 2 && k < 7; j++ )
					{
						var e = (extraIndex + j) * 4;
						if ( e + 4 > extra.Length ) break;
						w[k] = BinaryPrimitives.ReadUInt16LittleEndian( extra[e..] ) / 32767f;
						rest -= w[k];
						b[k++] = BinaryPrimitives.ReadUInt16LittleEndian( extra[(e + 2)..] );
					}
					b[k] = bone1; w[k++] = Math.Max( 0, rest );
				}
				StoreWeights( b[..k], w[..k], bones.AsSpan( v * 4, 4 ), weights.AsSpan( v * 4, 4 ) );
			}
			else if ( skinned )
			{
				weights[v * 4] = 1;
			}
			if ( normals != null )
			{
				UnpackNormal( BinaryPrimitives.ReadUInt32LittleEndian( d[p..] ), n, t );
				n.CopyTo( normals.AsSpan( v * 3, 3 ) );
				t.CopyTo( tangents.AsSpan( v * 4, 4 ) );
				p += 4;
			}
			if ( colors != null )
			{
				d.Slice( p, 4 ).CopyTo( colors.AsSpan( v * 4, 4 ) );
				p += 4;
			}
			if ( uv0 != null ) p += ReadUv( d[p..], uv0Format, uv0.AsSpan( v * 2, 2 ) );
			if ( uv1 != null ) p += ReadUv( d[p..], uv1Format, uv1.AsSpan( v * 2, 2 ) );
			// Further texcoord slots, if any, are skipped (never seen).
		}

		return new ModelMesh
		{
			MeshIndex = meshIndex, VertexFlags = flags, VertexCount = vertexCount, Stride = stride, Unknown0E = unknown,
			Positions = positions, Normals = normals, Tangents = tangents, Colors = colors, Uv0 = uv0, Uv1 = uv1,
			BoneIndices = bones, BoneWeights = weights, Indices = indices,
		};
	}

	private static int ReadUv( ReadOnlySpan<byte> s, int format, Span<float> uv )
	{
		if ( format == 2 )
		{
			uv[0] = BinaryPrimitives.ReadSingleLittleEndian( s );
			uv[1] = BinaryPrimitives.ReadSingleLittleEndian( s[4..] );
			return 8;
		}
		uv[0] = (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( s ) );
		uv[1] = (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( s[2..] ) );
		return 4;
	}

	/// <summary>Keeps the 4 largest weights and normalizes them to sum to 1.</summary>
	private static void StoreWeights( Span<int> b, Span<float> w, Span<ushort> outBones, Span<float> outWeights )
	{
		// Sort by weight, descending (tiny insertion sort).
		for ( var i = 1; i < w.Length; i++ )
			for ( var j = i; j > 0 && w[j] > w[j - 1]; j-- )
			{
				(w[j], w[j - 1]) = (w[j - 1], w[j]);
				(b[j], b[j - 1]) = (b[j - 1], b[j]);
			}
		var n = Math.Min( 4, w.Length );
		float sum = 0;
		for ( var i = 0; i < n; i++ ) sum += Math.Max( 0, w[i] );
		for ( var i = 0; i < n; i++ )
		{
			outBones[i] = (ushort)b[i];
			outWeights[i] = sum > 0 ? Math.Max( 0, w[i] ) / sum : (i == 0 ? 1 : 0);
		}
	}

	/// <summary>
	/// Unpacks the 32-bit normal/tangent. Bits 0-9: tangent angle around the normal (0..1023 → 0..2π); bits 10-18 and
	/// 19-27: the two minor normal components (+256 biased, against ±255 for the major one); bit 28: sign of the major
	/// component; bits 29-30: index of the major component (the minor ones follow it cyclically); bit 31: bitangent sign.
	/// </summary>
	public static void UnpackNormal( uint packed, Span<float> normal, Span<float> tangent )
	{
		var major = (int)((packed >> 29) & 3);
		var i2 = (major + 1) % 3;
		var i3 = (major + 2) % 3;
		normal[major] = ((packed >> 28) & 1) != 0 ? -255f : 255f;
		normal[i2] = ((packed >> 19) & 0x1FF) - 256f;
		normal[i3] = ((packed >> 10) & 0x1FF) - 256f;
		var len = (float)Math.Sqrt( normal[0] * normal[0] + normal[1] * normal[1] + normal[2] * normal[2] );
		normal[0] /= len; normal[1] /= len; normal[2] /= len;

		// Tangent: rotate a reference vector perpendicular to the normal by the stored angle.
		TangentBasis( normal, out var ax, out var ay, out var az, out var bx, out var by, out var bz );
		var angle = (packed & 0x3FF) * (2 * (float)Math.PI / 1023f);
		var c = (float)Math.Cos( angle );
		var s = (float)Math.Sin( angle );
		tangent[0] = ax * c + bx * s;
		tangent[1] = ay * c + by * s;
		tangent[2] = az * c + bz * s;
		tangent[3] = (packed >> 31) != 0 ? -1 : 1;
	}

	/// <summary>
	/// The reference basis (a, b) the tangent angle is measured in: Frisvad's orthonormal basis without the n.z &lt; 0
	/// branch, i.e. k = 1 / (1 + n.z), a = (1 - nx²k, -nx·ny·k, -nx), b = (-nx·ny·k, 1 - ny²k, -ny). Verified against
	/// UV-derived tangents in every normal octant (the branched variant is wrong for n.z &lt; 0). At n.z = -1 the limit
	/// a = (1, 0, 0), b = (0, -1, 0) is used.
	/// </summary>
	public static void TangentBasis( ReadOnlySpan<float> n, out float ax, out float ay, out float az, out float bx, out float by, out float bz )
	{
		var d = 1f + n[2];
		if ( d < 1e-6f )
		{
			ax = 1; ay = 0; az = 0;
			bx = 0; by = -1; bz = 0;
			return;
		}
		var k = 1f / d;
		var xy = -n[0] * n[1] * k;
		ax = 1 - n[0] * n[0] * k; ay = xy; az = -n[0];
		bx = xy; by = 1 - n[1] * n[1] * k; bz = -n[1];
	}
}
