using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a "matl" (v23) asset, read by Code\Formats\MaterialAsset.cs.

/// <summary>A "matl" asset's name, the textures the material loader binds, and how it's drawn.</summary>
public interface IMaterialSource
{
	/// <summary>The material's name as stored in the pak (e.g. "material/models/foo/bar_sknp.rpak"), or null.</summary>
	string Name { get; }

	/// <summary>Every texture slot's "txtr" GUID in slot order (0 = empty slot).</summary>
	IReadOnlyList<ulong> TextureGuids { get; }

	/// <summary>The albedo ("_col") texture, or 0.</summary>
	ulong AlbedoGuid { get; }

	/// <summary>The tangent-space normal map ("_nml", usually BC5 with X and Y), or 0.</summary>
	ulong NormalGuid { get; }

	/// <summary>The roughness ("_rgh") or gloss ("_gls") texture, or 0. Which of the two is <see cref="IsGloss"/>.</summary>
	ulong RoughnessOrGlossGuid { get; }

	/// <summary>True when <see cref="RoughnessOrGlossGuid"/> is gloss (1 - roughness).</summary>
	bool IsGloss { get; }

	/// <summary>The specular colour texture ("_spc"), or 0. Metals have a dark albedo and their colour here.</summary>
	ulong SpecularGuid { get; }

	/// <summary>The ambient occlusion texture ("_ao", BC4, first UV set), or 0.</summary>
	ulong AmbientOcclusionGuid { get; }

	/// <summary>The cavity texture ("_cav", BC4), multiplied with the AO, or 0.</summary>
	ulong CavityGuid => 0;

	/// <summary>The emissive texture ("_ilm"), or 0.</summary>
	ulong EmissiveGuid => 0;

	/// <summary>
	/// The alpha-test cutoff (c_alphaTestReference): above 0 on cut-out materials such as foliage and fences, whose albedo
	/// alpha is the mask. 0 on opaque materials.
	/// </summary>
	float AlphaTestReference => 0;

	/// <summary>Cut out against <see cref="AlphaTestReference"/> (material flag 0x10).</summary>
	bool IsAlphaTested => false;

	/// <summary>A separate opacity mask ("_opa", BC4), used instead of the albedo's alpha on hair cards and the like; or 0.</summary>
	ulong OpacityGuid => 0;

	/// <summary>
	/// Hair (the material has an anisotropic direction map, "_aniso"). Its bright spec map is a sheen, not a metal colour,
	/// so it isn't used as one.
	/// </summary>
	bool IsHair => false;

	/// <summary>Blended over what's behind it (glass, decals), premultiplied, with opacity from the opacity mask or the albedo's alpha.</summary>
	bool IsTranslucent => false;

	/// <summary>Added to the frame (glows, godrays, effect cards).</summary>
	bool IsAdditive => false;

	/// <summary>Drawn from both sides (cloth, tarps, foliage, thin panels).</summary>
	bool IsTwoSided => false;

	/// <summary>The back of a two-sided surface is lit by the mesh's normal as it is, not turned over.</summary>
	bool KeepsBackNormals => false;

	/// <summary>Depth-biased onto the surface it lies on (decals, posters, painted lines).</summary>
	bool IsDecal => false;

	/// <summary>c_opacity, the material's opacity scale (1 on most).</summary>
	float Opacity => 1;

	/// <summary>The linear albedo tint (1, 1, 1 on most).</summary>
	(float R, float G, float B) AlbedoTint => (1, 1, 1);

	/// <summary>The emissive tint, applied to <see cref="EmissiveGuid"/>.</summary>
	(float R, float G, float B) EmissiveTint => (1, 1, 1);

	/// <summary>The emissive fades with the opacity (c_useAlphaModulateEmissive, where the shader reads it).</summary>
	bool AlphaModulatesEmissive => false;

	/// <summary>Where the material's shader samples its albedo, relative to the mesh's first UV set (identity on most).</summary>
	TextureUvMapping UvTransform => TextureUvMapping.Identity;

	/// <summary>The opacity fade by how edge-on the surface is seen, where the material's shader has one.</summary>
	(float Exponent, float Inner, float Outer)? AlphaEdgeFade => null;

	/// <summary>The opacity fade by camera distance, saturate(distance * scale + bias), where the material's shader has one.</summary>
	(float Scale, float Bias)? AlphaDistanceFade => null;

	/// <summary>The second texture layer of a blend material ("_bm"), or null.</summary>
	MaterialLayer SecondLayer => null;

	/// <summary>What makes it water, or null.</summary>
	MaterialWater Water => null;

	/// <summary>How the emissive is masked, or null when it's the emissive texture as it is.</summary>
	MaterialGlow Glow => null;

	/// <summary>The texture that colours the albedo, or null.</summary>
	MaterialDetail Detail => null;
}

/// <summary>
/// What a depth-blended material (water, foam) has besides an ordinary one's: see <see cref="WaterUse"/> and
/// <see cref="MaterialAsset.DepthBlendScalar"/>. The gloss and specular colour stand in for the textures it lacks.
/// </summary>
public sealed record MaterialWater( WaterUse Use, ulong DistortionGuid, ulong RippleGuid, float DepthScale, float Gloss, float Gloss2, (float R, float G, float B) Specular );

/// <summary>
/// What an emissive texture is multiplied and masked by (<see cref="EmissiveUse"/>), and whether it and the multiply texture
/// are stored as sRGB: those with a height mask in their alpha are linear.
/// </summary>
public sealed record MaterialGlow( ulong MultiplyGuid, EmissiveUse Use, float HeightFalloff, bool IsSrgb, bool MultiplyIsSrgb );

/// <summary>
/// A detail texture, which colours the albedo where <paramref name="Uv"/> puts it: grain at the mesh's UVs, or a map of a
/// whole region's colours seen from above, which makes grass, rocks and ground of one place match. Half grey changes
/// nothing. <paramref name="IsOverlay"/>: see <see cref="MaterialAsset.DetailIsOverlay"/>.
/// </summary>
public sealed record MaterialDetail( ulong Guid, TextureUvMapping Uv, bool IsOverlay );

/// <summary>
/// A blend material's second layer: its textures (0 where absent) and how it's mixed over the first. The game's shaders
/// mix every texture by <c>saturate(a + ramp * (mask + a - 1))</c>, mask the blend texture and a what <c>Mode</c> says: the
/// mesh's vertex alpha, or how far the surface faces up (<c>ZUp</c>, see <see cref="MaterialAsset.ZUpBlend"/>). When
/// <paramref name="IsClear"/>, there's nothing in the layer: the first fades out instead.
/// </summary>
public sealed record MaterialLayer( ulong AlbedoGuid, ulong NormalGuid, ulong GlossGuid, ulong SpecularGuid, ulong AmbientOcclusionGuid,
	ulong BlendMaskGuid, LayerBlendMode Mode, (float Max, float Min, float Scale) ZUp, float Ramp, (float R, float G, float B) AlbedoTint, TextureUvMapping Uv, TextureUvMapping BlendUv, bool IsClear = false,
	MaterialDetail Detail = null );

internal static class MaterialSource
{
	/// <summary>
	/// Reads a material asset from its pak.
	/// </summary>
	public static IMaterialSource Open( GameMount mount, RPak pak, RPak.Asset asset )
	{
		if ( !MaterialAsset.CanRead( asset ) )
			throw new NotSupportedException( $"{pak.Name} {asset.Guid:X16}: matl v{asset.Version} is not supported." );

		var m = MaterialAsset.Read( pak, asset );
		(RPak, RPak.Asset)? Lookup( ulong guid ) => mount.TryFindAsset( guid, out var pakName, out var a ) ? (mount.GetPak( pakName ), a) : null;
		// Slot meanings come from the shader set's texture bindings (shds/shdr are mostly in common.rpak), falling back
		// to the txtr usage byte and then the default lit order.
		m.ResolveSlots( Lookup );
		// Blending, culling and decal bias from the material's snapshot; the header flags say the same where it's missing.
		var state = m.ReadRenderState( Lookup );
		var blends = state?.Blends ?? m.IsTranslucent;
		// What the shader set does with the uber constants, from the shaders' code (Apex's shader sets have no names).
		var use = m.ReadShaderUse( Lookup );
		bool IsSrgb( ulong texture ) => Lookup( texture ) is not { } t || !TextureAsset.CanRead( t.Item2 ) || TextureAsset.IsSrgb( TextureAsset.Read( t.Item1, t.Item2 ).FormatIndex );
		// Unlit effects lay detail textures over each other in ways of their own.
		MaterialDetail Detail( TextureRole role, TextureUvMapping? uv ) => uv is { } at && !m.IsUnlitEffect && m.GetTexture( role ) is not 0 and var texture
			? new MaterialDetail( texture, at, m.DetailIsOverlay( role == TextureRole.Detail2 ) ) : null;
		// Apex stores gloss, not roughness.
		return new Adapter( m.Name, m.TextureGuids, m.AlbedoGuid, m.NormalGuid, m.GlossGuid, true, m.SpecularGuid, m.AmbientOcclusionGuid,
			m.AlphaTestReference, m.OpacityGuid, m.GetTexture( TextureRole.AnisoSpecDir ) != 0, blends && state?.IsAdditive != true,
			state?.IsTwoSided ?? m.IsTwoSided, m.Opacity )
		{
			CavityGuid = m.CavityGuid,
			EmissiveGuid = m.EmissiveGuid,
			IsAlphaTested = m.IsAlphaTested,
			IsAdditive = state?.IsAdditive == true,
			IsDecal = state?.IsDecal == true,
			AlbedoTint = m.AlbedoTint,
			EmissiveTint = m.EmissiveTint,
			AlphaModulatesEmissive = use.AlphaModulatesEmissive,
			UvTransform = use.AlbedoUv ?? TextureUvMapping.Identity,
			AlphaEdgeFade = use.AlphaEdgeFade ? m.AlphaEdgeFade : null,
			AlphaDistanceFade = use.AlphaDistanceFade ? m.AlphaDistanceFade : null,
			SecondLayer = use.LayerBlend != LayerBlendMode.None
				? new MaterialLayer( m.GetTexture( TextureRole.Albedo2 ), m.GetTexture( TextureRole.Normal2 ), m.GetTexture( TextureRole.Gloss2 ),
					m.GetTexture( TextureRole.Specular2 ), m.GetTexture( TextureRole.AmbientOcclusion2 ), m.GetTexture( TextureRole.LayerBlend ),
					use.LayerBlend, m.ZUpBlend, m.LayerBlendRamp, m.AlbedoTint2, use.Albedo2Uv ?? TextureUvMapping.Identity, use.LayerBlendUv ?? TextureUvMapping.Identity, use.BlendsToClear,
					Detail( TextureRole.Detail2, use.Detail2Uv ) )
				: null,
			KeepsBackNormals = use.KeepsBackNormals,
			Water = use.Water is { } water && blends && state?.IsAdditive != true
				? new MaterialWater( water, m.GetTexture( TextureRole.UvDistortion ), m.GetTexture( TextureRole.DetailNormal ), m.DepthBlendScalar, m.PerfGloss, m.PerfGloss2, m.PerfSpecular )
				: null,
			Detail = Detail( TextureRole.Detail, use.DetailUv ),
			Glow = m.EmissiveGuid == 0 || m.IsUnlitEffect || !m.HasUberBuffer ? null
				: new MaterialGlow( m.EmissiveMultiplyGuid, use.Emissive, m.EmissiveHeightFalloff, IsSrgb( m.EmissiveGuid ), IsSrgb( m.EmissiveMultiplyGuid ) ),
		};
	}

	/// <summary>A plain <see cref="IMaterialSource"/> holding what <see cref="MaterialAsset"/> read.</summary>
	public sealed record Adapter( string Name, IReadOnlyList<ulong> TextureGuids, ulong AlbedoGuid, ulong NormalGuid,
		ulong RoughnessOrGlossGuid, bool IsGloss, ulong SpecularGuid = 0, ulong AmbientOcclusionGuid = 0, float AlphaTestReference = 0,
		ulong OpacityGuid = 0, bool IsHair = false, bool IsTranslucent = false, bool IsTwoSided = false, float Opacity = 1 ) : IMaterialSource
	{
		public ulong CavityGuid { get; init; }
		public ulong EmissiveGuid { get; init; }
		public bool IsAlphaTested { get; init; }
		public bool IsAdditive { get; init; }
		public bool IsDecal { get; init; }
		public (float R, float G, float B) AlbedoTint { get; init; } = (1, 1, 1);
		public (float R, float G, float B) EmissiveTint { get; init; } = (1, 1, 1);
		public bool AlphaModulatesEmissive { get; init; }
		public TextureUvMapping UvTransform { get; init; } = TextureUvMapping.Identity;
		public (float Exponent, float Inner, float Outer)? AlphaEdgeFade { get; init; }
		public (float Scale, float Bias)? AlphaDistanceFade { get; init; }
		public MaterialLayer SecondLayer { get; init; }
		public bool KeepsBackNormals { get; init; }
		public MaterialWater Water { get; init; }
		public MaterialDetail Detail { get; init; }
		public MaterialGlow Glow { get; init; }
	}
}
