using System;
using System.Collections.Concurrent;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A listed "matl" asset (see <see cref="MaterialRegistration"/>). Holds only its pak and GUID until it's loaded. The
/// material itself is built and cached by <see cref="GameMount.GetMaterial(ulong)"/>, which models use too, so both get the
/// same instance. Opening the pak first indexes it: small paks are closed after registration, or never opened when their
/// entries came from the cache.
/// </summary>
internal sealed class MaterialLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		Host.GetPak( pakName );
		var material = Host.GetMaterial( guid );
		if ( material is null || material == ErrorMaterial )
			throw new InvalidDataException( $"Material {guid:X16} in {pakName} could not be loaded." );
		return material;
	}

	/// <summary>
	/// The mount's material shader (Assets/shaders/apex/apex_model.shader), adapted from Facepunch's r2_model.shader for
	/// Titanfall 2's RPak materials: Respawn's textures are bound as they are, and spec/gloss becomes metal/roughness per pixel.
	/// </summary>
	internal const string ShaderPath = "shaders/apex/apex_model.shader";

	/// <summary>Gloss and specular where a material has no texture for them, as Facepunch's Titanfall 2 materials use.</summary>
	const float DefaultGloss = 0.3f, DefaultSpecular = 0.04f;

	/// <summary>The engine's error material, for slots that can't be resolved.</summary>
	internal static Material ErrorMaterial => Material.Load( "materials/error.vmat" );

	/// <summary>Builds the material: reads its textures (see <see cref="GameMount.Prefetch"/> to do so ahead), then <see cref="Finish"/>.</summary>
	internal static Material Create( GameMount mount, IMaterialSource source, string name )
	{
		foreach ( var texture in Textures( source ) )
			if ( texture != 0 )
				mount.PrefetchTexture( texture );
		return Finish( mount, source, name );
	}

	/// <summary>
	/// Sets where a texture set is sampled (g_vR2{set}UvRotScale, g_vR2{set}UvTranslate, g_flR2{set}WorldUv), left at the
	/// shader's identity defaults when it's the mesh UV as it is.
	/// </summary>
	static void SetUv( Material material, string set, TextureUvMapping uv )
	{
		if ( uv.IsIdentity )
			return;
		material.Set( $"g_vR2{set}UvRotScale", new Vector4( uv.Xx, uv.Xy, uv.Yx, uv.Yy ) );
		material.Set( $"g_vR2{set}UvTranslate", uv.Scrolls ? new Vector3( uv.ScrollX, uv.ScrollY, 1 ) : new Vector3( uv.Tx, uv.Ty, 0 ) );
		if ( uv.World )
			material.Set( $"g_flR2{set}WorldUv", 1 );
	}

	/// <summary>The textures a material binds; see <see cref="Finish"/>.</summary>
	internal static ulong[] Textures( IMaterialSource s ) =>
	[
		s.AlbedoGuid, s.NormalGuid, s.RoughnessOrGlossGuid, s.IsHair ? 0 : s.SpecularGuid, s.AmbientOcclusionGuid, s.CavityGuid,
		s.EmissiveGuid, s.OpacityGuid, s.SecondLayer?.AlbedoGuid ?? 0, s.SecondLayer?.NormalGuid ?? 0, s.SecondLayer?.GlossGuid ?? 0,
		s.SecondLayer?.SpecularGuid ?? 0, s.SecondLayer?.AmbientOcclusionGuid ?? 0, s.SecondLayer?.BlendMaskGuid ?? 0,
		s.Detail?.Guid ?? 0, s.SecondLayer?.Detail?.Guid ?? 0, s.Glow?.MultiplyGuid ?? 0, s.Water?.DistortionGuid ?? 0, s.Water?.RippleGuid ?? 0,
	];

	/// <summary>
	/// The GPU half: creates the material and uploads its textures, bound as Facepunch's Titanfall 2 materials bind theirs
	/// (sbox-mounts, RespawnAssets.CreateMaterial and ApplyRenderState): Respawn's textures in their own slots, flat or
	/// plain stand-ins for the ones a material lacks, and its draw state as shader features.
	/// </summary>
	internal static Material Finish( GameMount mount, IMaterialSource source, string name )
	{
		var material = Material.Create( name, ShaderPath, false );
		// The shader name only resolves once the shader is loaded; the Shader overload loads it.
		material ??= Material.Create( name, Shader.Load( ShaderPath ), false );
		if ( material is null || !material.IsValid )
			throw new InvalidOperationException( $"{name}: could not create a material with {ShaderPath}." );

		Texture Get( ulong guid ) => guid != 0 ? mount.GetTexture( guid ) : null;
		material.Set( "g_tColor", Get( source.AlbedoGuid ) ?? Texture.White );
		material.Set( "g_tNormal", Get( source.NormalGuid ) ?? FlatNormal );
		material.Set( "g_tGloss", (source.IsGloss ? Get( source.RoughnessOrGlossGuid ) : null) ?? Solid( DefaultGloss ) );
		// Hair's spec map is an anisotropic sheen, not a metal colour: plain dielectric specular instead.
		material.Set( "g_tSpecular", (source.IsHair ? null : Get( source.SpecularGuid )) ?? Solid( DefaultSpecular ) );
		material.Set( "g_tOcclusion", Get( source.AmbientOcclusionGuid ) ?? Texture.White );
		material.Set( "g_tCavity", Get( source.CavityGuid ) ?? Texture.White );
		material.Set( "g_tEmissive", Get( source.EmissiveGuid ) ?? Texture.Black );
		var opacity = Get( source.OpacityGuid );
		material.Set( "g_tOpacity", opacity ?? Texture.White );

		var tint = source.AlbedoTint;
		material.Set( "g_vR2AlbedoTint", new Vector4( tint.R, tint.G, tint.B, Math.Clamp( source.Opacity, 0, 1 ) ) );
		if ( source.EmissiveGuid != 0 )
		{
			var emissive = source.EmissiveTint;
			material.Set( "g_vR2EmissiveTint", new Vector4( new Vector3( emissive.R, emissive.G, emissive.B ) * MapLoader.LightScale, source.AlphaModulatesEmissive ? 1 : 0 ) );
			if ( source.Glow is { } glow )
				SetGlow( glow );
		}

		// Where the shader samples the albedo, read from its code; the shader moves every texture but the emissive's by it,
		// as Facepunch's does for Titanfall 2's "Uv1" shader sets. It takes a fixed offset or a scroll rate, not both: a
		// scrolling texture's fixed offset only shifts its phase.
		SetUv( material, "", source.UvTransform );
		SetDetail( "", source.Detail );

		// A blend material's second layer, mixed over the first by the blend mask and its mode. Each layer
		// and the mask are sampled where the shader samples them (world-projected terrain, a tiled mask, ...).
		if ( source.SecondLayer is { } layer )
		{
			material.Set( "g_flR2LayerBlend", (float)(int)layer.Mode );
			material.Set( "g_flR2LayerClear", layer.IsClear ? 1f : 0f );
			material.Set( "g_vR2ZUpBlend", new Vector3( layer.ZUp.Max, layer.ZUp.Min, layer.ZUp.Scale ) );
			material.Set( "g_tColor2", Get( layer.AlbedoGuid ) ?? Texture.White );
			material.Set( "g_tNormal2", Get( layer.NormalGuid ) ?? FlatNormal );
			material.Set( "g_tGloss2", Get( layer.GlossGuid ) ?? Solid( DefaultGloss ) );
			material.Set( "g_tSpecular2", Get( layer.SpecularGuid ) ?? Solid( DefaultSpecular ) );
			material.Set( "g_tOcclusion2", Get( layer.AmbientOcclusionGuid ) ?? Texture.White );
			// Without a mask the blend is the vertex alpha or slope alone
			var mask = Get( layer.BlendMaskGuid );
			material.Set( "g_tLayerBlend", mask ?? Texture.White );
			material.Set( "g_vR2Layer2Tint", new Vector4( layer.AlbedoTint.R, layer.AlbedoTint.G, layer.AlbedoTint.B, mask is null ? 0 : layer.Ramp ) );
			SetUv( material, "Layer2", layer.Uv );
			SetUv( material, "Blend", layer.BlendUv );
			SetDetail( "2", layer.Detail );
		}
		if ( source.AlphaEdgeFade is { } edge )
			material.Set( "g_vR2AlphaEdgeFade", new Vector4( edge.Exponent, edge.Inner, edge.Outer, 1 ) );
		if ( source.AlphaDistanceFade is { } distance )
			material.Set( "g_vR2AlphaDistanceFade", new Vector3( distance.Scale, distance.Bias, 1 ) );

		// Blending, alpha testing, culling and decal bias. A blended or cut-out material's opacity is its opacity mask
		// where it has one, else its albedo's alpha.
		if ( source.IsAdditive || source.IsTranslucent )
		{
			material.SetFeature( source.IsAdditive ? "F_ADDITIVE" : "F_TRANSLUCENT", 1 );
			if ( opacity is null )
				material.Set( "g_flUseColorAlpha", 1f );
		}
		if ( source.IsAlphaTested )
		{
			material.SetFeature( "F_ALPHA_TEST", 1 );
			if ( opacity is null )
				material.Set( "g_flUseColorAlpha", 1f );
			if ( source.AlphaTestReference is > 0 and <= 1 )
				material.Set( "g_flR2AlphaReference", source.AlphaTestReference );
		}
		if ( source.IsTwoSided )
		{
			material.SetFeature( "F_DOUBLE_SIDED", 1 );
			if ( source.KeepsBackNormals )
				material.Set( "g_flR2KeepBackNormals", 1f );
		}
		if ( source.IsDecal )
			material.SetFeature( "F_R2DECAL", 1 );
		if ( source.Water is { } water )
			SetWater( water );
		SetProbeLit( material, true );
		return material;

		void SetWater( MaterialWater water )
		{
			var use = water.Use;
			material.SetFeature( "F_R2WATER", 1 );
			material.Set( "g_flUseColorAlpha", 1f ); // the opacity is the albedo's alpha times the mask here, not either
			material.Set( "g_flR2WaterDepthScale", water.DepthScale );
			material.Set( "g_flR2WaterVertexColor", use.VertexColor ? 1f : 0f );
			SetUv( material, "Normal", use.NormalUv );
			if ( use.DistortionUv is { } uv && Get( water.DistortionGuid ) is { } distortion )
			{
				material.Set( "g_tDistortion", distortion );
				material.Set( "g_flR2WaterDistorts", 1f );
				SetUv( material, "Distortion", uv );
				SetPush( "", use.Push );
				SetPush( "Normal", use.NormalPush );
				SetPush( "Ripple", use.RipplePush );
			}
			if ( Get( water.RippleGuid ) is { } ripple )
			{
				material.Set( "g_tRipple", ripple );
				material.Set( "g_flR2WaterRipples", 1f );
				SetUv( material, "Ripple", use.RippleUv );
			}
			if ( source.RoughnessOrGlossGuid == 0 )
				material.Set( "g_tGloss", Solid( water.Gloss ) );
			if ( source.SecondLayer is { GlossGuid: 0 } )
				material.Set( "g_tGloss2", Solid( water.Gloss2 ) );
			if ( source.SpecularGuid == 0 )
			{
				material.Set( "g_tSpecular", Texture.White );
				material.Set( "g_vR2WaterSpecular", new Vector3( water.Specular.R, water.Specular.G, water.Specular.B ) );
			}
		}

		void SetPush( string set, UvPush push ) => material.Set( $"g_vR2{set}UvPush", new Vector4( push.Xx, push.Xy, push.Yx, push.Yy ) );

		void SetGlow( MaterialGlow glow )
		{
			var use = glow.Use;
			SetUv( material, "Emissive", use.Uv );
			material.Set( "g_flR2EmissiveIsLinear", glow.IsSrgb ? 0f : 1f );
			material.Set( "g_flR2EmissiveFades", use.FadesWithBlend ? 1f : 0f );
			if ( Get( glow.MultiplyGuid ) is not { } multiply )
				return;
			material.Set( "g_tEmissiveMultiply", multiply );
			material.Set( "g_flR2EmissiveMultiplyMode", !use.Multiplies ? 0f : glow.MultiplyIsSrgb ? 2f : 1f );
			SetUv( material, "EmissiveMultiply", use.MultiplyUv );
			if ( use.Mask == EmissiveMask.None )
				return;
			material.Set( "g_vR2EmissiveMask", new Vector2( use.Mask == EmissiveMask.Red ? 2 : 1, glow.HeightFalloff ) );
			SetUv( material, "EmissiveHeight", use.HeightUv );
			SetUv( material, "EmissiveMask", use.MaskUv );
		}

		void SetDetail( string layer, MaterialDetail detail )
		{
			if ( detail is null || Get( detail.Guid ) is not { } texture )
				return;
			material.Set( $"g_tDetail{layer}", texture );
			material.Set( $"g_flR2Detail{layer}Mode", detail.IsOverlay ? 2f : 1f );
			SetUv( material, $"Detail{layer}", detail.Uv );
		}
	}

	/// <summary>
	/// Whether what a material draws is lit by the light probe volume around it. The engine binds a volume only to
	/// materials with these attributes, and one made at runtime has no compiled shader flags to give it them, so without
	/// this it gets the scene's flat ambient colour everywhere (sbox-mounts, SourceMaterial.UpdateProbeUsage). A
	/// lightmapped material has its own baked light instead.
	/// </summary>
	internal static void SetProbeLit( Material material, bool lit )
	{
		material.Attributes.Set( "NeedsLightProbe", lit );
		material.Attributes.Set( "UsesBakedLightingFromProbe", lit );
	}

	static Texture flatNormal;

	/// <summary>A 1x1 tangent-space normal pointing straight out (X and Y at 0.5, as BC5 stores them).</summary>
	static Texture FlatNormal => flatNormal is { IsValid: true } ? flatNormal
		: flatNormal = Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();

	static readonly ConcurrentDictionary<float, Texture> solids = new();

	/// <summary>A 1x1 grey texture of this level.</summary>
	static Texture Solid( float value ) => solids.AddOrUpdate( value,
		v => Make( v ),
		( v, existing ) => existing is { IsValid: true } ? existing : Make( v ) );

	static Texture Make( float value )
	{
		var b = (byte)Math.Round( Math.Clamp( value, 0, 1 ) * 255 );
		return Texture.Create( 1, 1 ).WithData( new byte[] { b, b, b, 255 } ).Finish();
	}
}
