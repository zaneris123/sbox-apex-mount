using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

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
/// <param name="BlendsToClear">There is no second layer: the blend fades the material out ("_b2t", blend to transparent: snow and
/// dirt laid over a road). The game's opacity is the albedo's alpha times 1 - blend.</param>
/// <param name="KeepsBackNormals">The pixel shader lights the back of a surface by the mesh's normal as it is, so both sides
/// alike (most plants, whose normals point up), rather than turning it over (<see cref="DxilShader.ReadsFrontFace"/>).</param>
/// <param name="DetailUv">Where the detail texture is sampled, as <paramref name="AlbedoUv"/>; null without one.</param>
/// <param name="Detail2Uv">Where the second layer's detail texture is sampled, as <paramref name="AlbedoUv"/>.</param>
public readonly record struct MaterialShaderUse( TextureUvMapping? AlbedoUv, bool AlphaEdgeFade, bool AlphaDistanceFade, bool AlphaModulatesEmissive,
	LayerBlendMode LayerBlend = LayerBlendMode.None, TextureUvMapping? Albedo2Uv = null, TextureUvMapping? LayerBlendUv = null, bool BlendsToClear = false,
	bool KeepsBackNormals = false, TextureUvMapping? DetailUv = null, TextureUvMapping? Detail2Uv = null, EmissiveUse Emissive = default,
	WaterUse? Water = null );

/// <summary>
/// What a depth-blended material's pixel shader does besides (<see cref="MaterialAsset.DepthBlendScalar"/>): all of Apex's
/// lit water, its foam and its waterfalls. The rest is the lit shader every other material has: there's no water shader.
/// </summary>
/// <param name="DistortionUv">Where the uv distortion texture is sampled; null when it has none that can be told.</param>
/// <param name="Push">How far the distortion moves the albedo's coordinates.</param>
/// <param name="NormalUv">Where the normal map is sampled, and <paramref name="NormalPush"/> how far it's moved.</param>
/// <param name="RippleUv">The same for the detail normal map, which is added to it.</param>
/// <param name="VertexColor">The mesh's vertex colour (as sRGB) is a factor of the albedo.</param>
public readonly record struct WaterUse( TextureUvMapping? DistortionUv, UvPush Push, TextureUvMapping NormalUv, UvPush NormalPush,
	TextureUvMapping RippleUv, UvPush RipplePush, bool VertexColor );

/// <summary>
/// What a pixel shader makes of the emissive: <c>emissive.rgb * tint * multiply.rgb</c>, and where it has a height mask times
/// <c>saturate((emissive.a - low) / (high - low))</c>, low and high being <c>saturate(1 - multiply.a -+ falloff)</c>. Each of
/// the four reads has UVs of its own; those that can't be told are taken as the mesh's.
/// </summary>
/// <param name="Uv">Where the emissive colour is sampled.</param>
/// <param name="Multiplies">The emissive multiply texture's colour is a factor.</param>
/// <param name="MultiplyUv">Where that's sampled.</param>
/// <param name="Mask">The height mask, and which channel of the multiply texture it takes: a one-channel texture has only that.</param>
/// <param name="HeightUv">Where the emissive's alpha is sampled for the mask.</param>
/// <param name="MaskUv">Where the multiply texture is sampled for the mask.</param>
/// <param name="FadesWithBlend">The second layer covers the first one's emissive, having none of its own.</param>
public readonly record struct EmissiveUse( TextureUvMapping Uv, bool Multiplies, TextureUvMapping MultiplyUv, EmissiveMask Mask,
	TextureUvMapping HeightUv, TextureUvMapping MaskUv, bool FadesWithBlend );

/// <summary>Where an emissive's height mask is in its multiply texture (<see cref="EmissiveUse"/>).</summary>
public enum EmissiveMask { None, Alpha, Red }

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
/// 0x9E u8      vertex/shader family (M): 0-2 rigid (rgdu, rgdp, rgdc), 3-5 skinned (sknu, sknp, sknc), 6-7 world, 8-9 particle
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

	public ulong Guid { get; }
	public string Name { get; }
	/// <summary>Material snapshot (msnp) GUID at 0x08.</summary>
	public ulong SnapshotGuid { get; }
	public ulong ShaderSetGuid { get; }
	/// <summary>Texture GUID per slot (0 for an empty slot). May point into other paks.</summary>
	public ulong[] TextureGuids { get; }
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

	/// <summary>Raw constant buffer bytes (592 for the uber buffer), empty if none.</summary>
	public byte[] ConstantBuffer { get; } = Array.Empty<byte>();
	public bool HasUberBuffer => ConstantBuffer.Length == UberStaticBufferSize;

	/// <summary>Shader binding name per slot (e.g. "albedoTexture"); null until a resolve call fills it.</summary>
	string[] SlotNames { get; set; }
	/// <summary>Role per slot; filled by <see cref="ResolveSlots"/>,
	/// otherwise the low confidence <see cref="DefaultSlotRole"/> order.</summary>
	public TextureRole[] SlotRoles { get; private set; }

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == "matl" && asset.Version == SupportedVersion && asset.HeaderSize == SupportedHeaderSize;

	public static MaterialAsset Read( RPak pak, RPak.Asset asset ) => new( pak, asset );

	MaterialAsset( RPak pak, RPak.Asset asset )
	{
		if ( !CanRead( asset ) )
			throw new InvalidDataException( $"matl {asset.Guid:X16}: unsupported version {asset.Version} / header size {asset.HeaderSize}." );

		var h = pak.Read( asset.Header, asset.HeaderSize );
		ulong U64( int o ) => BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( o ) );
		RPak.PagePtr Ptr( int o ) => new( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o + 4 ) ) );
		string Str( int o )
		{
			var p = Ptr( o );
			return p.Index == 0 && p.Offset == 0 ? null : pak.ReadString( p );
		}

		SnapshotGuid = U64( 0x08 );
		Guid = U64( 0x10 );
		Name = Str( 0x18 );
		ShaderSetGuid = U64( 0x58 );

		var textures = Ptr( 0x60 );
		var streaming = Ptr( 0x68 );
		var count = 0;
		if ( textures.Index == streaming.Index && textures.Index >= 0 && streaming.Offset > textures.Offset )
			count = ( streaming.Offset - textures.Offset ) / 8;
		TextureGuids = ReadGuids( pak, textures, count );

		Flags = BinaryPrimitives.ReadUInt32LittleEndian( h.AsSpan( 0x84 ) );

		if ( asset.Data.IsValid && asset.Data.Index < pak.PageCount && asset.Data.Offset + 16 <= pak.PageSize( asset.Data.Index ) )
		{
			var d = pak.Read( asset.Data, 16 ).AsSpan();
			var cb = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( d ), BinaryPrimitives.ReadInt32LittleEndian( d[4..] ) );
			var size = BinaryPrimitives.ReadInt32LittleEndian( d[8..] );
			if ( size > 0 && size <= 0x10000 && cb.IsValid && cb.Index < pak.PageCount && cb.Offset + size <= pak.PageSize( cb.Index ) )
				ConstantBuffer = pak.Read( cb, size );
		}

		SlotRoles = new TextureRole[count];
		for ( var i = 0; i < count; i++ )
			SlotRoles[i] = DefaultSlotRole( i );
	}

	/// <summary>A material's shader set, from its header alone; 0 for a material that can't be read.</summary>
	public static ulong ReadShaderSet( RPak pak, RPak.Asset asset ) =>
		CanRead( asset ) ? BinaryPrimitives.ReadUInt64LittleEndian( pak.Read( asset.Header, SupportedHeaderSize ).AsSpan( 0x58 ) ) : 0;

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
	/// <summary>Specular colour (sRGB BC1; metals carry their colour here, dielectrics are dark grey). High confidence:
	/// <c>specTexture</c>, usage 13. Visually confirmed.</summary>
	public ulong SpecularGuid => GetTexture( TextureRole.Specular );
	/// <summary>Emissive colour (sRGB BC1, BC7). High confidence: <c>emissiveTexture</c>, usage 19 or 23. Mostly black. Visually confirmed.</summary>
	public ulong EmissiveGuid => GetTexture( TextureRole.Emissive );
	/// <summary>Ambient occlusion, BC4. High confidence: <c>aoTexture</c>, usage 25. Visually confirmed.</summary>
	public ulong AmbientOcclusionGuid => GetTexture( TextureRole.AmbientOcclusion );
	/// <summary>Cavity, BC4. High confidence: <c>cavityTexture</c>, usage 26. Visually confirmed.</summary>
	public ulong CavityGuid => GetTexture( TextureRole.Cavity );
	/// <summary>What the emissive is multiplied by, and its height mask (<see cref="EmissiveUse"/>). High confidence:
	/// <c>emissiveMultiplyTexture</c>, usage 22 or 24.</summary>
	public ulong EmissiveMultiplyGuid => GetTexture( TextureRole.EmissiveMultiply );
	/// <summary>Opacity/alpha mask, BC4 (mostly). High confidence on the name (<c>opacityMultiplyTexture</c>, usage 5);
	/// visually an alpha mask on an fx material.</summary>
	public ulong OpacityGuid => GetTexture( TextureRole.OpacityMultiply );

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
	const int DepthBlendScalarOffset = 0x170;
	/// <summary>
	/// c_depthBlendScalar (0x170), x of c_depthBlendScalarAndL0_emissiveTint: a shader that reads it multiplies the opacity by
	/// <c>saturate(depth * scalar)</c>, depth being how far behind the surface, along its normal, the scene is.
	/// </summary>
	public float DepthBlendScalar => F( DepthBlendScalarOffset );
	/// <summary>c_L0_perfGloss and c_L1_perfGloss (0x190, 0x1A0): a layer's gloss where the shader has no texture for it.</summary>
	public float PerfGloss => F( 0x190 );
	public float PerfGloss2 => F( 0x1A0 );
	/// <summary>c_L0_perfSpecColor (0x184): the linear specular colour where the shader has no texture for it.</summary>
	public (float R, float G, float B) PerfSpecular => (F( 0x184 ), F( 0x188 ), F( 0x18C ));
	const int EmissiveHeightFalloffOffset = 0x1D8;
	/// <summary>c_L0_emissiveHeightFalloff (0x1D8): how soft the edge of the emissive's height mask is.</summary>
	public float EmissiveHeightFalloff => F( EmissiveHeightFalloffOffset );
	/// <summary>The second layer's linear albedo tint, yzw of c_L0_perfGlossAndL1_albedoTint (0x194). (1,1,1) by default.</summary>
	public (float R, float G, float B) AlbedoTint2 => HasUberBuffer ? (F( 0x194 ), F( 0x198 ), F( 0x19C )) : (1f, 1f, 1f);

	/// <summary>
	/// c_uberFeatureFlags (0x180), bit 1 for the first layer and 2 for the second: the detail texture is an overlay on the
	/// albedo rather than twice a factor of it. Shaders made for only one of the two agree with the flag (all 976 uses in six paks).
	/// </summary>
	public bool DetailIsOverlay( bool secondLayer ) =>
		HasUberBuffer && (BinaryPrimitives.ReadUInt32LittleEndian( ConstantBuffer.AsSpan( 0x180 ) ) & (secondLayer ? 4u : 2u)) != 0;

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
		var reads = pixel.UberOffsetsRead;
		var water = !IsUnlitEffect && reads.Contains( DepthBlendScalarOffset );
		// Water's textures are pushed about by a distortion texture: where they are when it's flat
		Func<int, double?> flat = water ? _ => 0.5 : null;
		TextureUvMapping? Uv( TextureRole role ) => GetSlot( role ) is var slot && slot >= 0 ? ShaderUvEvaluator.Mapping( vertex, pixel, slot, ConstantBuffer, null, flat ) : null;
		// Blend layers: the shader reads the ramp and samples a second albedo (the "_bm" blend materials), or only the mask
		// that fades the first out ("_b2t")
		bool Samples( TextureRole role ) => GetSlot( role ) is >= 0 and var slot && pixel.Samples.ContainsKey( slot );
		var secondLayer = Samples( TextureRole.Albedo2 );
		var layerBlend = !reads.Contains( 0x8C ) || !secondLayer && !(IsTranslucent && Samples( TextureRole.LayerBlend ))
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
			secondLayer ? Uv( TextureRole.Albedo2 ) : null,
			layered ? Uv( TextureRole.LayerBlend ) : null,
			layered && !secondLayer,
			!pixel.ReadsFrontFace,
			Uv( TextureRole.Detail ),
			secondLayer ? Uv( TextureRole.Detail2 ) : null,
			ReadEmissiveUse( vertex, pixel, secondLayer && GetTexture( TextureRole.Emissive2 ) == 0, flat ),
			water ? ReadWaterUse( vertex, pixel ) : null );
	}

	WaterUse ReadWaterUse( DxilShader vertex, DxilShader pixel )
	{
		var distortion = GetSlot( TextureRole.UvDistortion );
		(TextureUvMapping Uv, UvPush Push) Pushed( TextureRole role ) =>
			(GetSlot( role ) is var slot && slot >= 0 ? ShaderUvEvaluator.Distorted( vertex, pixel, slot, ConstantBuffer, distortion ) : null) ?? (TextureUvMapping.Identity, default);
		var normal = Pushed( TextureRole.Normal );
		var ripple = Pushed( TextureRole.DetailNormal );
		return new WaterUse( distortion < 0 ? null : ShaderUvEvaluator.Mapping( vertex, pixel, distortion, ConstantBuffer ),
			Pushed( TextureRole.Albedo ).Push, normal.Uv, normal.Push, ripple.Uv, ripple.Push, pixel.ReadsVertexColor );
	}

	EmissiveUse ReadEmissiveUse( DxilShader vertex, DxilShader pixel, bool fadesWithBlend, Func<int, double?> textures )
	{
		int emissive = GetSlot( TextureRole.Emissive ), multiply = GetSlot( TextureRole.EmissiveMultiply );
		bool Samples( int slot, Func<int, bool> which ) => slot >= 0 && pixel.Samples.TryGetValue( slot, out var samples ) && samples.Exists( s => which( s.Channels ) );
		TextureUvMapping Uv( int slot, Func<int, bool> which ) =>
			(slot < 0 ? null : ShaderUvEvaluator.Mapping( vertex, pixel, slot, ConstantBuffer, which, textures )) ?? TextureUvMapping.Identity;
		static bool Alpha( int channels ) => channels == DxilShader.AlphaOnly;
		static bool Red( int channels ) => channels == DxilShader.RedOnly;
		static bool Color( int channels ) => (channels & 7) != 0;

		var mask = !pixel.UberOffsetsRead.Contains( EmissiveHeightFalloffOffset ) || !Samples( emissive, Alpha ) ? EmissiveMask.None
			: Samples( multiply, Alpha ) ? EmissiveMask.Alpha : Samples( multiply, Red ) ? EmissiveMask.Red : EmissiveMask.None;
		var multiplies = mask != EmissiveMask.Red && Samples( multiply, Color );
		return new EmissiveUse( Uv( emissive, Color ), multiplies, Uv( multiply, Color ), mask, Uv( emissive, Alpha ),
			Uv( multiply, mask == EmissiveMask.Red ? Red : Alpha ), fadesWithBlend );
	}
}
