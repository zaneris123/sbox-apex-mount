using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a map, read by Code\Formats\MapAsset.cs (the "rmap" asset, v9: world geometry) and
// Code\Formats\MapEntities.cs (entities and static props). MapLoader only ever sees IMapSource.

/// <summary>A map: its world geometry, entities and static props, in Source units (inches, Z up).</summary>
public interface IMapSource
{
	/// <summary>The map's name, e.g. "mp_rr_olympus_mu3".</summary>
	string Name { get; }

	/// <summary>The bounds of the world geometry (or the playable area, if the map stores that instead).</summary>
	BBox Bounds { get; }

	/// <summary>The world geometry, one entry per mesh as the map stores it. The loader batches them by material.</summary>
	IReadOnlyList<MapWorldMesh> WorldMeshes { get; }

	/// <summary>Every entity's key/values (classname, origin "x y z", angles "pitch yaw roll", model, ...).</summary>
	IReadOnlyList<IReadOnlyDictionary<string, string>> Entities { get; }

	/// <summary>The static props.</summary>
	IReadOnlyList<MapStaticProp> StaticProps { get; }

	/// <summary>The map's BSP data (lightmaps, light probes, world lights), or null when the source has none.</summary>
	MapAsset Bsp { get; }
}

/// <summary>
/// One world mesh. <see cref="Positions"/>, <see cref="Normals"/> and <see cref="Uv0"/> are parallel arrays (Normals and
/// Uv0 may be null); <see cref="Indices"/> is a triangle list into them, in Respawn's winding (see
/// <see cref="MapLoader.FlipWinding"/>). The material is referenced by <see cref="MaterialGuid"/> (0 when unknown) or
/// <see cref="MaterialName"/> (null when unknown). <see cref="LightmapUv"/> and <see cref="Colors"/> are parallel to
/// <see cref="Positions"/> too (either may be null): the UV into lightmap page <see cref="LightmapPage"/> (-1 when the
/// mesh isn't lightmapped), and the RGBA8 vertex colour as stored (red in the low byte, alpha in the top byte).
/// </summary>
public sealed record MapWorldMesh(
	Vector3[] Positions,
	Vector3[] Normals,
	Vector2[] Uv0,
	int[] Indices,
	ulong MaterialGuid,
	string MaterialName,
	bool Solid = true,
	bool Visible = true,
	bool Overlay = false,
	bool Faded = false,
	Vector2[] LightmapUv = null,
	int LightmapPage = -1,
	uint[] Colors = null );

/// <summary>
/// One static prop. The model is an "mdl_" asset in the same map pak, referenced by <see cref="ModelGuid"/> (0 when
/// unknown) or <see cref="ModelName"/> (e.g. "mdl/foliage/tree_01.rmdl", null when unknown). Angles are pitch, yaw, roll
/// in degrees; a <see cref="Scale"/> of 0 or less means 1.
/// </summary>
public readonly record struct MapStaticProp(
	string ModelName,
	ulong ModelGuid,
	Vector3 Origin,
	Angles Angles,
	float Scale,
	int Flags,
	int Skin = 0,
	bool Solid = true );

internal static class MapSource
{
	/// <summary>The rmap asset type.</summary>
	public static readonly uint Rmap = RPak.FourCC( "rmap" );

	/// <summary>The pak's one rmap asset, or null when it has none.</summary>
	public static RPak.Asset? FindMapAsset( RPak pak )
	{
		foreach ( var asset in pak.Assets )
		{
			if ( asset.Type == Rmap )
				return asset;
		}
		return null;
	}

	/// <summary>
	/// Reads a map from its pak's rmap asset. Entities and static props are wired to <see cref="MapEntities"/>, which
	/// reads the BSP's wrapped files from <c>&lt;map&gt;_client_perm.rpak</c> / <c>_client_temp.rpak</c> (opened here,
	/// through the mount, only when the map loads).
	/// The world geometry comes from <see cref="MapAsset"/>.
	/// </summary>
	public static IMapSource Open( GameMount mount, RPak pak, RPak.Asset asset )
	{
		var name = System.IO.Path.GetFileNameWithoutExtension( pak.Name ).ToLowerInvariant();
		static void ParallelFor( int from, int to, Action<int> body ) => Sandbox.Utility.Parallel.For( from, to, body );

		// The entities and the world's lumps are independent reads (Oodle and starpak streams): do them all at once.
		MapAsset map;
		using ( LoadStats.Measure( "map open" ) )
			map = MapAsset.FromMapPak( pak, n => OpenPak( mount, n ), mount.GetStarPak );
		MapEntities entities = null;
		using ( LoadStats.Measure( "map entities + lumps (wall)" ) )
		{
			var lumps = MapAsset.MeshLumps;
			ParallelFor( 0, lumps.Length + 1, i =>
			{
				if ( i == lumps.Length )
				{
					using ( LoadStats.Measure( "map entities" ) )
						entities = MapEntities.FromMap( pak, asset, n => OpenPak( mount, n ), mount.GetStarPak );
				}
				else
				{
					using ( LoadStats.Measure( "map lump read" ) )
						map.TryGetLump( lumps[i], out _ );
				}
			} );
		}

		var props = new List<MapStaticProp>( entities.StaticProps.Count );
		foreach ( var p in entities.StaticProps )
		{
			props.Add( new MapStaticProp( p.ModelName, p.ModelGuid, p.Origin,
				new Angles( p.Angles.x, p.Angles.y, p.Angles.z ), p.Scale, p.Flags, p.Skin, p.Solid != 0 ) );
		}

		// World geometry: the BSP's model 0, from the same wrapped lumps, one mesh per worker.
		IReadOnlyList<MapAsset.WorldMesh> meshes;
		using ( LoadStats.Measure( "map world meshes (wall)" ) )
			meshes = map.BuildWorldMeshes( ParallelFor );
		using ( LoadStats.Measure( "map material names" ) )
			map.ResolveMaterials( ParallelFor, pak );

		// Which materials are unlit effects, once per material (each reads its matl header).
		var materialGuids = new HashSet<ulong>();
		foreach ( var m in meshes )
		{
			if ( m.Positions is not null && m.Indices is { Length: > 0 } && !m.IsTool && m.MaterialGuid != 0 )
				materialGuids.Add( m.MaterialGuid );
		}
		var guidList = materialGuids.ToArray();
		var effects = new bool[guidList.Length];
		using ( LoadStats.Measure( "map effect materials (wall)" ) )
			ParallelFor( 0, guidList.Length, i => effects[i] = mount.IsEffectMaterial( guidList[i] ) );
		var effectMaterials = new HashSet<ulong>();
		for ( var i = 0; i < guidList.Length; i++ )
		{
			if ( effects[i] )
				effectMaterials.Add( guidList[i] );
		}

		var converted = new MapWorldMesh[meshes.Count];
		// The material sorts and lightmap headers each mesh's lightmap page comes from, read once before the workers share them.
		_ = map.MaterialSorts;
		_ = map.LightmapHeaders;
		using ( LoadStats.Measure( "map world convert (wall)" ) )
		{
			ParallelFor( 0, meshes.Count, i =>
			{
				var m = meshes[i];
				if ( m.Positions is null || m.Indices is null || m.Indices.Length == 0 )
					return;
				// Tool surfaces (sky, nodraw, triggers, clips) aren't drawn; clips still collide.
				// Unlit effects (light shafts, holograms) aren't drawn or solid.
				var effect = !m.IsTool && effectMaterials.Contains( m.MaterialGuid );
				// Mesh flag 0x10: a layer drawn over other world geometry (decals, glass, and "_bm_transparent" blend layers).
				// It sits exactly on the surface beneath it, which already collides, so it isn't solid itself.
				var overlay = !m.IsTool && !effect && (m.Flags & MapAsset.MeshFlagOverlay) != 0;
				// Some fade into the surface by vertex alpha (blend layers, drips, bolt decals); most are fully opaque.
				var faded = overlay && m.Colors is { } colors && Array.Exists( colors, c => (c >> 24) != 0xFF );
				var solid = !effect && !overlay && (!m.IsTool || m.MaterialPath.Contains( "clip", StringComparison.Ordinal ));
				converted[i] = new MapWorldMesh(
					ToVectors( m.Positions ), m.Normals is null ? null : ToVectors( m.Normals ),
					m.Uv0 is null ? null : ToVectors( m.Uv0 ), m.Indices, m.MaterialGuid, m.MaterialPath ?? m.MaterialName,
					solid, !m.IsTool && !effect, overlay, faded,
					m.LightmapUv is null ? null : ToVectors( m.LightmapUv ), map.LightmapPageOf( m ), m.Colors );
			} );
		}
		var world = new List<MapWorldMesh>( meshes.Count );
		foreach ( var w in converted )
		{
			if ( w is not null )
				world.Add( w );
		}

		// Bounds of what there is: the props and the world (each mesh's bounds hold all of its points).
		var bounds = default( BBox );
		var first = true;
		foreach ( var p in props )
		{
			bounds = first ? new BBox( p.Origin, p.Origin ) : bounds.AddPoint( p.Origin );
			first = false;
		}
		for ( var i = 0; i < meshes.Count; i++ )
		{
			if ( converted[i] is null )
				continue;
			var m = meshes[i];
			var min = new Vector3( m.Mins.X, m.Mins.Y, m.Mins.Z );
			var max = new Vector3( m.Maxs.X, m.Maxs.Y, m.Maxs.Z );
			bounds = first ? new BBox( min, min ) : bounds.AddPoint( min );
			bounds = bounds.AddPoint( max );
			first = false;
		}

		// The lighting is still to be read; the geometry has been copied out.
		map.ReleaseGeometry();
		return new Adapter( name, bounds, world, entities.Entities, props, map );
	}

	static Vector3[] ToVectors( System.Numerics.Vector3[] source )
	{
		var result = new Vector3[source.Length];
		for ( var i = 0; i < source.Length; i++ )
			result[i] = new Vector3( source[i].X, source[i].Y, source[i].Z );
		return result;
	}

	static Vector2[] ToVectors( System.Numerics.Vector2[] source )
	{
		var result = new Vector2[source.Length];
		for ( var i = 0; i < source.Length; i++ )
			result[i] = new Vector2( source[i].X, source[i].Y );
		return result;
	}

	/// <summary>A base pak by file name through the mount, or null when it isn't installed or can't be opened.</summary>
	static RPak OpenPak( GameMount mount, string name )
	{
		if ( !mount.BasePaks.Contains( name, StringComparer.OrdinalIgnoreCase ) )
			return null;
		try
		{
			return mount.GetPak( name );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException )
		{
			Log.Warning( $"{name} could not be opened: {e.Message}" );
			return null;
		}
	}

	/// <summary>A plain <see cref="IMapSource"/> for adapting whatever MapAsset and MapEntities return.</summary>
	public sealed record Adapter(
		string Name,
		BBox Bounds,
		IReadOnlyList<MapWorldMesh> WorldMeshes,
		IReadOnlyList<IReadOnlyDictionary<string, string>> Entities,
		IReadOnlyList<MapStaticProp> StaticProps,
		MapAsset Bsp = null ) : IMapSource;
}
