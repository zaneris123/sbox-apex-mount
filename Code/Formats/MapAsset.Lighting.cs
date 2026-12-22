using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ApexMount.Formats;

/// <summary>
/// The map's baked lighting lumps, read as the Titanfall 2 mount's RespawnBsp reads Titanfall 2's (rBSP v37), with the
/// layouts checked against mp_rr_freedm_skulltown (v54) and snake-biscuits' bsp_tool (branches/respawn/apex_legends.py).
/// <list type="bullet">
/// <item>0x53 lightmap headers, 8 bytes each: u32 type, u16 width, u16 height. Skull Town has one page, 640 x 568, type 0x80B.</item>
/// <item>0x62 sky lightmap, per page a colour plane then a direction plane, 4 bytes a texel each (Skull Town: 640 * 568 * 8
/// bytes exactly). Unlike Titanfall 2's RGBM colour, Apex's colour is RGB9E5 (three 9-bit mantissas and a shared 5-bit
/// exponent, bias 15): decoded that way neighbouring texels differ by 30% on average against 56% read as RGBM, the
/// exponents cluster on 11 and 12 and the values come out a smooth, slightly blue sky light. The direction plane is
/// RGBA8, xyz * 2.007874 - 1 as the shaders decode it (mean length 0.35).</item>
/// <item>0x36 world lights, Titanfall 2's version 3 records, 112 bytes (Skull Town: 241 = one sky ambient, one sun,
/// 12 point lights, 227 spots, matching its light / light_spot entities).</item>
/// <item>0x65 light probes, 44 bytes: Titanfall 2's 48 byte probe without its last four bytes (sixteen int16 / 8192, four
/// u8 light weights at 32, four int16 light slots at 36). The 23,076 references in 0x68 name probes up to 44,114, and
/// the lump holds exactly 44,115 records of 44 bytes.</item>
/// <item>0x68 light probe references, 20 bytes: position, probe index, a u32 that isn't needed here.</item>
/// <item>0x69 real-time light lightmap, per page Titanfall 2's packed light IDs (4 bytes a texel: a page in the top byte, four
/// 6-bit slots below, 63 empty) followed by the four lights' baked visibilities, which Apex block-compresses where Titanfall 2
/// stores RGBA8: two BC5 planes, slots 0 and 1 then slots 2 and 3 (Skull Town: 640 * 568 * 6 bytes exactly). Read that way
/// every texel listing no light in a slot decodes to 0 there, and texels listing one average 0.55 to 0.79.</item>
/// <item>0x7A real-time light table, u16 light numbers, 63 a page: page * 63 + slot. They count world lights without the
/// sky-ambient ones, as the probes' do. Skull Town has 189 entries.</item>
/// </list>
/// <para>
/// Not read: 0x61 (2 bytes a texel of what looks like block-compressed data, unknown). 0x2A cubemaps (24 bytes: int3
/// origin, index, a u64 that looks like a texture GUID) aren't needed: reflections are rendered by the engine's probes.
/// </para>
/// </summary>
public sealed partial class MapAsset
{
	public const int LumpLightmapDataSky = 0x62;
	public const int LumpLightProbes = 0x65;
	public const int LumpLightProbeReferences = 0x68;
	public const int LumpLightmapDataRealTimeLights = 0x69;
	public const int LumpLightmapRealTimeLightPages = 0x7A;

	/// <summary>Size of a light probe record in lump 0x65.</summary>
	public const int LightProbeSize = 44;

	/// <summary>Lump 0x53, 8 bytes: type, then the page's size in texels.</summary>
	public readonly record struct LightmapHeader( uint Type, int Width, int Height );

	/// <summary>One sky lightmap page: <see cref="Color"/> RGB9E5 and <see cref="Direction"/> RGBA8, a u32 per texel each.</summary>
	public sealed record LightmapPage( int Width, int Height, byte[] Color, byte[] Direction );

	/// <summary>
	/// A world light (lump 0x36, Titanfall 2's version 3: Source's dworldlight_t plus three fields, 112 bytes): origin,
	/// intensity (linear colour), normal (a spot's or the sun's direction), type at +52, stopdot, stopdot2, exponent,
	/// radius, linear and quadratic falloff, flags at +88 (0x20 inverse-square falloff).
	/// </summary>
	public readonly record struct WorldLight( System.Numerics.Vector3 Origin, System.Numerics.Vector3 Intensity, System.Numerics.Vector3 Normal,
		int Type, float StopDot, float StopDot2, float Exponent, float Radius, float Linear, float Quadratic, int Flags );

	/// <summary>World light types (Source's emittype_t): point, spot, sun (emit_skylight), sky ambient.</summary>
	public const int WorldLightPoint = 1, WorldLightSpot = 2, WorldLightSun = 3, WorldLightSkyAmbient = 5;

	private LightmapHeader[] _lightmapHeaders;

	/// <summary>The lightmap pages' headers (lump 0x53); empty when the map has none.</summary>
	public LightmapHeader[] LightmapHeaders => _lightmapHeaders ??= ReadLightmapHeaders();

	private LightmapHeader[] ReadLightmapHeaders()
	{
		if ( !TryGetLump( LumpLightmapHeaders, out var d ) || d is null )
			return [];
		var r = new LightmapHeader[d.Length / 8];
		for ( var i = 0; i < r.Length; i++ )
		{
			var s = d.AsSpan( i * 8 );
			r[i] = new LightmapHeader( BinaryPrimitives.ReadUInt32LittleEndian( s ), BinaryPrimitives.ReadUInt16LittleEndian( s[4..] ),
				BinaryPrimitives.ReadUInt16LittleEndian( s[6..] ) );
		}
		return r;
	}

	/// <summary>One page of the real-time light lightmap: each texel's packed light IDs, and two BC5 visibility planes.</summary>
	public sealed record RealTimeLightPage( int Width, int Height, byte[] Ids, byte[] Visibility01, byte[] Visibility23 );

	/// <summary>
	/// The real-time light lightmap pages (lump 0x69), in header order: per page the light IDs, 4 bytes a texel, then the
	/// visibilities of slots 0 and 1 and of slots 2 and 3, each a BC5 texture of the page's size. Pages the lump is too
	/// short for are left off. Not cached: the loader makes textures of them once.
	/// </summary>
	public RealTimeLightPage[] ReadRealTimeLightPages()
	{
		var headers = LightmapHeaders;
		if ( headers.Length == 0 || !TryGetLump( LumpLightmapDataRealTimeLights, out var data ) || data is null )
			return [];
		var pages = new List<RealTimeLightPage>( headers.Length );
		var offset = 0;
		foreach ( var header in headers )
		{
			var ids = header.Width * header.Height * 4;
			var plane = (header.Width + 3) / 4 * ((header.Height + 3) / 4) * 16;
			if ( ids <= 0 || offset + ids + plane * 2 > data.Length )
				break;
			pages.Add( new RealTimeLightPage( header.Width, header.Height, data.AsSpan( offset, ids ).ToArray(),
				data.AsSpan( offset + ids, plane ).ToArray(), data.AsSpan( offset + ids + plane, plane ).ToArray() ) );
			offset += ids + plane * 2;
		}
		return pages.ToArray();
	}

	/// <summary>The real-time light table (lump 0x7A): the light number (sky-ambient lights not counted) each page's 63 slots mean; empty when there's none.</summary>
	public ushort[] ReadRealTimeLightTable()
	{
		if ( !TryGetLump( LumpLightmapRealTimeLightPages, out var d ) || d is null )
			return [];
		var table = new ushort[d.Length / 2];
		for ( var i = 0; i < table.Length; i++ )
			table[i] = BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( i * 2 ) );
		return table;
	}

	/// <summary>
	/// The sky lightmap pages (lump 0x62), in header order, each a colour plane then a direction plane as in Titanfall 2.
	/// Pages the lump is too short for are left off. Not cached: the loader makes textures of them once.
	/// </summary>
	public LightmapPage[] ReadSkyLightmapPages()
	{
		var headers = LightmapHeaders;
		if ( headers.Length == 0 || !TryGetLump( LumpLightmapDataSky, out var data ) || data is null )
			return [];
		var pages = new List<LightmapPage>( headers.Length );
		var offset = 0;
		foreach ( var header in headers )
		{
			var plane = header.Width * header.Height * 4;
			if ( plane <= 0 || offset + plane * 2 > data.Length )
				break;
			pages.Add( new LightmapPage( header.Width, header.Height, data.AsSpan( offset, plane ).ToArray(), data.AsSpan( offset + plane, plane ).ToArray() ) );
			offset += plane * 2;
		}
		return pages.ToArray();
	}

	/// <summary>An RGB9E5 texel as linear colour: each 9-bit mantissa times 2^(exponent - 15 - 9).</summary>
	public static System.Numerics.Vector3 DecodeRgb9e5( uint packed )
	{
		var scale = MathF.Pow( 2, (int)(packed >> 27) - 24 );
		return new System.Numerics.Vector3( (packed & 511) * scale, ((packed >> 9) & 511) * scale, ((packed >> 18) & 511) * scale );
	}

	/// <summary>
	/// The lightmap page a world mesh samples (its material sort's), or -1 when it has none: unlit vertex types, or a page
	/// past the headers.
	/// </summary>
	public int LightmapPageOf( WorldMesh mesh )
	{
		if ( mesh is null || mesh.LightmapUv is null || !HasLightmapUv( mesh.VertexType ) )
			return -1;
		var sorts = MaterialSorts;
		if ( (uint)mesh.MaterialSortIndex >= (uint)sorts.Length )
			return -1;
		int page = sorts[mesh.MaterialSortIndex].LightmapIndex;
		return page >= 0 && page < LightmapHeaders.Length ? page : -1;
	}

	private WorldLight[] _worldLights;

	/// <summary>The world lights (lump 0x36); empty when the map has none.</summary>
	public WorldLight[] WorldLights => _worldLights ??= ReadWorldLights();

	private WorldLight[] ReadWorldLights()
	{
		if ( !TryGetLump( LumpWorldLights, out var d ) || d is null )
			return [];
		var lights = new WorldLight[d.Length / 112];
		for ( var i = 0; i < lights.Length; i++ )
		{
			var s = d.AsSpan( i * 112, 112 );
			lights[i] = new WorldLight( V3( s, 0 ), V3( s, 12 ), V3( s, 24 ), BinaryPrimitives.ReadInt32LittleEndian( s[52..] ),
				F( s, 60 ), F( s, 64 ), F( s, 68 ), F( s, 72 ), F( s, 80 ), F( s, 84 ), BinaryPrimitives.ReadInt32LittleEndian( s[88..] ) );
		}
		return lights;
	}

	/// <summary>The light probes (lump 0x65) as stored, <see cref="LightProbeSize"/> bytes each; empty when there are none.</summary>
	public byte[] ReadLightProbes() => TryGetLump( LumpLightProbes, out var d ) && d is not null ? d : [];

	/// <summary>
	/// The light probe sample points (lump 0x68, 20 bytes): a position and the probe (lump 0x65) lighting it. Probes with
	/// the same lighting are shared, so several points can name one probe.
	/// </summary>
	public (System.Numerics.Vector3 Position, int Probe)[] ReadLightProbeReferences()
	{
		if ( !TryGetLump( LumpLightProbeReferences, out var d ) || d is null )
			return [];
		var refs = new (System.Numerics.Vector3, int)[d.Length / 20];
		for ( var i = 0; i < refs.Length; i++ )
			refs[i] = (V3( d, i * 20 ), BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( i * 20 + 12 ) ));
		return refs;
	}
}
