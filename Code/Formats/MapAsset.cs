using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// An Apex Legends map (late 2026 builds, rBSP v52 to v54).
/// <para>
/// The map pak (<c>mp_x.rpak</c>) holds one <c>rmap</c> v9 asset whose 0x68 byte header is all zeros in the shipped
/// files (no pointers, no GUID references, no data page, no starpak): it only marks the pak as a map. The level itself
/// is a classic Respawn BSP split into wrapped files (<c>wrap</c> assets):
/// </para>
/// <list type="bullet">
/// <item><c>&lt;map&gt;_client_perm.rpak</c>: <c>r2/maps/&lt;map&gt;.bsp</c> (the 0x810 byte header and lump directory)
/// and most <c>.bsp_lump.client</c> files, in pak pages (Oodle compressed or raw).</item>
/// <item><c>&lt;map&gt;_client_temp.rpak</c>: the rest of the lumps (entities 0x00, texdata 0x02, models 0x0E,
/// game lump 0x23, meshes 0x50, mesh bounds 0x51, material sorts 0x52, ...), streamed from
/// <c>pc_all.starpak</c> or <c>pc_all(01).starpak</c>, plus the <c>.ent</c> files.</item>
/// </list>
/// <para>
/// BSP header: <c>rBSP</c>, u16 version (52 lobby, 54 BR/arenas), u16 1, u32 map revision, u32 127, then 128 lumps of
/// (i32 offset, i32 length, i32 version, i32 fourCC). Offsets refer to the original monolithic file and are not
/// needed; lengths can disagree slightly with the wrapped file, which wins.
/// </para>
/// <para>
/// No file IO happens here: paks and starpaks come from the resolvers given to <see cref="Open"/>.
/// </para>
/// </summary>
public sealed partial class MapAsset
{
	// ------------------------------------------------------------------ lump ids

	public const int LumpTexData = 0x02;
	public const int LumpVertices = 0x03;
	public const int LumpModels = 0x0E;
	public const int LumpCollisionNodes = 0x12;
	public const int LumpCollisionLeaves = 0x13;
	public const int LumpTerrain = 0x15;
	public const int LumpTerrainHeights = 0x16;
	/// <summary>Surface names. In these builds texdata name offsets point into this lump (0x2B is a zeroed stub).</summary>
	public const int LumpSurfaceNames = 0x0F;
	public const int LumpVertexNormals = 0x1E;
	public const int LumpWorldLights = 0x36;
	public const int LumpVertexUnlit = 0x47;
	public const int LumpVertexLitFlat = 0x48;
	public const int LumpVertexLitBump = 0x49;
	public const int LumpVertexUnlitTS = 0x4A;
	public const int LumpMeshIndices = 0x4F;
	public const int LumpMeshes = 0x50;

	/// <summary>
	/// Mesh flag (+0x18) on layers drawn over other world geometry: decals, window glass, and blend layers
	/// ("_bm_transparent" materials) whose vertex alpha fades them into the surface beneath. Each lies exactly on that
	/// surface (seen on mp_rr_freedm_skulltown: 140 of 1472 meshes, e.g. 0x100210 over a floor's 0x100200).
	/// </summary>
	public const uint MeshFlagOverlay = 0x10;
	public const int LumpMaterialSorts = 0x52;
	public const int LumpLightmapHeaders = 0x53;

	public const int LumpCount = 128;

	// ------------------------------------------------------------------ raw records

	public readonly record struct LumpInfo( int Id, int Offset, int Length, int Version, uint FourCC, bool Available );

	/// <summary>Lump 0x02, 16 bytes: name offset into lump 0x0F, width, height, flags.</summary>
	public readonly record struct TexData( int NameOffset, int Width, int Height, int Flags, string Name );

	/// <summary>Lump 0x52, 12 bytes: i16 texdata, i16 lightmap page (-1 unlit), i16 cubemap, u16 unknown, i32 vertex offset.</summary>
	public readonly record struct MaterialSort( short TexData, short LightmapIndex, short CubemapIndex, ushort Unknown, int VertexOffset );

	/// <summary>
	/// Lump 0x50, 28 bytes. Vertex <c>i</c> of the mesh's vertex lump is <c>MaterialSort.VertexOffset + index</c>, where
	/// <c>index</c> comes from the u16 index buffer (lump 0x4F) starting at <see cref="FirstIndex"/>.
	/// </summary>
	/// <param name="FirstIndex">+0x00 u32, first entry in lump 0x4F.</param>
	/// <param name="TriangleCount">+0x04 u16.</param>
	/// <param name="FirstVertex">+0x06 u16, start of the mesh's vertex range (relative to the sort's vertex offset).
	/// A hint only: in district maps some meshes index a few vertices outside [FirstVertex, FirstVertex + VertexSpan].</param>
	/// <param name="VertexSpan">+0x08 u16, vertex count of the range minus one.</param>
	/// <param name="VertexType">+0x0A u8: 0 unlit (0x47), 1 lit flat (0x48), 2 lit bump (0x49), 3 unlit TS (0x4A).</param>
	/// <param name="Style">+0x0B u8, lightmap related (0xFF when unlit).</param>
	/// <param name="LuxelX">+0x10 u16 (0xFFFF when unlit).</param>
	/// <param name="LuxelY">+0x12 u16.</param>
	/// <param name="MaterialSortIndex">+0x16 u16 into lump 0x52.</param>
	/// <param name="Flags">+0x18 u32; bits 0x600 repeat the vertex type (0x000 lit flat, 0x200 lit bump, 0x400 unlit, 0x600 unlit TS).</param>
	public readonly record struct Mesh( uint FirstIndex, ushort TriangleCount, ushort FirstVertex, ushort VertexSpan,
		byte VertexType, byte Style, ushort LuxelX, ushort LuxelY, ushort MaterialSortIndex, uint Flags );

	/// <summary>Lump 0x0E, 64 bytes: mins, maxs, first mesh, mesh count, then 32 unknown bytes. Model 0 is the world.</summary>
	public readonly record struct Model( System.Numerics.Vector3 Mins, System.Numerics.Vector3 Maxs, int FirstMesh, int MeshCount );

	/// <summary>A world mesh ready for rendering, with its own vertices and 0 based triangle indices.</summary>
	public sealed class WorldMesh
	{
		public int VertexType;
		public uint Flags;
		public int MaterialSortIndex;
		/// <summary>The texdata (surface) name as stored, e.g. <c>WORLD\DEV\DEV_GRAY_512</c>.</summary>
		public string MaterialName;
		/// <summary>The matl asset path name, lower case with forward slashes, e.g. <c>world/dev/dev_gray_512</c>.</summary>
		public string MaterialPath;
		/// <summary>GUID of the matl asset, once <see cref="MapAsset.ResolveMaterials"/> found it; else 0.</summary>
		public ulong MaterialGuid;
		public System.Numerics.Vector3[] Positions;
		public System.Numerics.Vector3[] Normals;
		public System.Numerics.Vector2[] Uv0;
		/// <summary>Null for vertex types without a lightmap UV.</summary>
		public System.Numerics.Vector2[] LightmapUv;
		/// <summary>RGBA8 vertex colours as stored (little endian u32).</summary>
		public uint[] Colors;
		public int[] Indices;
		public System.Numerics.Vector3 Mins, Maxs;
		/// <summary>Tool textures (<c>TOOLS\...</c>: skybox, nodraw, clip, trigger, ...) that are not drawn normally.</summary>
		public bool IsTool => MaterialPath != null && MaterialPath.StartsWith( "tools/", StringComparison.Ordinal );
	}

	// ------------------------------------------------------------------ state

	/// <summary>The map name, like <c>mp_lobby</c>.</summary>
	public string Name { get; }
	/// <summary>Every wrapped file of the map (BSP header, lumps, .ent files, scripts), keyed by path with forward slashes.</summary>
	public IReadOnlyDictionary<string, MapEntities.WrapFile> Files => _files;

	private readonly LumpInfo[] _lumps;
	private readonly Dictionary<string, MapEntities.WrapFile> _files;
	private readonly Func<string, StarPak> _starPaks;
	private readonly Dictionary<int, byte[]> _cache = new();
	private readonly object _lock = new();

	private MapAsset( string name, Dictionary<string, MapEntities.WrapFile> files, Func<string, StarPak> starPaks )
	{
		Name = name;
		_files = files;
		_starPaks = starPaks;

		var header = ReadFile( $"r2/maps/{name}.bsp" ) ?? throw new FileNotFoundException( $"{name}: r2/maps/{name}.bsp is not in the map's paks." );
		if ( header.Length < 16 + LumpCount * 16 || BinaryPrimitives.ReadUInt32LittleEndian( header ) != 0x50534272 )
			throw new InvalidDataException( $"{name}: not an rBSP header." );
		_lumps = new LumpInfo[LumpCount];
		for ( var i = 0; i < LumpCount; i++ )
		{
			var e = header.AsSpan( 16 + i * 16 );
			_lumps[i] = new LumpInfo( i, BinaryPrimitives.ReadInt32LittleEndian( e ), BinaryPrimitives.ReadInt32LittleEndian( e[4..] ),
				BinaryPrimitives.ReadInt32LittleEndian( e[8..] ), BinaryPrimitives.ReadUInt32LittleEndian( e[12..] ),
				_files.ContainsKey( LumpPath( i ) ) );
		}
	}

	/// <summary>Opens a map by name.</summary>
	/// <param name="mapName">e.g. <c>mp_lobby</c>.</param>
	/// <param name="paks">Opens a pak by file name (<c>mp_lobby_client_perm.rpak</c>); may return null for missing paks.</param>
	/// <param name="starPaks">Opens a starpak by the path stored in the pak (<c>paks/Win64/pc_all(01).starpak</c>);
	/// it must also accept the <c>(01)</c> patch starpaks, which the client_temp paks stream from.</param>
	public static MapAsset Open( string mapName, Func<string, RPak> paks, Func<string, StarPak> starPaks )
	{
		var files = new Dictionary<string, MapEntities.WrapFile>( StringComparer.OrdinalIgnoreCase );
		foreach ( var suffix in new[] { "_client_perm", "_client_temp", "" } )
		{
			var pak = paks?.Invoke( mapName + suffix + ".rpak" );
			if ( pak == null ) continue;
			foreach ( var f in MapEntities.ListWrapFiles( pak ) )
				if ( f.Path != null ) files.TryAdd( f.Path, f );
		}
		return new MapAsset( mapName, files, starPaks );
	}

	/// <summary>Opens the map whose map pak (the one with the rmap asset) is given; the name comes from the pak name.</summary>
	public static MapAsset FromMapPak( RPak mapPak, Func<string, RPak> paks, Func<string, StarPak> starPaks )
	{
		var name = Path.GetFileNameWithoutExtension( mapPak.Name );
		return Open( name, n => string.Equals( n, mapPak.Name, StringComparison.OrdinalIgnoreCase ) ? mapPak : paks?.Invoke( n ), starPaks );
	}

	public string LumpPath( int id ) => $"r2/maps/{Name}.bsp.{id:X4}.bsp_lump.client";

	/// <summary>Reads any wrapped file of the map by path (forward or back slashes), or null if there is none.</summary>
	public byte[] ReadFile( string path )
	{
		path = path.Replace( '\\', '/' );
		return _files.TryGetValue( path, out var f ) ? MapEntities.ReadWrapFile( f, _starPaks ) : null;
	}

	// ------------------------------------------------------------------ raw lump access

	/// <summary>The decompressed lump, cached. Lumps that are listed as empty return an empty array.</summary>
	public bool TryGetLump( int id, out byte[] data )
	{
		data = null;
		if ( id < 0 || id >= LumpCount ) return false;
		lock ( _lock )
		{
			if ( _cache.TryGetValue( id, out data ) ) return true;
		}
		if ( _lumps[id].Available )
			data = ReadFile( LumpPath( id ) );
		else if ( _lumps[id].Length == 0 )
			data = Array.Empty<byte>();
		else
			return false;
		lock ( _lock ) _cache[id] = data;
		return true;
	}

	public byte[] GetLump( int id ) =>
		TryGetLump( id, out var data ) ? data : throw new KeyNotFoundException( $"{Name}: lump 0x{id:X2} is not in the map's paks." );

	/// <summary>
	/// Drops what the world meshes were built from, and the meshes themselves (180 MB of lumps alone on a battle royale map).
	/// Anything asked for again is read again.
	/// </summary>
	public void ReleaseGeometry()
	{
		lock ( _lock )
			foreach ( var id in MeshLumps )
				_cache.Remove( id );
		_vertices = _normals = null;
		_indices = null;
		_world = null;
	}

	// ------------------------------------------------------------------ typed lumps

	private static float F( ReadOnlySpan<byte> s, int o ) => BitConverter.Int32BitsToSingle( BinaryPrimitives.ReadInt32LittleEndian( s[o..] ) );
	private static System.Numerics.Vector3 V3( ReadOnlySpan<byte> s, int o ) => new( F( s, o ), F( s, o + 4 ), F( s, o + 8 ) );

	private static System.Numerics.Vector3[] ReadVec3( byte[] d )
	{
		var r = new System.Numerics.Vector3[d.Length / 12];
		for ( var i = 0; i < r.Length; i++ ) r[i] = V3( d, i * 12 );
		return r;
	}

	private System.Numerics.Vector3[] _vertices, _normals;
	public System.Numerics.Vector3[] Vertices => _vertices ??= ReadVec3( GetLump( LumpVertices ) );
	public System.Numerics.Vector3[] VertexNormals => _normals ??= ReadVec3( GetLump( LumpVertexNormals ) );

	/// <summary>A NUL terminated string from lump 0x0F at a texdata name offset.</summary>
	public string GetSurfaceName( int offset )
	{
		if ( !TryGetLump( LumpSurfaceNames, out var d ) || offset < 0 || offset >= d.Length ) return null;
		var end = Array.IndexOf( d, (byte)0, offset );
		return Encoding.ASCII.GetString( d, offset, (end < 0 ? d.Length : end) - offset );
	}

	private TexData[] _texData;
	public TexData[] TexDatas => _texData ??= ReadTexData();

	private TexData[] ReadTexData()
	{
		var d = GetLump( LumpTexData );
		var r = new TexData[d.Length / 16];
		for ( var i = 0; i < r.Length; i++ )
		{
			var s = d.AsSpan( i * 16 );
			var off = BinaryPrimitives.ReadInt32LittleEndian( s );
			r[i] = new TexData( off, BinaryPrimitives.ReadInt32LittleEndian( s[4..] ), BinaryPrimitives.ReadInt32LittleEndian( s[8..] ),
				BinaryPrimitives.ReadInt32LittleEndian( s[12..] ), GetSurfaceName( off ) );
		}
		return r;
	}

	private MaterialSort[] _sorts;
	public MaterialSort[] MaterialSorts => _sorts ??= ReadSorts();

	private MaterialSort[] ReadSorts()
	{
		var d = GetLump( LumpMaterialSorts );
		var r = new MaterialSort[d.Length / 12];
		for ( var i = 0; i < r.Length; i++ )
		{
			var s = d.AsSpan( i * 12 );
			r[i] = new MaterialSort( BinaryPrimitives.ReadInt16LittleEndian( s ), BinaryPrimitives.ReadInt16LittleEndian( s[2..] ),
				BinaryPrimitives.ReadInt16LittleEndian( s[4..] ), BinaryPrimitives.ReadUInt16LittleEndian( s[6..] ),
				BinaryPrimitives.ReadInt32LittleEndian( s[8..] ) );
		}
		return r;
	}

	private Mesh[] _meshes;
	public Mesh[] Meshes => _meshes ??= ReadMeshes();

	private Mesh[] ReadMeshes()
	{
		var d = GetLump( LumpMeshes );
		var r = new Mesh[d.Length / 28];
		for ( var i = 0; i < r.Length; i++ )
		{
			var s = d.AsSpan( i * 28 );
			r[i] = new Mesh( BinaryPrimitives.ReadUInt32LittleEndian( s ), BinaryPrimitives.ReadUInt16LittleEndian( s[4..] ),
				BinaryPrimitives.ReadUInt16LittleEndian( s[6..] ), BinaryPrimitives.ReadUInt16LittleEndian( s[8..] ), s[10], s[11],
				BinaryPrimitives.ReadUInt16LittleEndian( s[0x10..] ), BinaryPrimitives.ReadUInt16LittleEndian( s[0x12..] ),
				BinaryPrimitives.ReadUInt16LittleEndian( s[0x16..] ), BinaryPrimitives.ReadUInt32LittleEndian( s[0x18..] ) );
		}
		return r;
	}

	private Model[] _models;
	public Model[] Models => _models ??= ReadModels();

	private Model[] ReadModels()
	{
		var d = GetLump( LumpModels );
		var r = new Model[d.Length / 64];
		for ( var i = 0; i < r.Length; i++ )
		{
			var s = d.AsSpan( i * 64 );
			r[i] = new Model( V3( s, 0 ), V3( s, 12 ), BinaryPrimitives.ReadInt32LittleEndian( s[24..] ), BinaryPrimitives.ReadInt32LittleEndian( s[28..] ) );
		}
		return r;
	}

	private ushort[] _indices;
	public ushort[] MeshIndices => _indices ??= ReadIndices();

	private ushort[] ReadIndices()
	{
		var d = GetLump( LumpMeshIndices );
		var r = new ushort[d.Length / 2];
		for ( var i = 0; i < r.Length; i++ ) r[i] = BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( i * 2 ) );
		return r;
	}

	public static int VertexLumpOf( int vertexType ) => vertexType switch
	{
		0 => LumpVertexUnlit,
		1 => LumpVertexLitFlat,
		2 => LumpVertexLitBump,
		3 => LumpVertexUnlitTS,
		_ => throw new InvalidDataException( $"Unknown mesh vertex type {vertexType}." )
	};

	public static int VertexStrideOf( int vertexType ) => vertexType switch { 0 => 20, 1 => 28, 2 => 32, 3 => 24, _ => 0 };
	public static bool HasLightmapUv( int vertexType ) => vertexType == 1 || vertexType == 2;

	// ------------------------------------------------------------------ world meshes

	/// <summary>What <see cref="BuildWorldMeshes"/> built.</summary>
	private List<WorldMesh> _world;

	/// <summary>The lumps <see cref="BuildMesh"/> reads.</summary>
	public static readonly int[] MeshLumps = [LumpVertices, LumpVertexNormals, LumpMeshIndices, LumpMeshes, LumpMaterialSorts,
		LumpTexData, LumpSurfaceNames, LumpModels, LumpVertexUnlit, LumpVertexLitFlat, LumpVertexLitBump, LumpVertexUnlitTS];

	/// <summary>
	/// The world (model 0) as standalone meshes, built with <paramref name="parallelFor"/> (from, to, body) and kept until
	/// <see cref="ReleaseGeometry"/>.
	/// </summary>
	public IReadOnlyList<WorldMesh> BuildWorldMeshes( Action<int, int, Action<int>> parallelFor )
	{
		if ( _world != null )
			return _world;
		// The lazily parsed tables are filled here, on one thread, so the workers only read them.
		var mdl = Models[0];
		_ = Meshes;
		_ = MaterialSorts;
		_ = TexDatas;
		_ = Vertices;
		_ = VertexNormals;
		_ = MeshIndices;
		for ( var type = 0; type < 4; type++ )
			TryGetLump( VertexLumpOf( type ), out _ );
		var result = new WorldMesh[mdl.MeshCount];
		parallelFor( 0, mdl.MeshCount, i =>
		{
			var m = BuildMesh( mdl.FirstMesh + i );
			result[i] = m;
		} );
		return _world = new List<WorldMesh>( result );
	}

	/// <summary>Builds one mesh (index into lump 0x50).</summary>
	public WorldMesh BuildMesh( int meshIndex )
	{
		var mesh = Meshes[meshIndex];
		var sort = MaterialSorts[mesh.MaterialSortIndex];
		var tex = sort.TexData >= 0 && sort.TexData < TexDatas.Length ? TexDatas[sort.TexData] : default;
		var positions = Vertices;
		var normals = VertexNormals;
		var indices = MeshIndices;
		var type = mesh.VertexType;
		var stride = VertexStrideOf( type );
		var vdata = GetLump( VertexLumpOf( type ) );
		var hasLm = HasLightmapUv( type );

		var remap = new Dictionary<int, int>();
		var p = new List<System.Numerics.Vector3>();
		var n = new List<System.Numerics.Vector3>();
		var uv = new List<System.Numerics.Vector2>();
		var lm = hasLm ? new List<System.Numerics.Vector2>() : null;
		var col = new List<uint>();
		var tri = new int[mesh.TriangleCount * 3];

		for ( var k = 0; k < tri.Length; k++ )
		{
			var v = sort.VertexOffset + indices[mesh.FirstIndex + k];
			if ( !remap.TryGetValue( v, out var local ) )
			{
				local = p.Count;
				remap[v] = local;
				var s = vdata.AsSpan( v * stride, stride );
				var pi = BinaryPrimitives.ReadInt32LittleEndian( s );
				var ni = BinaryPrimitives.ReadInt32LittleEndian( s[4..] );
				p.Add( (uint)pi < (uint)positions.Length ? positions[pi] : default );
				n.Add( (uint)ni < (uint)normals.Length ? normals[ni] : System.Numerics.Vector3.UnitZ );
				uv.Add( new System.Numerics.Vector2( F( s, 8 ), F( s, 12 ) ) );
				col.Add( BinaryPrimitives.ReadUInt32LittleEndian( s[16..] ) );
				lm?.Add( new System.Numerics.Vector2( F( s, 20 ), F( s, 24 ) ) );
			}
			tri[k] = local;
		}

		var w = new WorldMesh
		{
			VertexType = type,
			Flags = mesh.Flags,
			MaterialSortIndex = mesh.MaterialSortIndex,
			MaterialName = tex.Name,
			MaterialPath = tex.Name?.Replace( '\\', '/' ).ToLowerInvariant(),
			Positions = p.ToArray(),
			Normals = n.ToArray(),
			Uv0 = uv.ToArray(),
			LightmapUv = lm?.ToArray(),
			Colors = col.ToArray(),
			Indices = tri,
			Mins = new System.Numerics.Vector3( float.MaxValue ),
			Maxs = new System.Numerics.Vector3( float.MinValue ),
		};
		foreach ( var v in w.Positions )
		{
			w.Mins = System.Numerics.Vector3.Min( w.Mins, v );
			w.Maxs = System.Numerics.Vector3.Max( w.Maxs, v );
		}
		return w;
	}

	// ------------------------------------------------------------------ materials

	/// <summary>
	/// Maps matl asset names (lower case, forward slashes, e.g. <c>world/dev/dev_gray_512</c>) to their GUIDs, reading them
	/// with <paramref name="parallelFor"/> (from, to, body). The first asset of a name wins, as in pak order. The matl v23
	/// header has a name pointer at +0x18.
	/// </summary>
	public static Dictionary<string, ulong> ListMaterials( RPak pak, Action<int, int, Action<int>> parallelFor )
	{
		var result = new Dictionary<string, ulong>( StringComparer.OrdinalIgnoreCase );
		var type = RPak.FourCC( "matl" );
		var assets = pak.Assets.Where( a => a.Type == type && a.HeaderSize >= 0x20 ).ToArray();
		var names = new string[assets.Length];
		void Read( int i )
		{
			var a = assets[i];
			var h = pak.Read( a.Header, 0x20 );
			var ptr = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x18 ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x1C ) ) );
			names[i] = pak.ReadString( ptr );
		}
		parallelFor( 0, assets.Length, Read );
		for ( var i = 0; i < assets.Length; i++ )
			if ( !string.IsNullOrEmpty( names[i] ) ) result.TryAdd( names[i].Replace( '\\', '/' ), assets[i].Guid );
		return result;
	}

	/// <summary>
	/// Fills <see cref="WorldMesh.MaterialGuid"/> of the built world meshes from the matl assets of the given paks (normally
	/// the map pak), reading their names with <paramref name="parallelFor"/> (from, to, body). Returns how many were resolved.
	/// </summary>
	public int ResolveMaterials( Action<int, int, Action<int>> parallelFor, params RPak[] paks )
	{
		var names = new Dictionary<string, ulong>( StringComparer.OrdinalIgnoreCase );
		foreach ( var pak in paks )
			if ( pak != null )
				foreach ( var kv in ListMaterials( pak, parallelFor ) ) names.TryAdd( kv.Key, kv.Value );
		var count = 0;
		foreach ( var m in _world ?? [] )
			if ( m.MaterialPath != null && names.TryGetValue( m.MaterialPath, out var g ) )
			{
				m.MaterialGuid = g;
				count++;
			}
		return count;
	}
}
