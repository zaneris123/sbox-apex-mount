using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ApexMount.Formats;

/// <summary>Vertex/shader family of a material (header byte 0x9E). Names follow Respawn's four-letter codes.</summary>
public enum MaterialShaderType : byte
{
	/// <summary>Rigid, unpacked vertices (decals, rui, some weapons).</summary>
	RGDU = 0,
	/// <summary>Rigid, packed vertices. The name <c>dev/empty_model_rgdp</c> has this value.</summary>
	RGDP = 1,
	RGDC = 2,
	SKNU = 3,
	/// <summary>Skinned, packed vertices. Most character and weapon materials.</summary>
	SKNP = 4,
	SKNC = 5,
	WLDU = 6,
	WLDC = 7,
	/// <summary>Particle (unlit sprite).</summary>
	PTCU = 8,
	/// <summary>Particle (sprite, second kind).</summary>
	PTCS = 9,
	/// <summary>Seen on <c>code_private/depth_*</c> and hologram materials. Name unknown.</summary>
	Type10 = 10,
}

/// <summary>
/// What a material texture slot is used for. Slot meaning comes from the shader set: slot <c>i</c> is the texture
/// register <c>t[i]</c> (space 0) of the set's vertex and pixel shaders, and the shaders' DXIL reflection names it
/// (<c>albedoTexture</c>, <c>normalTexture</c>, ...). See <see cref="MaterialAsset.RoleFromBindingName"/>.
/// </summary>
public enum TextureRole
{
	Unknown,
	Albedo,
	Normal,
	Gloss,
	Specular,
	Emissive,
	AmbientOcclusion,
	Cavity,
	OpacityMultiply,
	EmissiveMultiply,
	AlbedoMultiply,
	Detail,
	DetailNormal,
	UvDistortion,
	UvDistortion2,
	ScatterThickness,
	TransmittanceTint,
	AnisoSpecDir,
	VertexDisplacement,
	ColorRamp,
	IridescenceRamp,
	LayerBlend,
	Refract,
	Albedo2,
	Normal2,
	Gloss2,
	Specular2,
	Emissive2,
	AmbientOcclusion2,
	Detail2,
	DetailNormal2,
	EmissiveMultiply2,
}

/// <summary>
/// A material snapshot's ("msnp" v1, 64 byte header) D3D11 state: a blend word per render target (eight at 0x00; bit 1
/// enables blending, bits 2-6 and 7-11 are the source and destination D3D11_BLEND values minus one), depth flags (u16 at
/// 0x24) and rasterizer flags (u16 at 0x26). The encoding is the one Titanfall 2 keeps in its material header, as read by
/// Facepunch's Titanfall 2 support (sbox-mounts, RespawnAssets.ApplyRenderState). Checked over the 2,151 colour materials
/// of mp_rr_freedm_skulltown.rpak and common_mp.rpak: blending is on for exactly the materials with flag 0x02, cull-none
/// for exactly those with flag 0x80, and raster bit 0x10 only on decals, posters and drips.
/// </summary>
public readonly record struct MaterialRenderState( uint Blend, ushort Depth, ushort Raster )
{
	const int One = 2;

	/// <summary>Blended over what's behind it.</summary>
	public bool Blends => (Blend & 2) != 0;

	/// <summary>Added to the frame (destination ONE): glows, godrays, effect cards. Other blends are premultiplied.</summary>
	public bool IsAdditive => Blends && ((Blend >> 7) & 31) + 1 == One;

	/// <summary>Drawn from both sides (cull none).</summary>
	public bool IsTwoSided => (Raster & 0b110) == 0b010;

	/// <summary>Depth-biased onto the surface it marks: decals, posters, painted lines.</summary>
	public bool IsDecal => (Raster & 0x10) != 0;
}

/// <summary>One of the five UV transforms in the uber constant buffer: uv' = (dot(uv, RotScaleX), dot(uv, RotScaleY)) + Translate.</summary>
public readonly record struct MaterialUvTransform( float RotScaleXx, float RotScaleXy, float RotScaleYx, float RotScaleYy, float TranslateX, float TranslateY )
{
	public bool IsIdentity => RotScaleXx == 1 && RotScaleXy == 0 && RotScaleYx == 0 && RotScaleYy == 1 && TranslateX == 0 && TranslateY == 0;
}

/// <summary>
/// What a blend material's second layer follows. Every blend material ("_bm") of mp_rr_freedm_skulltown.rpak and
/// common_mp.rpak uses one of these.
/// </summary>
public enum LayerBlendMode
{
	/// <summary>No second layer.</summary>
	None,
	/// <summary>The mesh's vertex alpha (terrain, stained metal and concrete).</summary>
	VertexAlpha,
	/// <summary>How far the surface faces up (sand and snow on rocks, trees and bones): c_zUpBlending*.</summary>
	ZUp,
	/// <summary>As <see cref="ZUp"/>, then again by the normal-mapped normal that gives.</summary>
	ZUpNormalMapped,
}

/// <summary>
/// What a material's shaders do with its uber constants (<see cref="MaterialAsset.ReadShaderUse"/>).
/// </summary>
/// <param name="AlbedoUv">Where the albedo is sampled, or null when the shader samples it at coordinates that aren't an
/// affine function of the mesh UV and time (world-projected, distorted, scaled by the model instance, rotating).</param>
/// <param name="AlphaEdgeFade">The pixel shader fades opacity by how edge-on the surface is seen (c_alphaEdgeFade*).</param>
/// <param name="AlphaDistanceFade">The pixel shader fades opacity by camera distance (c_alphaDistanceFade*).</param>
/// <param name="AlphaModulatesEmissive">The pixel shader reads c_useAlphaModulateEmissive and it's set: the emissive fades with
/// the opacity instead of being added at full strength.</param>
/// <param name="LayerBlend">How the pixel shader blends a second texture layer (albedo2Texture and the rest) over the first
/// with c_layerBlendRamp and layerBlendTexture.</param>
/// <param name="Albedo2Uv">Where the second layer is sampled, as <paramref name="AlbedoUv"/>.</param>
/// <param name="LayerBlendUv">Where the blend mask is sampled, as <paramref name="AlbedoUv"/>.</param>
public readonly record struct MaterialShaderUse( TextureUvMapping? AlbedoUv, bool AlphaEdgeFade, bool AlphaDistanceFade, bool AlphaModulatesEmissive,
	LayerBlendMode LayerBlend = LayerBlendMode.None, TextureUvMapping? Albedo2Uv = null, TextureUvMapping? LayerBlendUv = null );

/// <summary>
/// A matl asset (version 23, header size 0xC8).
/// <para>
/// Header layout. Confidence: H = checked on all 24,437 materials in common.rpak (field meaning, value types or
/// asset types of GUIDs), M = consistent with the data and with Respawn names, L = guess.
/// <code>
/// 0x00 u64     unknown, nonzero, 8,315 distinct values (L: hash)
/// 0x08 u64     msnp (material snapshot) GUID, always resolves to a msnp asset (H)
/// 0x10 u64     GUID of this material (H)
/// 0x18 ptr     name, e.g. "models/props/lifeline_needle/lifeline_needle_colpass" (H)
/// 0x20 ptr     surface property name, e.g. "flesh", "metal", "default" (H)
/// 0x28 ptr     second surface property name, null except on 42 materials (M)
/// 0x30 u64     depth shadow material GUID (H: matl, or a GUID in another pak; 0 on depth materials)
/// 0x38 u64     depth prepass material GUID (H, as above)
/// 0x40 u64     depth VSM material GUID (H, as above)
/// 0x48 u64     depth tight-shadow material GUID (H, as above)
/// 0x50 u64     colpass material GUID (H: always a matl)
/// 0x58 u64     shader set (shds) GUID (H: always a shds)
/// 0x60 ptr     texture GUID array, one u64 per slot (H)
/// 0x68 ptr     streaming texture handle array, same count, zero in the file except 48 entries (H); it directly
///              follows the texture array, so count = (ptr68 - ptr60) / 8 (H, checked on all materials)
/// 0x70 u16     0 (L: streaming texture count)
/// 0x72 u16     width  (M: power of two or 0)
/// 0x74 u16     height (M)
/// 0x76 u16     0
/// 0x78 u8[4]   sampler indices (M: 00 03 1D 00 on colpass materials)
/// 0x7C u32     0
/// 0x80 u32     unknown hash-like value, constant per shader family (L)
/// 0x84 u32     flags (L)
/// 0x88 u64     flags2 (L)
/// 0x90 u8[14]  render state bytes (L: blend / depth / rasterizer state)
/// 0x9E u8      shader type, <see cref="MaterialShaderType"/> (M: rgdp name and particle/skinned split match)
/// 0x9F u8      unknown (4 on particles)
/// 0xA0 u8[8]   render state bytes (L)
/// 0xA8 u64     texture animation (txan) GUID or 0 (H)
/// 0xB0 u64     unknown, mostly 0
/// 0xB8 ptr     sprite card data pointer, set on the 955 particle materials that have no CPU data (M)
/// 0xC0 u8[8]   unknown floats, mostly 0
/// </code>
/// CPU data (the asset's Data pointer, absent on particle materials): <c>ptr</c> to the constant buffer (points to
/// Data + 0x10), <c>u32</c> size, <c>u32</c> version (0..4). Size is 592 (<c>CBufUberStaticSingular</c>, layout taken
/// from shader reflection and identical in every shader checked), 192 (<c>CBufRefractStatic</c>) or 0.
/// </para>
/// <para>
/// Texture slots: slot <c>i</c> is texture register <c>t[i]</c> in space 0 of the shader set's shaders. The usual
/// order for lit model materials is albedo, normal, gloss, spec, emissive, ao, cavity, but sets leave out slots and
/// add others, so call <see cref="ResolveSlots"/> (shader reflection, then the txtr usage byte) rather than use fixed
/// indices.
/// </para>
/// </summary>
public sealed class MaterialAsset
{
	public const int SupportedVersion = 23;
	public const int SupportedHeaderSize = 0xC8;
	public const int UberStaticBufferSize = 592;

	public RPak.Asset Asset { get; }
	public ulong Guid { get; }
	public string Name { get; }
	public string SurfaceProp { get; }
	public string SurfaceProp2 { get; }
	/// <summary>Unknown u64 at 0x00 (low confidence: a hash).</summary>
	public ulong Unknown00 { get; }
	/// <summary>Material snapshot (msnp) GUID at 0x08.</summary>
	public ulong SnapshotGuid { get; }
	public ulong DepthShadowGuid { get; }
	public ulong DepthPrepassGuid { get; }
	public ulong DepthVsmGuid { get; }
	public ulong DepthShadowTightGuid { get; }
	public ulong ColpassGuid { get; }
	public ulong ShaderSetGuid { get; }
	/// <summary>Texture GUID per slot (0 for an empty slot). May point into other paks.</summary>
	public ulong[] TextureGuids { get; }
	/// <summary>Streaming texture handle per slot; nearly always 0 in the file.</summary>
	public ulong[] StreamingTextureGuids { get; }
	public int Width { get; }
	public int Height { get; }
	public byte[] Samplers { get; }
	public uint Unknown80 { get; }
	public uint Flags { get; }

	/// <summary>
	/// An unlit effect: light shafts, glows, particles, holograms, refraction, weapon screens. Bits 0x02 and 0x04 of the
	/// top byte of <see cref="Flags"/> are clear on these and set on every lit surface (0x56, 0x46, 0x72 tops; effects are
	/// 0x10, 0x80, 0x40, 0x00), checked over common.rpak's 14,000 colour materials.
	/// </summary>
	public bool IsUnlitEffect => IsUnlit( Flags );

	static bool IsUnlit( uint flags ) => ((flags >> 24) & 0x06) == 0;

	/// <summary><see cref="IsUnlitEffect"/> without reading the rest of the material.</summary>
	public static bool ReadIsUnlitEffect( RPak pak, RPak.Asset asset ) =>
		IsUnlit( BinaryPrimitives.ReadUInt32LittleEndian( pak.Read( asset.Header with { Offset = asset.Header.Offset + 0x84 }, 4 ) ) );

	/// <summary>
	/// Alpha tested (cut out): bit 0x10 of <see cref="Flags"/>. Set on exactly the materials with an alpha-test cutoff
	/// (295 of 295 on mp_rr_freedm_skulltown.rpak's 907 colour materials, and on none without one).
	/// </summary>
	public bool IsAlphaTested => (Flags & 0x10) != 0;

	/// <summary>
	/// Blended over what's behind it: bit 0x02 of <see cref="Flags"/>. Set on glass (door, vehicle and lamp glass, world
	/// windows), water, fog volumes and decals; clear on every opaque surface (0x20 is the usual low byte).
	/// </summary>
	public bool IsTranslucent => (Flags & 0x02) != 0;

	/// <summary>
	/// Drawn from both sides: bit 0x80 of <see cref="Flags"/>. Set on "_twosided" materials, tarps, fabric canopies,
	/// banners, foliage, nets and fiberglass panels.
	/// </summary>
	public bool IsTwoSided => (Flags & 0x80) != 0;

	/// <summary>
	/// The material's draw state, from its snapshot asset (<see cref="SnapshotGuid"/>, "msnp" v1), or null when the
	/// snapshot can't be found.
	/// </summary>
	public MaterialRenderState? ReadRenderState( Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( SnapshotGuid == 0 || lookup( SnapshotGuid ) is not { } s || s.Asset.TypeName != "msnp" || s.Asset.HeaderSize < 0x28 )
			return null;
		var h = s.Pak.Read( s.Asset.Header, 0x28 );
		return new MaterialRenderState( BinaryPrimitives.ReadUInt32LittleEndian( h ), BinaryPrimitives.ReadUInt16LittleEndian( h.AsSpan( 0x24 ) ),
			BinaryPrimitives.ReadUInt16LittleEndian( h.AsSpan( 0x26 ) ) );
	}
	public ulong Flags2 { get; }
	public MaterialShaderType ShaderType { get; }
	public ulong TextureAnimationGuid { get; }
	public bool HasSpriteCardData { get; }
	/// <summary>The whole 0xC8 byte header.</summary>
	public byte[] RawHeader { get; }

	/// <summary>CPU data version (u32 at Data + 0xC); -1 if there is no CPU data.</summary>
	public int CpuDataVersion { get; } = -1;
	/// <summary>Raw constant buffer bytes (592 for the uber buffer), empty if none.</summary>
	public byte[] ConstantBuffer { get; } = Array.Empty<byte>();
	public bool HasUberBuffer => ConstantBuffer.Length == UberStaticBufferSize;

	/// <summary>Shader binding name per slot (e.g. "albedoTexture"); null until a resolve call fills it.</summary>
	public string[] SlotNames { get; private set; }
	/// <summary>Role per slot; filled by <see cref="ResolveSlotNames"/> or <see cref="ResolveSlotsFromUsage"/>,
	/// otherwise the low confidence <see cref="DefaultSlotRole"/> order.</summary>
	public TextureRole[] SlotRoles { get; private set; }

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == "matl" && asset.Version == SupportedVersion && asset.HeaderSize == SupportedHeaderSize;

	public static MaterialAsset Read( RPak pak, RPak.Asset asset ) => new( pak, asset );

	MaterialAsset( RPak pak, RPak.Asset asset )
	{
		if ( !CanRead( asset ) )
			throw new InvalidDataException( $"matl {asset.Guid:X16}: unsupported version {asset.Version} / header size {asset.HeaderSize}." );

		Asset = asset;
		var h = pak.Read( asset.Header, asset.HeaderSize );
		RawHeader = h;
		var s = h.AsSpan();
		ulong U64( int o ) => BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( o ) );
		RPak.PagePtr Ptr( int o ) => new( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o + 4 ) ) );
		string Str( int o )
		{
			var p = Ptr( o );
			return p.Index == 0 && p.Offset == 0 ? null : pak.ReadString( p );
		}

		Unknown00 = U64( 0x00 );
		SnapshotGuid = U64( 0x08 );
		Guid = U64( 0x10 );
		Name = Str( 0x18 );
		SurfaceProp = Str( 0x20 );
		SurfaceProp2 = Str( 0x28 );
		DepthShadowGuid = U64( 0x30 );
		DepthPrepassGuid = U64( 0x38 );
		DepthVsmGuid = U64( 0x40 );
		DepthShadowTightGuid = U64( 0x48 );
		ColpassGuid = U64( 0x50 );
		ShaderSetGuid = U64( 0x58 );

		var textures = Ptr( 0x60 );
		var streaming = Ptr( 0x68 );
		var count = 0;
		if ( textures.Index == streaming.Index && textures.Index >= 0 && streaming.Offset > textures.Offset )
			count = ( streaming.Offset - textures.Offset ) / 8;
		TextureGuids = ReadGuids( pak, textures, count );
		StreamingTextureGuids = ReadGuids( pak, streaming, count );

		Width = BinaryPrimitives.ReadUInt16LittleEndian( s[0x72..] );
		Height = BinaryPrimitives.ReadUInt16LittleEndian( s[0x74..] );
		Samplers = s.Slice( 0x78, 4 ).ToArray();
		Unknown80 = BinaryPrimitives.ReadUInt32LittleEndian( s[0x80..] );
		Flags = BinaryPrimitives.ReadUInt32LittleEndian( s[0x84..] );
		Flags2 = U64( 0x88 );
		ShaderType = (MaterialShaderType)h[0x9E];
		TextureAnimationGuid = U64( 0xA8 );
		HasSpriteCardData = U64( 0xB8 ) != 0;

		if ( asset.Data.IsValid && asset.Data.Index < pak.PageCount && asset.Data.Offset + 16 <= pak.PageSize( asset.Data.Index ) )
		{
			var d = pak.Read( asset.Data, 16 ).AsSpan();
			var cb = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( d ), BinaryPrimitives.ReadInt32LittleEndian( d[4..] ) );
			var size = BinaryPrimitives.ReadInt32LittleEndian( d[8..] );
			CpuDataVersion = BinaryPrimitives.ReadInt32LittleEndian( d[12..] );
			if ( size > 0 && size <= 0x10000 && cb.IsValid && cb.Index < pak.PageCount && cb.Offset + size <= pak.PageSize( cb.Index ) )
				ConstantBuffer = pak.Read( cb, size );
		}

		SlotRoles = new TextureRole[count];
		for ( var i = 0; i < count; i++ )
			SlotRoles[i] = DefaultSlotRole( i );
	}

	static ulong[] ReadGuids( RPak pak, RPak.PagePtr pointer, int count )
	{
		var result = new ulong[count];
		if ( count == 0 )
			return result;
		var bytes = pak.Read( pointer, count * 8 );
		for ( var i = 0; i < count; i++ )
			result[i] = BinaryPrimitives.ReadUInt64LittleEndian( bytes.AsSpan( i * 8 ) );
		return result;
	}

	// ---- texture roles -------------------------------------------------------------------------------------------

	/// <summary>Slot of the first texture with this role, or -1.</summary>
	public int GetSlot( TextureRole role ) => Array.IndexOf( SlotRoles, role );

	/// <summary>Texture GUID for a role, or 0.</summary>
	public ulong GetTexture( TextureRole role )
	{
		var slot = GetSlot( role );
		return slot < 0 ? 0 : TextureGuids[slot];
	}

	/// <summary>Albedo/diffuse colour (sRGB, BC1/BC7). High confidence once slots are resolved: binding
	/// <c>albedoTexture</c>; 99.6% of them have txtr usage 4 or 45. Visually confirmed.</summary>
	public ulong AlbedoGuid => GetTexture( TextureRole.Albedo );
	/// <summary>Tangent space normal map, BC5 (RG, Z reconstructed). High confidence: <c>normalTexture</c>, usage 12. Visually confirmed.</summary>
	public ulong NormalGuid => GetTexture( TextureRole.Normal );
	/// <summary>Gloss (inverse roughness, white = smooth), BC4. High confidence: <c>glossTexture</c>, usage 17. Visually confirmed.</summary>
	public ulong GlossGuid => GetTexture( TextureRole.Gloss );
	/// <summary>Alias of <see cref="GlossGuid"/>; roughness = 1 - gloss.</summary>
	public ulong RoughnessOrGlossGuid => GlossGuid;
	/// <summary>Specular colour (sRGB BC1; metals carry their colour here, dielectrics are dark grey). High confidence:
	/// <c>specTexture</c>, usage 13. Visually confirmed.</summary>
	public ulong SpecularGuid => GetTexture( TextureRole.Specular );
	/// <summary>Emissive colour (sRGB BC1, BC7). High confidence: <c>emissiveTexture</c>, usage 19 or 23. Mostly black. Visually confirmed.</summary>
	public ulong EmissiveGuid => GetTexture( TextureRole.Emissive );
	/// <summary>Ambient occlusion, BC4. High confidence: <c>aoTexture</c>, usage 25. Visually confirmed.</summary>
	public ulong AmbientOcclusionGuid => GetTexture( TextureRole.AmbientOcclusion );
	/// <summary>Cavity, BC4. High confidence: <c>cavityTexture</c>, usage 26. Visually confirmed.</summary>
	public ulong CavityGuid => GetTexture( TextureRole.Cavity );
	/// <summary>Opacity/alpha mask, BC4 (mostly). High confidence on the name (<c>opacityMultiplyTexture</c>, usage 5);
	/// visually an alpha mask on an fx material.</summary>
	public ulong OpacityGuid => GetTexture( TextureRole.OpacityMultiply );
	/// <summary>Detail texture (<c>detailTexture</c>, usage 6, BC1). Medium confidence on how it is blended.</summary>
	public ulong DetailGuid => GetTexture( TextureRole.Detail );
	/// <summary>Subsurface scatter thickness (<c>scatterThicknessTexture</c>, usage 28/30/31). Used on character heads.</summary>
	public ulong ScatterThicknessGuid => GetTexture( TextureRole.ScatterThickness );

	/// <summary>
	/// Slot role when nothing better is known: the usual lit model order albedo, normal, gloss, spec, emissive, ao,
	/// cavity. Low confidence: right for about 2/3 of materials with textures; sets without emissive shift ao and cavity
	/// down a slot, and fx/particle sets differ completely.
	/// </summary>
	public static TextureRole DefaultSlotRole( int slot ) => slot switch
	{
		0 => TextureRole.Albedo,
		1 => TextureRole.Normal,
		2 => TextureRole.Gloss,
		3 => TextureRole.Specular,
		4 => TextureRole.Emissive,
		5 => TextureRole.AmbientOcclusion,
		6 => TextureRole.Cavity,
		_ => TextureRole.Unknown,
	};

	/// <summary>Role for a shader resource binding name, as found in the shaders' DXIL reflection.</summary>
	public static TextureRole RoleFromBindingName( string name ) => name switch
	{
		"albedoTexture" => TextureRole.Albedo,
		"normalTexture" => TextureRole.Normal,
		"glossTexture" => TextureRole.Gloss,
		"specTexture" => TextureRole.Specular,
		"emissiveTexture" => TextureRole.Emissive,
		"aoTexture" => TextureRole.AmbientOcclusion,
		"cavityTexture" => TextureRole.Cavity,
		"opacityMultiplyTexture" => TextureRole.OpacityMultiply,
		"emissiveMultiplyTexture" => TextureRole.EmissiveMultiply,
		"albedoMultiplyTexture" => TextureRole.AlbedoMultiply,
		"detailTexture" => TextureRole.Detail,
		"detailNormalTexture" => TextureRole.DetailNormal,
		"uvDistortionTexture" => TextureRole.UvDistortion,
		"uvDistortion2Texture" => TextureRole.UvDistortion2,
		"scatterThicknessTexture" => TextureRole.ScatterThickness,
		"transmittanceTintTexture" => TextureRole.TransmittanceTint,
		"anisoSpecDirTexture" => TextureRole.AnisoSpecDir,
		"vertexDisplacementTexture" => TextureRole.VertexDisplacement,
		"colorRampTexture" => TextureRole.ColorRamp,
		"iridescenceRampTexture" => TextureRole.IridescenceRamp,
		"layerBlendTexture" => TextureRole.LayerBlend,
		"refractTexture" => TextureRole.Refract,
		"albedo2Texture" => TextureRole.Albedo2,
		"normal2Texture" => TextureRole.Normal2,
		"gloss2Texture" => TextureRole.Gloss2,
		"spec2Texture" => TextureRole.Specular2,
		"emissive2Texture" => TextureRole.Emissive2,
		"ao2Texture" => TextureRole.AmbientOcclusion2,
		"detail2Texture" => TextureRole.Detail2,
		"detailNormal2Texture" => TextureRole.DetailNormal2,
		"emissiveMultiply2Texture" => TextureRole.EmissiveMultiply2,
		_ => TextureRole.Unknown,
	};

	/// <summary>
	/// Most likely role for a txtr usage byte (<see cref="TextureAsset.UsageType"/>, header 0x1D). From 87,690 slot
	/// references in common.rpak compared against shader binding names. Ambiguous usages map to the main use:
	/// 12 is normal 79% (else uv distortion), 19 is emissive 69% (else emissive multiply), 45 is a generic colour
	/// texture (albedo 88% on fx/particles).
	/// </summary>
	public static TextureRole RoleFromUsageType( int usage ) => usage switch
	{
		4 => TextureRole.Albedo,
		45 => TextureRole.Albedo,
		12 => TextureRole.Normal,
		17 => TextureRole.Gloss,
		13 => TextureRole.Specular,
		19 or 23 => TextureRole.Emissive,
		25 => TextureRole.AmbientOcclusion,
		26 => TextureRole.Cavity,
		5 or 8 or 10 or 39 => TextureRole.OpacityMultiply,
		22 or 24 => TextureRole.EmissiveMultiply,
		6 => TextureRole.Detail,
		14 or 15 or 16 => TextureRole.AnisoSpecDir,
		27 => TextureRole.TransmittanceTint,
		28 or 30 or 31 => TextureRole.ScatterThickness,
		34 => TextureRole.AlbedoMultiply,
		37 => TextureRole.LayerBlend,
		_ => TextureRole.Unknown,
	};

	/// <summary>
	/// Sets <see cref="SlotRoles"/> from each texture's usage byte. <paramref name="usageOf"/> returns the usage for a
	/// texture GUID or -1 if the texture can't be found. Medium confidence (see <see cref="RoleFromUsageType"/>).
	/// </summary>
	public void ResolveSlotsFromUsage( Func<ulong, int> usageOf )
	{
		for ( var i = 0; i < TextureGuids.Length; i++ )
		{
			var usage = TextureGuids[i] == 0 ? -1 : usageOf( TextureGuids[i] );
			SlotRoles[i] = usage < 0 ? TextureRole.Unknown : RoleFromUsageType( usage );
		}
	}

	/// <summary>
	/// Sets <see cref="SlotNames"/> and <see cref="SlotRoles"/> from the shader set's DXIL reflection (high confidence).
	/// <paramref name="lookup"/> finds an asset by GUID in any loaded pak. Returns false (and changes nothing) if the
	/// shader set or its shaders can't be found or carry no reflection.
	/// </summary>
	public bool ResolveSlotNames( Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		var names = ShaderSetReflection.GetTextureSlotNames( ShaderSetGuid, lookup );
		if ( names == null )
			return false;
		var slots = new string[TextureGuids.Length];
		for ( var i = 0; i < slots.Length; i++ )
		{
			slots[i] = names.TryGetValue( i, out var n ) ? n : null;
			SlotRoles[i] = slots[i] == null ? TextureRole.Unknown : RoleFromBindingName( slots[i] );
		}
		SlotNames = slots;
		return true;
	}

	/// <summary>
	/// Best effort slot roles: shader reflection (<see cref="ResolveSlotNames"/>) where the set's shaders can be found,
	/// then the texture usage byte for slots still unnamed, then <see cref="DefaultSlotRole"/>. Returns true if
	/// reflection was used. On common.rpak reflection works for every material once the three paks are indexed.
	/// </summary>
	public bool ResolveSlots( Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		var reflected = ResolveSlotNames( lookup );
		for ( var i = 0; i < TextureGuids.Length; i++ )
		{
			if ( SlotNames?[i] != null )
				continue;
			var role = TextureRole.Unknown;
			if ( TextureGuids[i] != 0 && lookup( TextureGuids[i] ) is { } t && TextureAsset.CanRead( t.Asset ) )
			{
				try { role = RoleFromUsageType( TextureAsset.Read( t.Pak, t.Asset ).UsageType ); }
				catch ( InvalidDataException ) { }
			}
			SlotRoles[i] = role != TextureRole.Unknown ? role : DefaultSlotRole( i );
		}
		return reflected;
	}

	// ---- uber constant buffer (CBufUberStaticSingular, 592 bytes) -------------------------------------------------
	// Offsets come from the DXIL type annotations of the shaders, which give the same layout in every shader checked.

	float F( int offset ) => HasUberBuffer ? BinaryPrimitives.ReadSingleLittleEndian( ConstantBuffer.AsSpan( offset ) ) : 0f;

	/// <summary>
	/// c_uv1..c_uv5 (index 0..4) at 0x00 + 24 * index, as stored. Identity when there is no uber buffer. Which textures a
	/// transform moves, and how its six floats are used, depends on the shader variant: on Skull Town most materials
	/// with a non-identity c_uv1 use it for their detail textures only, some static variants apply it as
	/// <c>(dot(uv + T, X), dot(uv + T, Y))</c>, and animated ones read X as (angle, u scale), Y as (half-float pivot,
	/// v scale) and T as a scroll rate. <see cref="ReadShaderUse"/> reads where the shader actually samples the albedo.
	/// </summary>
	public MaterialUvTransform GetUvTransform( int index )
	{
		if ( !HasUberBuffer || index < 0 || index > 4 )
			return new MaterialUvTransform( 1, 0, 0, 1, 0, 0 );
		var o = index * 24;
		return new MaterialUvTransform( F( o ), F( o + 4 ), F( o + 8 ), F( o + 12 ), F( o + 16 ), F( o + 20 ) );
	}

	/// <summary>c_opacity (0x90).</summary>
	public float Opacity => HasUberBuffer ? F( 0x90 ) : 1f;
	/// <summary>c_alphaTestReference (0xBC).</summary>
	public float AlphaTestReference => F( 0xBC );
	/// <summary>c_alphaEdgeFadeExponent, c_alphaEdgeFadeInner, c_alphaEdgeFadeOuter (0x98, 0x9C, 0xA0).</summary>
	public (float Exponent, float Inner, float Outer) AlphaEdgeFade => (F( 0x98 ), F( 0x9C ), F( 0xA0 ));
	/// <summary>c_useAlphaModulateEmissive (0xA4): nonzero when the emissive fades with the opacity.</summary>
	public float UseAlphaModulateEmissive => F( 0xA4 );
	/// <summary>c_alphaDistanceFadeScale, c_alphaDistanceFadeBias (0xB4, 0xB8): opacity *= saturate(distance * scale + bias).</summary>
	public (float Scale, float Bias) AlphaDistanceFade => (F( 0xB4 ), F( 0xB8 ));
	/// <summary>c_layerBlendRamp (0x8C).</summary>
	public float LayerBlendRamp => F( 0x8C );
	internal const int ZUpBlendMinOffset = 0x15C;
	/// <summary>
	/// c_zUpBlendingMax, c_zUpBlendingMin (0x158, 0x15C) and x of c_zUpBlendingVertexAlphaAndL0_albedoTint (0x160): a z-up
	/// blend's strength is saturate((normal.z - min) / (max - min)) * scale. The names of the first two are guesses.
	/// </summary>
	public (float Max, float Min, float Scale) ZUpBlend => (F( 0x158 ), F( ZUpBlendMinOffset ), F( 0x160 ));
	/// <summary>Linear albedo tint, yzw of c_zUpBlendingVertexAlphaAndL0_albedoTint (0x164). (1,1,1) by default.</summary>
	public (float R, float G, float B) AlbedoTint => HasUberBuffer ? (F( 0x164 ), F( 0x168 ), F( 0x16C )) : (1f, 1f, 1f);
	/// <summary>Emissive tint, yzw of c_depthBlendScalarAndL0_emissiveTint (0x174). Often 0 or HDR (> 1).</summary>
	public (float R, float G, float B) EmissiveTint => HasUberBuffer ? (F( 0x174 ), F( 0x178 ), F( 0x17C )) : (0f, 0f, 0f);
	/// <summary>c_uberFeatureFlags (0x180, u32).</summary>
	public uint UberFeatureFlags => HasUberBuffer ? BinaryPrimitives.ReadUInt32LittleEndian( ConstantBuffer.AsSpan( 0x180 ) ) : 0;
	/// <summary>c_L0_perfSpecColor (0x184), the constant spec colour used when there is no spec texture (0.038 default).</summary>
	public (float R, float G, float B) PerfSpecColor => (F( 0x184 ), F( 0x188 ), F( 0x18C ));
	/// <summary>x of c_L0_perfGlossAndL1_albedoTint (0x190), the constant gloss used when there is no gloss texture.</summary>
	public float PerfGloss => F( 0x190 );
	/// <summary>The second layer's linear albedo tint, yzw of c_L0_perfGlossAndL1_albedoTint (0x194). (1,1,1) by default.</summary>
	public (float R, float G, float B) AlbedoTint2 => HasUberBuffer ? (F( 0x194 ), F( 0x198 ), F( 0x19C )) : (1f, 1f, 1f);

	/// <summary>
	/// What the material's shader set does with its uber constants, read from the shaders' code (see
	/// <see cref="DxilShader"/>), as Facepunch's Titanfall 2 support reads it from Respawn's shader set names (Apex's sets
	/// are unnamed): where the pixel shader samples the albedo, and whether it reads the alpha edge fade, the alpha
	/// distance fade and c_useAlphaModulateEmissive. Default (nothing known) without an uber buffer or readable shaders.
	/// </summary>
	public MaterialShaderUse ReadShaderUse( Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( !HasUberBuffer )
			return default;
		var (vertex, pixel) = ShaderSetReflection.GetShaders( ShaderSetGuid, lookup );
		if ( pixel == null )
			return default;
		TextureUvMapping? Uv( TextureRole role ) => GetSlot( role ) is var slot && slot >= 0 ? ShaderUvEvaluator.Mapping( vertex, pixel, slot, ConstantBuffer ) : null;
		var reads = pixel.UberOffsetsRead;
		// Blend layers: the shader reads the ramp and samples a second albedo (the "_bm" blend materials)
		var layerBlend = !reads.Contains( 0x8C ) || GetSlot( TextureRole.Albedo2 ) is not (>= 0 and var albedo2) || !pixel.Samples.ContainsKey( albedo2 )
			? LayerBlendMode.None
			: !reads.Contains( ZUpBlendMinOffset ) ? LayerBlendMode.VertexAlpha
			: pixel.ZUpBlendUsesNormalMap ? LayerBlendMode.ZUpNormalMapped : LayerBlendMode.ZUp;
		var layered = layerBlend != LayerBlendMode.None;
		return new MaterialShaderUse(
			Uv( TextureRole.Albedo ),
			reads.Contains( 0x98 ) && reads.Contains( 0x9C ) && reads.Contains( 0xA0 ),
			reads.Contains( 0xB4 ) && reads.Contains( 0xB8 ),
			reads.Contains( 0xA4 ) && UseAlphaModulateEmissive != 0,
			layerBlend,
			layered ? Uv( TextureRole.Albedo2 ) : null,
			layered ? Uv( TextureRole.LayerBlend ) : null );
	}

	public override string ToString() =>
		$"matl {Guid:X16} '{Name}' sp={SurfaceProp} shds={ShaderSetGuid:X16} {ShaderType} textures={TextureGuids.Length} cb={ConstantBuffer.Length}";
}

/// <summary>
/// Texture binding names of a shader set (shds v15), read from the DXIL reflection (STAT part) of its shaders.
/// <para>
/// shds header: 0x10 u16 texture input count, 0x12 u16 (same in practice), 0x40 vertex shader GUID, 0x48 pixel shader
/// GUID. shdr CPU data starts with a pointer to the shader bytecode and its size; the bytecode is a DXBC container
/// (SFI0, ISG1, OSG1, PSV0, STAT, HASH, DXIL). The DXIL part is stripped, but STAT is a full LLVM bitcode module whose
/// <c>!dx.resources</c> metadata lists every SRV with its name, register space and register.
/// </para>
/// </summary>
public static class ShaderSetReflection
{
	static readonly Dictionary<ulong, Dictionary<int, string>> Cache = new();

	/// <summary>Forgets every shader read, when the mount shuts down.</summary>
	public static void ReleaseCaches()
	{
		lock ( Cache )
			Cache.Clear();
		lock ( Shaders )
			Shaders.Clear();
	}

	/// <summary>Texture register (space 0) to binding name for both shaders of a set, or null.</summary>
	public static Dictionary<int, string> GetTextureSlotNames( ulong shaderSetGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		lock ( Cache )
		{
			if ( Cache.TryGetValue( shaderSetGuid, out var cached ) )
				return cached;
		}

		Dictionary<int, string> result = null;
		try
		{
			var set = lookup( shaderSetGuid );
			if ( set is { } s && s.Asset.TypeName == "shds" && s.Asset.HeaderSize >= 0x50 )
			{
				var h = s.Pak.Read( s.Asset.Header, s.Asset.HeaderSize );
				foreach ( var offset in new[] { 0x48, 0x40 } )
				{
					var names = ReadShaderTextureNames( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( offset ) ), lookup );
					if ( names == null )
						continue;
					result ??= new Dictionary<int, string>();
					foreach ( var (slot, name) in names )
						result.TryAdd( slot, name );
				}
			}
		}
		catch ( InvalidDataException )
		{
			result = null;
		}

		// Nothing found may only mean that its pak isn't open yet, so that isn't remembered.
		if ( result is not null )
			lock ( Cache )
				Cache[shaderSetGuid] = result;
		return result;
	}

	/// <summary>Space 0 SRV register to name for one shdr asset, or null if it can't be read.</summary>
	public static Dictionary<int, string> ReadShaderTextureNames( ulong shaderGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		var bytecode = ReadShaderBytecode( shaderGuid, lookup );
		var stat = bytecode == null ? null : FindDxbcPart( bytecode, "STAT" );
		return stat == null ? null : DxilReflection.ReadSrvNames( stat );
	}

	/// <summary>A shdr asset's bytecode (a DXBC container), or null if it can't be found or read.</summary>
	public static byte[] ReadShaderBytecode( ulong shaderGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( shaderGuid == 0 || lookup( shaderGuid ) is not { } r || r.Asset.TypeName != "shdr" || !r.Asset.Data.IsValid )
			return null;
		var pak = r.Pak;
		if ( r.Asset.Data.Index >= pak.PageCount || r.Asset.Data.Offset + 12 > pak.PageSize( r.Asset.Data.Index ) )
			return null;
		var d = pak.Read( r.Asset.Data, 12 );
		var code = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( d ), BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( 4 ) ) );
		var size = BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( 8 ) );
		if ( !code.IsValid || code.Index >= pak.PageCount || size < 32 || code.Offset + (long)size > pak.PageSize( code.Index ) )
			return null;
		return pak.Read( code, size );
	}

	static readonly Dictionary<ulong, DxilShader> Shaders = new();

	/// <summary>
	/// A shader set's vertex and pixel shader read for their code (<see cref="DxilShader"/>); either is null when it can't
	/// be found or read. Cached per shader once found.
	/// </summary>
	public static (DxilShader Vertex, DxilShader Pixel) GetShaders( ulong shaderSetGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( lookup( shaderSetGuid ) is not { } s || s.Asset.TypeName != "shds" || s.Asset.HeaderSize < 0x50 )
			return (null, null);
		var h = s.Pak.Read( s.Asset.Header, 0x50 );
		return (GetShader( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x40 ) ), lookup ),
			GetShader( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x48 ) ), lookup ));
	}

	static DxilShader GetShader( ulong guid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		lock ( Shaders )
		{
			if ( Shaders.TryGetValue( guid, out var cached ) )
				return cached;
		}
		// A shader that isn't found yet (its pak not opened) isn't cached, so it's found once its pak is.
		var bytecode = ReadShaderBytecode( guid, lookup );
		if ( bytecode == null )
			return null;
		var shader = DxilShader.Read( bytecode );
		lock ( Shaders )
			Shaders[guid] = shader;
		return shader;
	}

	/// <summary>Finds a part of a DXBC container and returns its payload, or null.</summary>
	public static byte[] FindDxbcPart( byte[] container, string fourCC )
	{
		var start = container.AsSpan().IndexOf( "DXBC"u8 );
		if ( start < 0 || start + 32 > container.Length )
			return null;
		var count = BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( start + 28 ) );
		for ( var i = 0; i < count && start + 32 + i * 4 + 4 <= container.Length; i++ )
		{
			var at = start + BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( start + 32 + i * 4 ) );
			if ( at < 0 || at + 8 > container.Length )
				return null;
			var length = BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( at + 4 ) );
			if ( Encoding.ASCII.GetString( container, at, 4 ) == fourCC && at + 8 + (long)length <= container.Length )
				return container.AsSpan( at + 8, length ).ToArray();
		}
		return null;
	}
}

/// <summary>
/// Minimal LLVM 3.7 bitcode reader for DXIL program parts (DXIL/STAT). Reads only what is needed for
/// <c>!dx.resources</c>: module level globals and constants (for metadata integer values) and module metadata.
/// </summary>
public static class DxilReflection
{
	/// <summary>Space 0 SRV register to name from a DXIL program part payload, or null.</summary>
	public static Dictionary<int, string> ReadSrvNames( byte[] programPart )
	{
		// Program header: u32 version, u32 size in dwords, "DXIL", u32 dxil version, u32 bitcode offset, u32 bitcode size.
		if ( programPart.Length < 24 || Encoding.ASCII.GetString( programPart, 8, 4 ) != "DXIL" )
			return null;
		var offset = 8 + BinaryPrimitives.ReadInt32LittleEndian( programPart.AsSpan( 16 ) );
		var size = BinaryPrimitives.ReadInt32LittleEndian( programPart.AsSpan( 20 ) );
		if ( offset < 0 || offset + (long)size > programPart.Length )
			return null;
		var module = new BitcodeModule( programPart.AsSpan( offset, size ).ToArray() );
		module.Parse();
		return module.SrvNames();
	}

	sealed class BitcodeModule
	{
		readonly byte[] _b;
		long _pos;
		readonly Dictionary<int, List<Op[]>> _blockInfo = new();

		// Module values: globals/functions/aliases then module level constants. Value is the integer or null.
		readonly List<long?> _values = new();
		// Metadata: string, value index, or node operand list (operands are id + 1, 0 = null).
		readonly List<object> _md = new();
		readonly Dictionary<string, int[]> _named = new();

		readonly record struct Op( int Kind, long Value ); // Kind: 0 literal, 1 fixed, 2 vbr, 3 array, 4 char6, 5 blob
		const string Char6 = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._";

		public BitcodeModule( byte[] bytes ) => _b = bytes;

		ulong Fixed( int n )
		{
			ulong v = 0;
			for ( var i = 0; i < n; i++, _pos++ )
			{
				var byteIndex = (int)( _pos >> 3 );
				if ( byteIndex >= _b.Length )
					throw new InvalidDataException( "bitcode: read past end" );
				v |= (ulong)( ( _b[byteIndex] >> (int)( _pos & 7 ) ) & 1 ) << i;
			}
			return v;
		}

		ulong Vbr( int n )
		{
			ulong v = 0;
			var shift = 0;
			while ( true )
			{
				var x = Fixed( n );
				v |= ( x & ( ( 1UL << ( n - 1 ) ) - 1 ) ) << shift;
				if ( ( x >> ( n - 1 ) ) == 0 )
					return v;
				shift += n - 1;
				if ( shift > 63 )
					throw new InvalidDataException( "bitcode: bad vbr" );
			}
		}

		void Align32() => _pos = ( _pos + 31 ) & ~31L;

		public void Parse()
		{
			if ( _b.Length < 4 || _b[0] != (byte)'B' || _b[1] != (byte)'C' || _b[2] != 0xC0 || _b[3] != 0xDE )
				throw new InvalidDataException( "bitcode: bad magic" );
			_pos = 32;
			ReadBlock( 2, -1, new List<Op[]>(), 0, (long)_b.Length * 8 );
		}

		void ReadBlock( int width, int blockId, List<Op[]> abbrevs, int depth, long end )
		{
			var blockInfoTarget = -1;
			string pendingName = null;
			while ( _pos < end )
			{
				var id = (int)Fixed( width );
				if ( id == 0 ) { Align32(); return; }
				if ( id == 1 )
				{
					var newId = (int)Vbr( 8 );
					var newWidth = (int)Vbr( 4 );
					Align32();
					var words = (long)Fixed( 32 );
					var blockEnd = _pos + words * 32;
					// Function bodies and anything below module level other than constants/metadata are skipped.
					var wanted = newId == 0 || ( depth == 0 && newId == 8 ) || ( depth == 1 && ( newId == 11 || newId == 15 ) );
					if ( wanted )
					{
						var inherited = _blockInfo.TryGetValue( newId, out var list ) ? new List<Op[]>( list ) : new List<Op[]>();
						ReadBlock( newWidth, newId, inherited, depth + 1, blockEnd );
					}
					_pos = blockEnd;
					continue;
				}
				if ( id == 2 )
				{
					var count = (int)Vbr( 5 );
					var ops = new Op[count];
					for ( var i = 0; i < count; i++ )
					{
						if ( Fixed( 1 ) == 1 ) { ops[i] = new Op( 0, (long)Vbr( 8 ) ); continue; }
						var e = (int)Fixed( 3 );
						ops[i] = e is 1 or 2 ? new Op( e, (long)Vbr( 5 ) ) : new Op( e, 0 );
					}
					if ( blockId == 0 )
					{
						if ( !_blockInfo.TryGetValue( blockInfoTarget, out var list ) )
							_blockInfo[blockInfoTarget] = list = new List<Op[]>();
						list.Add( ops );
					}
					else
						abbrevs.Add( ops );
					continue;
				}

				int code;
				List<long> fields;
				if ( id == 3 )
				{
					code = (int)Vbr( 6 );
					var n = (int)Vbr( 6 );
					fields = new List<long>( n );
					for ( var i = 0; i < n; i++ )
						fields.Add( (long)Vbr( 6 ) );
				}
				else
				{
					if ( id - 4 >= abbrevs.Count )
						throw new InvalidDataException( "bitcode: unknown abbreviation" );
					var abbrev = abbrevs[id - 4];
					var all = new List<long>();
					for ( var i = 0; i < abbrev.Length; i++ )
					{
						var op = abbrev[i];
						if ( op.Kind == 3 )
						{
							var n = (int)Vbr( 6 );
							var element = abbrev[++i];
							for ( var k = 0; k < n; k++ )
								all.Add( ReadScalar( element ) );
						}
						else if ( op.Kind == 5 )
						{
							var n = (int)Vbr( 6 );
							Align32();
							for ( var k = 0; k < n; k++ )
								all.Add( (long)Fixed( 8 ) );
							Align32();
						}
						else
							all.Add( ReadScalar( op ) );
					}
					code = (int)all[0];
					all.RemoveAt( 0 );
					fields = all;
				}

				if ( blockId == 0 ) { if ( code == 1 && fields.Count > 0 ) blockInfoTarget = (int)fields[0]; continue; }
				if ( blockId == 8 && ( code == 7 || code == 8 || code == 14 ) ) { _values.Add( null ); continue; }
				if ( blockId == 11 )
				{
					if ( code == 1 ) continue; // SETTYPE
					if ( code == 2 ) _values.Add( 0 ); // NULL
					else if ( code == 4 && fields.Count > 0 ) { var v = fields[0]; _values.Add( ( v & 1 ) == 0 ? v >> 1 : -( v >> 1 ) ); }
					else _values.Add( null );
					continue;
				}
				if ( blockId == 15 )
				{
					switch ( code )
					{
						case 4: pendingName = ToText( fields ); break; // NAME
						case 10: if ( pendingName != null ) _named[pendingName] = fields.ConvertAll( x => (int)x ).ToArray(); pendingName = null; break;
						case 6: case 11: break; // KIND, ATTACHMENT
						case 1: _md.Add( ToText( fields ) ); break; // STRING
						case 2: _md.Add( fields.Count > 1 ? fields[1] : -1L ); break; // VALUE (type, value)
						case 3: case 5: case 8: _md.Add( fields.ConvertAll( x => (int)x ).ToArray() ); break; // NODE
						default: _md.Add( null ); break;
					}
				}
			}
		}

		long ReadScalar( Op op ) => op.Kind switch
		{
			0 => op.Value,
			1 => (long)Fixed( (int)op.Value ),
			2 => (long)Vbr( (int)op.Value ),
			4 => Char6[(int)Fixed( 6 )],
			_ => throw new InvalidDataException( "bitcode: bad operand" ),
		};

		static string ToText( List<long> chars )
		{
			var sb = new StringBuilder( chars.Count );
			foreach ( var c in chars )
				sb.Append( (char)c );
			return sb.ToString();
		}

		object Md( int idPlusOne ) => idPlusOne <= 0 || idPlusOne > _md.Count ? null : _md[idPlusOne - 1];

		long? Int( int idPlusOne ) => Md( idPlusOne ) is long v && v >= 0 && v < _values.Count ? _values[(int)v] : null;

		public Dictionary<int, string> SrvNames()
		{
			if ( !_named.TryGetValue( "dx.resources", out var roots ) || roots.Length == 0 )
				return null;
			if ( roots[0] < 0 || roots[0] >= _md.Count || _md[roots[0]] is not int[] top || top.Length < 1 )
				return null;
			var result = new Dictionary<int, string>();
			if ( Md( top[0] ) is not int[] srvs )
				return result;
			foreach ( var entryId in srvs )
			{
				// SRV: id, variable, name, space, lower bound, range size, shape, ...
				if ( Md( entryId ) is not int[] e || e.Length < 6 )
					continue;
				if ( Md( e[2] ) is not string name || Int( e[3] ) is not long space || Int( e[4] ) is not long lower )
					continue;
				if ( space == 0 && lower >= 0 && lower < 4096 )
					result.TryAdd( (int)lower, name );
			}
			return result;
		}
	}
}
