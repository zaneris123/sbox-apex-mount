using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a map, read by Code\Formats\MapAsset.cs (the "rmap" asset, v9: world geometry) and
// Code\Formats\MapEntities.cs (entities and static props). MapLoader only ever sees IMapSource.

/// <summary>A map: its world geometry, entities and static props, in Source units (inches, Z up).</summary>
public interface IMapSource
{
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
/// Uv0 may be null); <see cref="Indices"/> is a triangle list into them, in Respawn's winding. The material is referenced by <see cref="MaterialGuid"/> (0 when unknown) or
/// <see cref="MaterialName"/> (null when unknown). <see cref="LightmapUv"/> and <see cref="Colors"/> are parallel to
/// <see cref="Positions"/> too (either may be null): the UV into lightmap page <see cref="LightmapPage"/> (-1 when the
/// mesh isn't lightmapped), and the RGBA8 vertex colour as stored (red in the low byte, alpha in the top byte).
/// <see cref="Surface"/> is what it's made of (<see cref="SurfaceProperty.Id"/>), and <see cref="UpperSurface"/> what the layer
/// that the colour's alpha blends in is.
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
	Vector2[] LightmapUv = null,
	int LightmapPage = -1,
	uint[] Colors = null,
	byte Surface = 0,
	byte UpperSurface = 0 );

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
		MapAsset map;
		using ( LoadStats.Measure( "map open" ) )
			map = MapAsset.FromMapPak( pak, n => OpenPak( mount, n ), mount.GetStarPak );
		var entities = ReadEntitiesAndLumps( mount, map );
		var props = entities.StaticProps.Select( p => new MapStaticProp( p.ModelName, p.ModelGuid, p.Origin,
			new Angles( p.Angles.x, p.Angles.y, p.Angles.z ), p.Scale, p.Skin, p.Solid != 0 ) ).ToList();

		// World geometry: the BSP's model 0, from the same wrapped lumps, one mesh per worker.
		IReadOnlyList<MapAsset.WorldMesh> meshes;
		using ( LoadStats.Measure( "map world meshes (wall)" ) )
			meshes = map.BuildWorldMeshes( ParallelFor );
		using ( LoadStats.Measure( "map material names" ) )
			map.ResolveMaterials( ParallelFor, pak );

		var effectMaterials = FindEffectMaterials( mount, meshes );
		var world = new MapWorldMesh[meshes.Count];
		// The material sorts and lightmap headers each mesh's lightmap page comes from, read once before the workers share them.
		_ = map.MaterialSorts;
		_ = map.LightmapHeaders;
		var surfaces = map.ReadSurfaces();
		using ( LoadStats.Measure( "map world convert (wall)" ) )
			ParallelFor( 0, meshes.Count, i => world[i] = ConvertMesh( map, meshes[i], effectMaterials, surfaces ) );

		// The lighting is still to be read; the geometry has been copied out.
		map.ReleaseGeometry();
		return new Adapter( world.Where( w => w is not null ).ToList(), entities.Entities, props, map );
	}

	static void ParallelFor( int from, int to, Action<int> body ) => Sandbox.Utility.Parallel.For( from, to, body );

	/// <summary>The map's entities, and the lumps its world needs read into the map: independent reads, done all at once.</summary>
	static MapEntities ReadEntitiesAndLumps( GameMount mount, MapAsset map )
	{
		using var _ = LoadStats.Measure( "map entities + lumps (wall)" );
		MapEntities entities = null;
		var lumps = MapAsset.MeshLumps;
		ParallelFor( 0, lumps.Length + 1, i =>
		{
			if ( i == lumps.Length )
			{
				using ( LoadStats.Measure( "map entities" ) )
					entities = MapEntities.FromWrapFiles( map.Name, map.Files, mount.GetStarPak );
			}
			else
			{
				using ( LoadStats.Measure( "map lump read" ) )
					map.TryGetLump( lumps[i], out var _ );
			}
		} );
		return entities;
	}

	/// <summary>The world's materials that are unlit effects, each looked up once (its matl header is read).</summary>
	static HashSet<ulong> FindEffectMaterials( GameMount mount, IReadOnlyList<MapAsset.WorldMesh> meshes )
	{
		using var _ = LoadStats.Measure( "map effect materials (wall)" );
		var guids = meshes.Where( m => m.Positions is not null && m.Indices is { Length: > 0 } && !m.IsTool && m.MaterialGuid != 0 )
			.Select( m => m.MaterialGuid ).Distinct().ToArray();
		var effects = new bool[guids.Length];
		ParallelFor( 0, guids.Length, i => effects[i] = mount.IsEffectMaterial( guids[i] ) );
		return guids.Where( ( _, i ) => effects[i] ).ToHashSet();
	}

	/// <summary>A world mesh with what's drawn and solid of it decided; null when it's empty.</summary>
	static MapWorldMesh ConvertMesh( MapAsset map, MapAsset.WorldMesh m, HashSet<ulong> effectMaterials,
		IReadOnlyDictionary<string, (byte Upper, byte Base)> surfaces )
	{
		if ( m.Positions is null || m.Indices is null || m.Indices.Length == 0 )
			return null;
		// Tool surfaces (sky, nodraw, triggers, clips) aren't drawn; clips still collide.
		// Unlit effects (light shafts, holograms) aren't drawn or solid.
		var effect = !m.IsTool && effectMaterials.Contains( m.MaterialGuid );
		// Mesh flag 0x10: a layer drawn over other world geometry (decals, glass, and "_bm_transparent" blend layers).
		// It sits exactly on the surface beneath it, which already collides, so it isn't solid itself.
		var overlay = !m.IsTool && !effect && (m.Flags & MapAsset.MeshFlagOverlay) != 0;
		var solid = !effect && !overlay && (!m.IsTool || m.MaterialPath.Contains( "clip", StringComparison.Ordinal ));
		var surface = m.MaterialName is null ? default : surfaces.GetValueOrDefault( m.MaterialName );
		return new MapWorldMesh(
			ToVectors( m.Positions ), m.Normals is null ? null : ToVectors( m.Normals ),
			m.Uv0 is null ? null : ToVectors( m.Uv0 ), m.Indices, m.MaterialGuid, m.MaterialPath ?? m.MaterialName,
			solid, !m.IsTool && !effect,
			m.LightmapUv is null ? null : ToVectors( m.LightmapUv ), map.LightmapPageOf( m ), m.Colors, surface.Base, surface.Upper );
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
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{name} could not be opened: {e.Message}" );
			return null;
		}
	}

	/// <summary>A plain <see cref="IMapSource"/> for adapting whatever MapAsset and MapEntities return.</summary>
	public sealed record Adapter(
		IReadOnlyList<MapWorldMesh> WorldMeshes,
		IReadOnlyList<IReadOnlyDictionary<string, string>> Entities,
		IReadOnlyList<MapStaticProp> StaticProps,
		MapAsset Bsp = null ) : IMapSource;
}
