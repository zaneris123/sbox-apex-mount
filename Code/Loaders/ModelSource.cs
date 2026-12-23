using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of an "mdl_" (v21) asset, read by Code\Formats\ModelAsset.cs and ModelMesh.cs.

/// <summary>An "mdl_" asset's skeleton, render geometry and material references, as the model loader needs them.</summary>
public interface IModelSource
{
	/// <summary>The asset's name as stored in the pak, e.g. "mdl/props/charm/foo.rmdl". Null when unknown.</summary>
	string Name { get; }

	/// <summary>The skeleton in file order. A parent always has a smaller index than its children (or -1).</summary>
	IReadOnlyList<ModelBone> Bones { get; }

	/// <summary>Body part names, indexed by <see cref="ModelMeshData.BodyPart"/>. May be empty for a single body part.</summary>
	IReadOnlyList<string> BodyParts { get; }

	/// <summary>Every render mesh of every body part, model (body group choice) and LOD, flattened.</summary>
	IReadOnlyList<ModelMeshData> Meshes { get; }

	/// <summary>The model's material slots: "matl" asset GUIDs, indexed by <see cref="ModelMeshData.MaterialIndex"/>. 0 = none.</summary>
	IReadOnlyList<ulong> MaterialGuids { get; }

	/// <summary>
	/// The distance each LOD (index) switches in at, LOD 0 first. Null or empty: only LOD 0 meshes are built.
	/// </summary>
	IReadOnlyList<float> LodSwitchPoints { get; }

	/// <summary>The model's view (render) bounds in model space, or null to compute them from the vertices.</summary>
	BBox? Bounds { get; }

	/// <summary>Decoded animations to add to the model (parent-local transforms per bone, in <see cref="Bones"/> order). May be null.</summary>
	IReadOnlyList<ModelAnimationData> Animations { get; }

	/// <summary>
	/// The model's skin families (studiohdr skin table), family 0 (the default) first. Null or fewer than two: the model has
	/// no alternative skins and <see cref="ModelMeshData.MaterialIndex"/> is used as is.
	/// </summary>
	IReadOnlyList<ModelSkin> Skins { get; }

	/// <summary>The shape players collide with, or null when they pass through the model.</summary>
	ModelCollision Collision { get; }

	/// <summary>The model's hitbox sets, the default one first. Null or empty when it has none.</summary>
	IReadOnlyList<ModelHitboxSet> HitboxSets { get; }
}

/// <summary>
/// One skin family. <see cref="Materials"/>[slot] is the index into <see cref="IModelSource.MaterialGuids"/> of the material
/// the slot (a <see cref="ModelMeshData.MaterialIndex"/>) uses in this skin, or -1 when it's an unlit effect, which isn't drawn.
/// </summary>
public sealed record ModelSkin( string Name, int[] Materials );

/// <summary>
/// One bone of an RMDL skeleton. <see cref="Position"/> and <see cref="Rotation"/> are relative to the parent (the
/// mstudiobone_t pos and quat, used as is: x, y, z, w). <see cref="PoseToBone"/> is the inverse bind matrix (3x4, row major:
/// M11 M12 M13 M14 / M21 ... as in Source's matrix3x4_t) when the format has it; the loader doesn't need it.
/// </summary>
public sealed record ModelBone( string Name, int Parent, Vector3 Position, Rotation Rotation, float[] PoseToBone = null );

/// <summary>
/// One render mesh, in model space (bind pose). Arrays are per vertex and of equal length except where noted.
/// <para>
/// <see cref="BoneIndices"/> and <see cref="BoneWeights"/> hold 4 entries per vertex (unused entries weight 0). Both may be
/// null for a rigid mesh, which is then bound to bone 0. <see cref="Tangents"/> w is the bitangent sign (+1 / -1), and may
/// be null (tangents are then derived from the UVs). <see cref="Uv1"/> may be null. <see cref="Indices"/> is a triangle
/// list in Source's winding (the loader reverses it, as the Source and Titanfall 2 loaders do). <see cref="Colors"/> is
/// RGBA8 per vertex, or null; its alpha blends a "_bm" material's second layer in.
/// </para>
/// </summary>
public sealed record ModelMeshData(
	int BodyPart, int Model, int Lod, int MaterialIndex,
	Vector3[] Positions, Vector3[] Normals, Vector4[] Tangents, Vector2[] Uv0, Vector2[] Uv1,
	byte[] BoneIndices, float[] BoneWeights, int[] Indices, byte[] Colors = null );

internal static class ModelSource
{
	/// <summary>Build every LOD of the model (default). False: LOD 0 only, as before (for load-time comparisons).</summary>
	internal static bool AllLods = true;

	/// <summary>Expose skin families as material groups (default). False: skin family 0 only, as before.</summary>
	internal static bool SkinGroups = true;

	/// <summary>
	/// Reads a model asset and its geometry. <paramref name="mount"/> resolves the starpaks the vertex data streams from.
	/// </summary>
	public static IModelSource Open( GameMount mount, RPak pak, RPak.Asset asset )
	{
		if ( !ModelAsset.CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: mdl_ v{asset.Version} is not supported." );

		var m = ModelAsset.Read( pak, asset );
		// s&box's vertices name their bones in a byte.
		if ( m.Bones.Length > 256 )
			Log.Warning( $"{m.Name}: {m.Bones.Length} bones; vertices on those past the first 256 will move with the wrong bone." );
		// Every LOD. Each geometry group is compressed on its own, so the groups are read and decoded in parallel.
		var lods = ReadLods( pak, m, mount.GetStarPak );

		var bones = m.Bones.Select( b => new ModelBone( b.Name, b.Parent,
			new Vector3( b.Position.x, b.Position.y, b.Position.z ),
			new Rotation( b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W ), b.PoseToBone ) ).ToArray();

		// Material slots: entry i is slot i's material in skin family 0. Other families' materials follow, once each.
		var slotCount = m.Skins.Length > 0 ? m.Skins[0].Length : m.MaterialGuids.Length;
		var materials = Enumerable.Range( 0, slotCount )
			.Select( i => m.GetMaterialGuid( new ModelAsset.Mesh( i, 0, 0, default ), 0 ) ).ToList();
		var skins = ReadSkins( mount, m, slotCount, materials );
		// A slot no skin draws: an unlit effect (light shaft, glow, hologram) in every skin. Its meshes are left out.
		bool Hidden( int slot ) => (uint)slot < (uint)slotCount && (skins is null
			? mount.IsEffectMaterial( materials[slot] )
			: skins.All( s => s.Materials[slot] < 0 ));

		var meshes = new List<ModelMeshData>();
		for ( var lod = 0; lod < lods.Length; lod++ )
		{
			var geometry = lods[lod];
			if ( geometry is null ) continue;
			for ( var b = 0; b < m.BodyParts.Length; b++ )
			{
				var models = m.BodyParts[b].Models;
				for ( var mi = 0; mi < models.Length; mi++ )
				{
					foreach ( var mesh in models[mi].Meshes )
					{
						if ( (uint)mesh.MeshId >= (uint)geometry.Length ) continue;
						var g = geometry[mesh.MeshId];
						if ( g.VertexCount == 0 || g.Indices is null || g.Indices.Length < 3 ) continue;
						if ( Hidden( mesh.MaterialIndex ) ) continue;
						meshes.Add( new ModelMeshData( b, mi, lod, mesh.MaterialIndex,
							Vec3( g.Positions ), Vec3( g.Normals ), Vec4( g.Tangents ), Vec2( g.Uv0 ), Vec2( g.Uv1 ),
							RemapBones( g.BoneIndices, m.LodBoneOrder ), g.BoneWeights,
							g.Indices.Select( x => (int)x ).ToArray(), g.Colors ) );
					}
				}
			}
		}

		// The model's own LOD switch points (studiohdr +0xC8), one per LOD, as the Source mount passes a VTX's.
		var switches = m.Geometry.LodCount > 1 && lods.Length > 1 ? m.Geometry.LodDistances.Take( lods.Length ).ToArray() : null;

		IReadOnlyList<ModelAnimationData> animations;
		using ( LoadStats.Measure( "model animations" ) ) animations = ModelAnimations.Read( mount, pak, m );

		return new Adapter( m.Name, bones, m.BodyParts.Select( p => p.Name ).ToArray(), meshes, materials, switches, null, animations, skins, ReadCollision( m ), ReadHitboxes( m ) );
	}

	/// <summary>The model's collision; without it when it can't be read, as the model is still worth having.</summary>
	static ModelCollision ReadCollision( ModelAsset m )
	{
		try
		{
			return ModelCollision.Read( m );
		}
		catch ( InvalidDataException e )
		{
			Log.Warning( $"{m.Name}: no collision: {e.Message}" );
			return null;
		}
	}

	/// <summary>The model's hitbox sets; without them when they can't be read, as for the collision.</summary>
	static ModelHitboxSet[] ReadHitboxes( ModelAsset m )
	{
		try
		{
			return ModelHitboxSet.Read( m );
		}
		catch ( InvalidDataException e )
		{
			Log.Warning( $"{m.Name}: no hitboxes: {e.Message}" );
			return null;
		}
	}

	/// <summary>
	/// The meshes of every LOD, indexed by LOD (an entry is null when no group holds that LOD). LOD 0's group alone is read
	/// on the calling thread; with more groups, they are read (starpak or in-pak copy), decompressed and decoded in parallel.
	/// </summary>
	static ModelMesh[][] ReadLods( RPak pak, ModelAsset m, Func<string, StarPak> getStarPak )
	{
		if ( !AllLods )
			return [ModelMesh.ReadLod( pak, m, getStarPak, 0 )];
		var groups = m.Geometry.Groups;
		var lodCount = Math.Max( 1, m.Geometry.LodCount );
		var decoded = new ModelMesh.Lod[groups.Length][];
		if ( groups.Length == 1 )
			decoded[0] = ModelMesh.ReadGroup( pak, m, 0, getStarPak );
		else if ( groups.Length > 1 )
		{
			Exception error = null;
			Sandbox.Utility.Parallel.For( 0, groups.Length, g =>
			{
				try { decoded[g] = ModelMesh.ReadGroup( pak, m, g, getStarPak ); }
				catch ( Exception e ) { lock ( decoded ) error ??= e; }
			} );
			if ( error is not null )
				throw error is InvalidDataException or NotSupportedException or IOException ? error
					: new InvalidDataException( $"{m.Name}: geometry could not be decoded ({error.Message}).", error );
		}

		var lods = new ModelMesh[lodCount][];
		foreach ( var group in decoded )
			foreach ( var lod in group ?? [] )
				if ( lod.LodIndex < lods.Length )
					lods[lod.LodIndex] ??= lod.Meshes;
		if ( lods[0] is null )
			throw new InvalidDataException( $"{m.Name}: no geometry group holds LOD 0." );
		// LODs past a missing one aren't used: s&box LODs are consecutive.
		var count = 1;
		while ( count < lods.Length && lods[count] is not null ) count++;
		return lods.Take( count ).ToArray();
	}

	/// <summary>
	/// The skin families when there are two or more, else null. Materials used only by other families are appended to
	/// <paramref name="materials"/>. Family names are the model's (family 0 is "default"); a missing name is "skinN" and a
	/// repeated one gets a suffix, so every family is its own material group.
	/// </summary>
	static ModelSkin[] ReadSkins( GameMount mount, ModelAsset m, int slotCount, List<ulong> materials )
	{
		if ( m.Skins.Length < 2 || !SkinGroups )
			return null;
		var indexOf = new Dictionary<ulong, int>();
		for ( var i = 0; i < materials.Count; i++ )
			indexOf.TryAdd( materials[i], i );
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var skins = new ModelSkin[m.Skins.Length];
		for ( var f = 0; f < skins.Length; f++ )
		{
			var slots = new int[slotCount];
			for ( var slot = 0; slot < slotCount; slot++ )
			{
				var guid = f == 0 ? materials[slot] : m.GetMaterialGuid( new ModelAsset.Mesh( slot, 0, 0, default ), f );
				if ( mount.IsEffectMaterial( guid ) )
				{
					slots[slot] = -1;
					continue;
				}
				if ( f == 0 )
				{
					slots[slot] = slot;
					continue;
				}
				if ( !indexOf.TryGetValue( guid, out var index ) )
				{
					index = materials.Count;
					materials.Add( guid );
					indexOf.Add( guid, index );
				}
				slots[slot] = index;
			}
			var baseName = f < m.SkinNames.Length && !string.IsNullOrWhiteSpace( m.SkinNames[f] ) ? m.SkinNames[f].Trim() : $"skin{f}";
			var name = baseName;
			for ( var suffix = 2; !used.Add( name ); suffix++ )
				name = $"{baseName}_{suffix}";
			skins[f] = new ModelSkin( name, slots );
		}
		return skins;
	}

	/// <summary>
	/// RMDL vertex bone indices (bone 0 / 1 and the extra-weight entries) index the studiohdr bone-state list (+0xB0,
	/// <see cref="ModelAsset.LodBoneOrder"/>; the same list for every LOD), not the skeleton. This maps them to bones.
	/// </summary>
	static byte[] RemapBones( ushort[] indices, int[] boneStates )
	{
		if ( indices is null ) return null;
		var result = new byte[indices.Length];
		for ( var i = 0; i < result.Length; i++ )
		{
			int state = indices[i];
			var bone = boneStates is { Length: > 0 } && state < boneStates.Length ? boneStates[state] : state;
			result[i] = (byte)Math.Min( bone, 255 );
		}
		return result;
	}

	internal static Vector3[] Vec3( float[] f )
	{
		if ( f is null ) return null;
		var r = new Vector3[f.Length / 3];
		for ( var i = 0; i < r.Length; i++ ) r[i] = new Vector3( f[i * 3], f[i * 3 + 1], f[i * 3 + 2] );
		return r;
	}

	static Vector4[] Vec4( float[] f )
	{
		if ( f is null ) return null;
		var r = new Vector4[f.Length / 4];
		for ( var i = 0; i < r.Length; i++ ) r[i] = new Vector4( f[i * 4], f[i * 4 + 1], f[i * 4 + 2], f[i * 4 + 3] );
		return r;
	}

	static Vector2[] Vec2( float[] f )
	{
		if ( f is null ) return null;
		var r = new Vector2[f.Length / 2];
		for ( var i = 0; i < r.Length; i++ ) r[i] = new Vector2( f[i * 2], f[i * 2 + 1] );
		return r;
	}

	/// <summary>
	/// The asset's name ("mdl/....rmdl") without reading the rest of the model, or null. Verified on v21 headers
	/// (0x60 bytes): the name is the page pointer at header + 8.
	/// </summary>
	public static string ReadName( RPak pak, RPak.Asset asset )
	{
		if ( asset.HeaderSize < 0x10 || !asset.Header.IsValid )
			return null;
		try
		{
			var name = pak.ReadString( pak.ReadPointer( asset.Header, 8 ), 512 );
			return string.IsNullOrWhiteSpace( name ) ? null : name.Replace( '\\', '/' );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException )
		{
			return null;
		}
	}

	/// <summary>A plain <see cref="IModelSource"/> for adapting whatever ModelAsset and ModelMesh return.</summary>
	public sealed record Adapter( string Name, IReadOnlyList<ModelBone> Bones, IReadOnlyList<string> BodyParts,
		IReadOnlyList<ModelMeshData> Meshes, IReadOnlyList<ulong> MaterialGuids, IReadOnlyList<float> LodSwitchPoints,
		BBox? Bounds, IReadOnlyList<ModelAnimationData> Animations = null, IReadOnlyList<ModelSkin> Skins = null,
		ModelCollision Collision = null, IReadOnlyList<ModelHitboxSet> HitboxSets = null ) : IModelSource;
}
