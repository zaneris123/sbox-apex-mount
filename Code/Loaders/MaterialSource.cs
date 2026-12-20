using System;
using ApexMount.Formats;

namespace ApexMount;

// The s&box side's view of a "matl" (v23) asset, read by Code\Formats\MaterialAsset.cs.

/// <summary>A "matl" asset's name and the textures the material loader binds.</summary>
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

	/// <summary>
	/// The alpha-test cutoff (c_alphaTestReference): above 0 on cut-out materials such as foliage and fences, whose albedo
	/// alpha is the mask. 0 on opaque materials.
	/// </summary>
	float AlphaTestReference => 0;

	/// <summary>A separate opacity mask ("_opa", BC4), used instead of the albedo's alpha on hair cards and the like; or 0.</summary>
	ulong OpacityGuid => 0;

	/// <summary>
	/// Hair (the material has an anisotropic direction map, "_aniso"). Its bright spec map is a sheen, not a metal colour,
	/// so it isn't converted to metalness.
	/// </summary>
	bool IsHair => false;

	/// <summary>Blended over what's behind it (glass, decals), with opacity from the opacity mask or the albedo's alpha.</summary>
	bool IsTranslucent => false;

	/// <summary>Drawn from both sides (cloth, tarps, foliage, thin panels).</summary>
	bool IsTwoSided => false;

	/// <summary>c_opacity, the material's opacity scale (1 on most).</summary>
	float Opacity => 1;
}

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
		// Slot meanings come from the shader set's texture bindings (shds/shdr are mostly in common.rpak), falling back
		// to the txtr usage byte and then the default lit order.
		m.ResolveSlots( guid => mount.TryFindAsset( guid, out var pakName, out var a ) ? (mount.GetPak( pakName ), a) : null );
		// Apex stores gloss, not roughness.
		return new Adapter( m.Name, m.TextureGuids, m.AlbedoGuid, m.NormalGuid, m.RoughnessOrGlossGuid, true, m.SpecularGuid, m.AmbientOcclusionGuid, m.AlphaTestReference,
			m.OpacityGuid, m.GetTexture( TextureRole.AnisoSpecDir ) != 0, m.IsTranslucent && !m.IsAlphaTested, m.IsTwoSided, m.Opacity );
	}

	/// <summary>A plain <see cref="IMaterialSource"/> holding what <see cref="MaterialAsset"/> read.</summary>
	public sealed record Adapter( string Name, IReadOnlyList<ulong> TextureGuids, ulong AlbedoGuid, ulong NormalGuid,
		ulong RoughnessOrGlossGuid, bool IsGloss, ulong SpecularGuid = 0, ulong AmbientOcclusionGuid = 0, float AlphaTestReference = 0,
		ulong OpacityGuid = 0, bool IsHair = false, bool IsTranslucent = false, bool IsTwoSided = false, float Opacity = 1 ) : IMaterialSource;
}
