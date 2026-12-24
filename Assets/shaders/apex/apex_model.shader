// Apex Legends material, adapted from Facepunch's r2_model.shader (sbox-mounts, SourceEngine; MIT, Copyright (c) 2025
// Facepunch Studios Ltd; see THIRD_PARTY_NOTICES.md). Respawn's textures are bound as they are: _col albedo, _nml BC5
// normal, _gls gloss, _spc specular colour, _ao, _cav, _ilm emissive, _opa opacity; specular/gloss becomes metal/roughness
// per pixel. Lit by the scene, or on a map by its baked lightmap and real-time light lists in place of the probes'
// indirect light.
import sbox.surface.v1;

#include "sbox/engine.slangh"

// What the material's textures and constants make of a pixel
struct ApexRead
{
	float2 Uv;
	float3 Color;          // the albedo texture, tinted
	float3 Albedo;         // the lit albedo: the specular colour where it's metal
	float3 Normal;
	float Roughness;
	float Metalness;
	float Occlusion;
	float3 Emissive;
	float3 Specular;       // water's specular colour
	float Opacity;
	float EmissiveAlpha;   // what the emissive is faded by: the opacity, where the material asks (c_useAlphaModulateEmissive)
}

// The mesh's own vertex colour (COLOR0), read from its vertex buffer as vertex_color.shader reads it. Map world meshes
// carry Respawn's per-vertex colour (MapLoader writes it), whose alpha fades blend layers, drips and bolt decals into the
// surface beneath. Model meshes carry theirs too (ModelLoader), opaque white where the model has none: no fade.
public struct ApexMeshColor
{
	public float4 Color : COLOR0;
}

// The second uv set (TexCoord1) is the world's lightmap uv; models leave it zero
[VertexLayout( VertexLayout.Common ), Stream( Stream.SecondaryUv ), Stream( Stream.Color ), DepthBias( 250, 0.5 )]
public struct ApexModel : ISurface
{
	typealias Varyings = ApexMeshColor;

	[Srgb] Texture2D Color;
	// BC5 tangent-space normal: X in red, Y in green (DirectX convention, as in Source)
	[Srgb( false )] Texture2D Normal;
	[Srgb( false )] Texture2D Gloss;
	[Srgb] Texture2D Specular;
	[Srgb( false )] Texture2D Occlusion;
	[Srgb( false )] Texture2D Cavity;
	[Srgb] Texture2D Emissive;
	[Srgb( false )] Texture2D Opacity;

	// A blend material's second layer ("_bm"), and the mask that blends it in with the mesh's vertex alpha or slope
	[Srgb] Texture2D Color2;
	[Srgb( false )] Texture2D Normal2;
	[Srgb( false )] Texture2D Gloss2;
	[Srgb] Texture2D Specular2;
	[Srgb( false )] Texture2D Occlusion2;
	[Srgb( false )] Texture2D LayerBlend;

	// What the emissive is multiplied by, and the height mask that cuts it off with the emissive's alpha. Its bytes: linear or sRGB
	[Srgb( false )] Texture2D EmissiveMultiply;

	// Water: what pushes its textures about, and the second normal map that ripples it
	[Srgb( false )] Texture2D Distortion;
	[Srgb( false )] Texture2D Ripple;

	// What colours each layer's albedo: fine grain, or a map of a region's colours seen from above
	[Srgb( false )] Texture2D Detail;
	[Srgb( false )] Texture2D Detail2;

	// Baked sky lightmap (rBSP lump 0x62): colour with an RGBM-style scale in alpha, and a world-space dominant direction
	// whose length is its strength. Decoded as the game's world shaders do.
	[Srgb( false )] Texture2D LightmapColor;
	[Srgb( false )] Texture2D LightmapDirection;
	[Sampler( Filter.Bilinear, Address.Clamp )] SamplerState LightmapSampler;

	// Real-time lights baked into the lightmap (rBSP lumps 0x69, 0x7A, 0x36): each texel lists up to four world lights with
	// their baked visibility, lit per pixel as the game's world shaders light their HardwareLight records. The sun stays
	// s&box's shadowed directional light, as it is the game's shadow-mapped sun.
	[Srgb( false )] Texture2D R2RealTimeLightIds;
	[Srgb( false )] Texture2D R2RealTimeLightVisibility;
	[Srgb( false )] Texture2D R2RealTimeLightVisibility23;
	[Srgb( false )] Texture2D R2WorldLights;

	[Feature, AlphaTest] bool AlphaTest;
	// Premultiplied, as Respawn's translucent materials blend (one, one minus source alpha); additive cards add (one, one)
	[Feature, Blend( BlendMode.Premultiplied )] bool Translucent;
	[Feature, Blend( BlendMode.Additive )] bool Additive;
	[Feature, TwoSided] bool DoubleSided;
	[Feature] bool Lightmap;
	// Decals lie on the surfaces they mark; Respawn biases their depth so they win, as Source's decals are
	[Feature, DepthBias] bool R2Decal;
	// Depth-blended: water, foam, waterfalls
	[Feature] bool R2Water;

	float3 SkyLightColor;
	float LightmapScale = 1;
	float UseColorAlpha;
	float R2AlphaReference = 0.5;
	float R2KeepBackNormals;                               // 1: both sides are lit by the mesh's normal as it is

	// The material's CBufUberStatic, used as its shader set's features say (MaterialLoader)
	float4 R2AlbedoTint = 1;                               // c_albedoTint, c_opacity
	float4 R2EmissiveTint = 1;                             // c_emissiveTint, c_useAlphaModulateEmissive
	float4 R2AlphaEdgeFade = float4( 0, 1, 1, 0 );         // exponent, inner, outer, enabled
	float3 R2AlphaDistanceFade = float3( 0, 1, 0 );        // scale, bias, enabled
	float4 R2UvRotScale = float4( 1, 0, 0, 1 );            // c_uv1RotScaleX, c_uv1RotScaleY
	float3 R2UvTranslate;                                  // c_uv1Translate, 1 when it's a scroll rate
	float R2WorldUv;                                       // 1: the transform takes the world position's xy (terrain)
	float R2LayerBlend;                                    // LayerBlendMode: 0 none, 1 vertex alpha, 2 z-up, 3 z-up normal-mapped
	float R2LayerClear;                                    // 1: no second layer, the blend fades the first out ("_b2t")
	float3 R2ZUpBlend = float3( 1, 0, 1 );                 // z-up blend's normal.z max and min, scale (c_zUpBlending*)
	float4 R2Layer2Tint = float4( 1, 1, 1, 0 );            // the second layer's albedo tint, c_layerBlendRamp
	float4 R2Layer2UvRotScale = float4( 1, 0, 0, 1 );      // where the second layer is sampled, as R2Uv*
	float3 R2Layer2UvTranslate;
	float R2Layer2WorldUv;
	float4 R2BlendUvRotScale = float4( 1, 0, 0, 1 );       // where the blend mask is sampled, as R2Uv*
	float3 R2BlendUvTranslate;
	float R2BlendWorldUv;
	float R2WaterDepthScale;                               // c_depthBlendScalar: opacity per unit of water
	float R2WaterVertexColor;                              // 1: the vertex colour is a factor of the albedo
	float3 R2WaterSpecular = 1;                            // a factor of the specular texture, or the colour without one
	float R2WaterDistorts;
	float R2WaterRipples;
	float4 R2DistortionUvRotScale = float4( 1, 0, 0, 1 );  // where the distortion is sampled, as R2Uv*
	float3 R2DistortionUvTranslate;
	float R2DistortionWorldUv;
	float4 R2NormalUvRotScale = float4( 1, 0, 0, 1 );      // where water's normal map is
	float3 R2NormalUvTranslate;
	float R2NormalWorldUv;
	float4 R2RippleUvRotScale = float4( 1, 0, 0, 1 );      // and its ripples
	float3 R2RippleUvTranslate;
	float R2RippleWorldUv;
	float4 R2UvPush;                                       // how far the distortion's red and green move each: u by xy, v by zw
	float4 R2NormalUvPush;
	float4 R2RippleUvPush;
	float R2EmissiveIsLinear;                              // 1: the emissive texture isn't sRGB
	float R2EmissiveFades;                                 // 1: the second layer covers it
	float4 R2EmissiveUvRotScale = float4( 1, 0, 0, 1 );    // where the emissive is sampled, as R2Uv*
	float3 R2EmissiveUvTranslate;
	float R2EmissiveWorldUv;
	float R2EmissiveMultiplyMode;                          // 0 none, 1 linear, 2 sRGB
	float4 R2EmissiveMultiplyUvRotScale = float4( 1, 0, 0, 1 );
	float3 R2EmissiveMultiplyUvTranslate;
	float R2EmissiveMultiplyWorldUv;
	float2 R2EmissiveMask;                                 // 0 none, 1 the multiply texture's alpha, 2 its red; c_L0_emissiveHeightFalloff
	float4 R2EmissiveHeightUvRotScale = float4( 1, 0, 0, 1 );  // where the emissive's alpha is sampled for the mask
	float3 R2EmissiveHeightUvTranslate;
	float R2EmissiveHeightWorldUv;
	float4 R2EmissiveMaskUvRotScale = float4( 1, 0, 0, 1 );    // where the multiply texture is
	float3 R2EmissiveMaskUvTranslate;
	float R2EmissiveMaskWorldUv;
	float R2DetailMode;                                    // 0 none, 1 twice a factor of the albedo, 2 an overlay on it
	float4 R2DetailUvRotScale = float4( 1, 0, 0, 1 );      // where the detail texture is sampled, as R2Uv*
	float3 R2DetailUvTranslate;
	float R2DetailWorldUv;
	float R2Detail2Mode;                                   // the second layer's
	float4 R2Detail2UvRotScale = float4( 1, 0, 0, 1 );
	float3 R2Detail2UvTranslate;
	float R2Detail2WorldUv;

	// A texture set's coordinates: the mesh UV, or for world-projected terrain the world position seen from above (its
	// meshes carry no texture UVs), through the shader's transform, scrolling with time for "Uv1at" shaders
	float2 MapUv( SurfaceInput<Varyings> i, float4 rotScale, float3 translate, float world )
	{
		float2 uv = world > 0.5 ? i.Position.xy : i.Uv;
		return float2( dot( uv, rotScale.xy ), dot( uv, rotScale.zw ) ) + translate.xy * ( translate.z > 0.5 ? i.Time : 1.0 );
	}

	// A BC5 tangent-space normal in the world, in the frame its texture set is laid on: the mesh's tangents, or for
	// world-projected terrain the world directions u and v grow in (the transform's inverse), laid onto the surface
	float3 WorldNormal( SurfaceInput<Varyings> i, float2 xy, float4 rotScale, float world )
	{
		// The tools' Source tangent space has positive Y down
		float3 tangentNormal = float3( xy.x, -xy.y, sqrt( saturate( 1.0 - dot( xy, xy ) ) ) );
		float3 tangentU = i.TangentU;
		float3 tangentV = i.TangentV;
		if ( world > 0.5 )
		{
			float det = rotScale.x * rotScale.w - rotScale.y * rotScale.z;
			float3 du = float3( rotScale.w, -rotScale.z, 0 ) / det;
			float3 dv = float3( -rotScale.y, rotScale.x, 0 ) / det;
			tangentU = du - i.Normal * dot( i.Normal, du );
			tangentV = dv - i.Normal * dot( i.Normal, dv );
		}
		return normalize( tangentNormal.x * normalize( tangentU ) + tangentNormal.y * normalize( tangentV ) + tangentNormal.z * i.Normal );
	}

	// A layer's albedo coloured by its detail texture, as the game's shaders do it: the texture's bytes as they are, less half
	// a step, are twice a factor of the albedo, or an overlay (multiply, or screen where no channel is under a half) on its
	// square root
	float3 Detailed( SurfaceInput<Varyings> i, float3 albedo, MaterialTexture2D texture, float mode, float4 rotScale, float3 translate, float world )
	{
		if ( mode < 0.5 )
			return albedo;
		float2 uv = MapUv( i, rotScale, translate, world );
		float3 detail;
		if ( world > 0.5 && ( kSampleWithGradients || i.Gradients ) )
		{
			// Sample would take the mesh UV's gradients, which say nothing about a map laid over the world
			float pixel = i.ViewDistance / max( i.ViewportSize.y, 1.0 );
			detail = i.SampleGrad( texture, uv, rotScale.xz * pixel, rotScale.yw * pixel ).rgb;
		}
		else
			detail = i.Sample( texture, uv ).rgb;
		detail = saturate( detail - 0.5 / 255.0 );
		if ( mode < 1.5 )
			return albedo * detail * 2.0;
		float3 root = sqrt( max( albedo, 0.0 ) );
		float3 overlaid = any( detail < 0.5 ) ? root * detail * 2.0 : 1.0 - 2.0 * ( 1.0 - detail ) * ( 1.0 - root );
		return overlaid * overlaid;
	}

	// The emissive, as the game's shaders do it (EmissiveUse in MaterialAsset.cs)
	float3 Glow( SurfaceInput<Varyings> i )
	{
		float3 glow = i.Sample( Emissive, MapUv( i, R2EmissiveUvRotScale, R2EmissiveUvTranslate, R2EmissiveWorldUv ) ).rgb;
		if ( R2EmissiveIsLinear > 0.5 )
			glow = SrgbLinearToGamma( glow );
		glow *= R2EmissiveTint.rgb;
		if ( R2EmissiveMultiplyMode > 0.5 )
		{
			float3 factor = i.Sample( EmissiveMultiply, MapUv( i, R2EmissiveMultiplyUvRotScale, R2EmissiveMultiplyUvTranslate, R2EmissiveMultiplyWorldUv ) ).rgb;
			glow *= R2EmissiveMultiplyMode > 1.5 ? SrgbGammaToLinear( factor ) : factor;
		}
		if ( R2EmissiveMask.x > 0.5 )
		{
			float height = i.Sample( Emissive, MapUv( i, R2EmissiveHeightUvRotScale, R2EmissiveHeightUvTranslate, R2EmissiveHeightWorldUv ) ).a;
			float4 mask = i.Sample( EmissiveMultiply, MapUv( i, R2EmissiveMaskUvRotScale, R2EmissiveMaskUvTranslate, R2EmissiveMaskWorldUv ) );
			float level = 1.0 - ( R2EmissiveMask.x > 1.5 ? mask.r : mask.a );
			float low = saturate( level - R2EmissiveMask.y );
			glow *= saturate( ( height - low ) / ( saturate( level + R2EmissiveMask.y ) + 1e-4 - low ) );
		}
		return glow;
	}

	float2 Pushed( float2 uv, float2 distortion, float4 push )
	{
		return uv + float2( dot( distortion, push.xy ), dot( distortion, push.zw ) );
	}

	// Water's normal: the normal map, with the ripples' slope added to its own where it has them
	float3 WaterNormal( SurfaceInput<Varyings> i, float2 distortion )
	{
		float2 xy = i.Sample( Normal, Pushed( MapUv( i, R2NormalUvRotScale, R2NormalUvTranslate, R2NormalWorldUv ), distortion, R2NormalUvPush ) ).rg * 2.0 - 1.0;
		if ( R2WaterRipples > 0.5 )
		{
			float2 ripple = i.Sample( Ripple, Pushed( MapUv( i, R2RippleUvRotScale, R2RippleUvTranslate, R2RippleWorldUv ), distortion, R2RippleUvPush ) ).rg * 2.0 - 1.0;
			float2 slope = ( xy + ripple ) * 1.4338;
			xy = slope * rsqrt( 1.0 + dot( slope, slope ) );
		}
		return WorldNormal( i, xy, R2NormalUvRotScale, R2NormalWorldUv );
	}

	// How much of the second layer shows, by the game's shaders' blend: a the vertex alpha or z-up strength, mask the blend
	// texture
	float LayerAmount( float a, float mask )
	{
		return saturate( a + R2Layer2Tint.w * ( mask + a - 1.0 ) );
	}

	// A z-up blend's strength where the surface's normal has this z
	float ZUpStrength( float z )
	{
		return saturate( ( z - R2ZUpBlend.y ) / ( R2ZUpBlend.x - R2ZUpBlend.y ) ) * R2ZUpBlend.z;
	}

	// The engine turns the normal over on back faces. Many of the game's shaders don't, plants' above all: their normals point
	// up, and turned over they'd light half the blades from the ground.
	SurfaceInput<Varyings> Facing( SurfaceInput<Varyings> i )
	{
		if ( R2KeepBackNormals > 0.5 && !i.FrontFace )
			i.Normal = -i.Normal;
		return i;
	}

	float TextureOpacity( SurfaceInput<Varyings> i, float2 uv, float colorAlpha )
	{
		return ( UseColorAlpha > 0.5 ? colorAlpha : 1.0 ) * i.Sample( Opacity, uv ).r * R2AlbedoTint.a;
	}

	// The uber shaders' alpha fades: by how edge-on the surface is seen, and by distance from the camera
	float AlphaFade( SurfaceInput<Varyings> i )
	{
		float fade = 1.0;
		float3 fromCamera = i.Position - i.Camera;
		float cameraDistance = length( fromCamera );
		if ( R2AlphaEdgeFade.w > 0.5 )
		{
			float edge = max( 1.0 - abs( dot( i.Normal, fromCamera / max( cameraDistance, 1e-4 ) ) ), 0.0 );
			fade *= max( lerp( R2AlphaEdgeFade.y, R2AlphaEdgeFade.z, pow( edge, R2AlphaEdgeFade.x ) ), 0.0 );
		}
		if ( R2AlphaDistanceFade.z > 0.5 )
			fade *= saturate( cameraDistance * R2AlphaDistanceFade.x + R2AlphaDistanceFade.y );
		return fade;
	}

	ApexRead Read( SurfaceInput<Varyings> i )
	{
		ApexRead r;
		// The material's UV transform; the emissive has its own
		r.Uv = MapUv( i, R2UvRotScale, R2UvTranslate, R2WorldUv );
		float2 distortion = 0;
		if ( R2Water && R2WaterDistorts > 0.5 )
		{
			distortion = i.Sample( Distortion, MapUv( i, R2DistortionUvRotScale, R2DistortionUvTranslate, R2DistortionWorldUv ) ).rg * 2.0 - 1.0;
			r.Uv = Pushed( r.Uv, distortion, R2UvPush );
		}
		float4 color = i.Sample( Color, r.Uv );
		color.rgb = Detailed( i, color.rgb, Detail, R2DetailMode, R2DetailUvRotScale, R2DetailUvTranslate, R2DetailWorldUv ) * R2AlbedoTint.rgb;
		float gloss = i.Sample( Gloss, r.Uv ).r;
		float3 specular = i.Sample( Specular, r.Uv ).rgb;
		r.Occlusion = i.Sample( Occlusion, r.Uv ).r * i.Sample( Cavity, r.Uv ).r;
		if ( R2Water )
			r.Normal = WaterNormal( i, distortion );
		else
			r.Normal = WorldNormal( i, i.Sample( Normal, r.Uv ).rg * 2.0 - 1.0, R2UvRotScale, R2WorldUv );
		r.Specular = specular * R2WaterSpecular;

		r.Emissive = Glow( i );

		// Blend materials mix a second layer over the first, every texture alike, or fade the first out
		float shown = saturate( i.Varyings.Color.a );
		if ( R2LayerBlend > 0.5 )
		{
			float mask = i.Sample( LayerBlend, MapUv( i, R2BlendUvRotScale, R2BlendUvTranslate, R2BlendWorldUv ) ).r;
			float2 uv2 = MapUv( i, R2Layer2UvRotScale, R2Layer2UvTranslate, R2Layer2WorldUv );
			float3 normal2 = WorldNormal( i, i.Sample( Normal2, uv2 ).rg * 2.0 - 1.0, R2Layer2UvRotScale, R2Layer2WorldUv );
			float blend = LayerAmount( R2LayerBlend > 1.5 ? ZUpStrength( normalize( i.Normal ).z ) : i.Varyings.Color.a, mask );
			if ( R2LayerBlend > 2.5 )
				blend = LayerAmount( ZUpStrength( lerp( r.Normal.z, R2LayerClear > 0.5 ? r.Normal.z : normal2.z, blend ) ), mask );
			if ( R2LayerClear > 0.5 )
			{
				shown = 1.0 - blend;
				blend = 0;
			}
			float3 color2 = Detailed( i, i.Sample( Color2, uv2 ).rgb, Detail2, R2Detail2Mode, R2Detail2UvRotScale, R2Detail2UvTranslate, R2Detail2WorldUv );
			color.rgb = lerp( color.rgb, color2 * R2Layer2Tint.rgb, blend );
			gloss = lerp( gloss, i.Sample( Gloss2, uv2 ).r, blend );
			specular = lerp( specular, i.Sample( Specular2, uv2 ).rgb, blend );
			r.Occlusion = lerp( r.Occlusion, i.Sample( Occlusion2, uv2 ).r, blend );
			r.Normal = normalize( lerp( r.Normal, normal2, blend ) );
			if ( R2EmissiveFades > 0.5 )
				r.Emissive *= 1.0 - blend;
		}
		float opacity = TextureOpacity( i, r.Uv, color.a );
		// A blended surface fades by its mesh's vertex alpha (the world's overlays) or its blend mask; opaque and cut-out ones
		// don't
		if ( Translucent || Additive )
			opacity *= shown;
		// Water is as opaque as it is deep: how far below its surface the scene behind it is
		if ( R2Water )
			opacity *= saturate( dot( i.Position - i.ScenePosition, i.Normal ) * R2WaterDepthScale );

		opacity *= AlphaFade( i );
		r.Opacity = opacity;
		r.EmissiveAlpha = R2EmissiveTint.w > 0.5 ? opacity : 1.0;

		// Specular/gloss to metal/roughness: a spec/gloss metal has bright specular over a dark albedo. Requiring both keeps
		// moderately shiny dielectrics (foliage, paint) out of the metal path.
		float albedoLuminance = dot( color.rgb, float3( 0.2126, 0.7152, 0.0722 ) );
		r.Metalness = saturate( ( max( specular.r, max( specular.g, specular.b ) ) - 0.25 ) / 0.35 ) * saturate( 1.5 - 3.0 * albedoLuminance );
		if ( R2Water )
		{
			// Its specular colour is used as it is instead
			r.Metalness = 0;
			if ( R2WaterVertexColor > 0.5 )
				color.rgb *= pow( saturate( i.Varyings.Color.rgb ), 2.2 );
		}
		r.Color = color.rgb;
		r.Roughness = saturate( 1.0 - gloss );
		r.Albedo = lerp( color.rgb, specular, r.Metalness );
		return r;
	}

	void Output( ApexRead r, inout SurfaceOutput o )
	{
		o.Albedo = r.Albedo;
		o.Normal = r.Normal;
		o.Roughness = r.Roughness;
		o.Metalness = r.Metalness;
		o.AmbientOcclusion = r.Occlusion;
		o.Emission = r.Emissive;
		o.Opacity = r.Opacity;
		o.AlphaTestReference = R2AlphaReference;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
#if S_MODE_DEPTH
		// Depth and shadow passes only take the alpha: a leaf's other textures would be read for nothing, for every leaf
		// over every shadow texel
		if ( !R2Water )
		{
			i = Facing( i );
			float2 uv = MapUv( i, R2UvRotScale, R2UvTranslate, R2WorldUv );
			o.Opacity = TextureOpacity( i, uv, i.Sample( Color, uv ).a ) * AlphaFade( i );
			o.AlphaTestReference = R2AlphaReference;
			return;
		}
#endif
		Output( Read( Facing( i ) ), o );
	}

	// The game's sky term: a dominant sky direction whose length is how much sky is seen. Its shaders have two
	// ways to read it, and the game's lighting mode picks this one on every map (the other is Titanfall 2's).
	float SkyVisibility( float3 normal, float3 direction )
	{
		float strength2 = dot( direction, direction );
		float facing = dot( normal, direction ) * rsqrt( max( strength2, 1e-8 ) );
		float side = 0.5 - ( 0.5 - facing * facing * ( 1.0 - strength2 ) - strength2 ) * max( strength2, 0.88992 );
		return saturate( ( max( strength2, max( facing, side ) ) + facing ) * strength2 * ( 1.0 - 0.5 * strength2 ) );
	}

	// One world light reaching a point, diffuse: the world and model shaders' HardwareLight evaluation. Its falloff is its
	// radius window (1 + linear x + quadratic x², x its distance over its radius) or, flagged, inverse-square windowed to
	// its radius; spots ramp linearly across their cone, squared by their exponent. Diffuse only: specular stays with
	// s&box's lights.
	float3 WorldLight( uint index, float3 positionWs, float3 normal )
	{
		float4 position = R2WorldLights.Load( int3( 0, index, 0 ) );
		float4 color = R2WorldLights.Load( int3( 1, index, 0 ) );
		uint kind = (uint)color.w;
		if ( kind & 4 )
			return 0;
		float4 spot = R2WorldLights.Load( int3( 2, index, 0 ) );
		float4 attenuation = R2WorldLights.Load( int3( 3, index, 0 ) );
		float3 toLight = position.xyz - positionWs;
		float distance2 = dot( toLight, toLight );
		float3 l = toLight * rsqrt( max( distance2, 1e-6 ) );
		float falloff;
		if ( kind & 1 )
		{
			float window = max( 1.0 - ( attenuation.w * distance2 ) * ( attenuation.w * distance2 ), 0.0 );
			falloff = window * window / ( distance2 + 1.0 );
		}
		else
		{
			float x2 = saturate( max( distance2 * position.w * position.w, attenuation.w ) );
			falloff = 1.0 + attenuation.y * sqrt( x2 ) + attenuation.z * x2;
		}
		if ( kind & 2 )
		{
			float cone = saturate( spot.w + dot( spot.xyz, l ) );
			falloff *= lerp( cone, cone * cone, attenuation.x );
		}
		return color.rgb * max( falloff, 0.0 ) * saturate( dot( normal, l ) );
	}

	// The world shader's real-time light loop over a texel's (up to) four lights, resolved to world light indices when the
	// map loads (65535 for none), each scaled by its baked visibility
	float3 RealTimeLights( float3 positionWs, float3 normal, float2 lightmapUv )
	{
		uint2 size = R2RealTimeLightIds.Size();
		if ( size.x <= 1 )
			return 0; // a page without real-time lights keeps the default texture
		int2 texel = int2( lightmapUv * float2( size ) );
		uint4 indices = (uint4)round( R2RealTimeLightIds.Load( int3( texel, 0 ) ) * 65535.0 );
		// Apex stores the four visibilities as two BC5 textures, slots 0 and 1 then 2 and 3 (Titanfall 2: one RGBA8)
		float4 visibility = float4( R2RealTimeLightVisibility.SampleLevel( LightmapSampler, lightmapUv, 0 ).rg,
			R2RealTimeLightVisibility23.SampleLevel( LightmapSampler, lightmapUv, 0 ).rg );
		float3 total = 0;
		[unroll]
		for ( int slot = 0; slot < 4; slot++ )
		{
			if ( indices[slot] != 65535 )
				total += WorldLight( indices[slot], positionWs, normal ) * visibility[slot];
		}
		return total;
	}

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
#if PROGRAM != VFX_PROGRAM_VS
		i = Facing( i );
		ApexRead r = Read( i );
		Output( r, o );
		// The engine tests an opaque material's alpha after Shade; a blended one keeps its alpha, so it's tested here
		if ( AlphaTest && ( Translucent || Additive ) )
			clip( r.Opacity - R2AlphaReference );
		bool fog = lighting.FogEnabled();

		if ( Additive )
		{
			// Godrays, glows and atmosphere cards: unlit, added to the frame, faded by the fog in front of them
			float transmittance = fog ? Fog::Transmittance( i.Position, i.ScreenPosition.xy ) : 1.0;
			return float4( ( r.Color * r.Opacity + r.Emissive * r.EmissiveAlpha ) * transmittance, 1.0 );
		}

		float3 indirect = 0;
		if ( Lightmap )
		{
			float4 baked = LightmapColor.Sample( LightmapSampler, i.Uv2 );
			float3 direction = LightmapDirection.Sample( LightmapSampler, i.Uv2 ).rgb * 2.007874 - 1.0;
			indirect = baked.rgb * ( baked.a * 3.984375 + 0.015625 ) * saturate( dot( o.Normal, i.Normal ) )
				+ SkyLightColor * SkyVisibility( o.Normal, direction );
			o.Emission += o.Albedo * ( 1.0 - o.Metalness ) * RealTimeLights( i.Position, o.Normal, i.Uv2 ) * LightmapScale;
		}

		o = lighting.ApplyDecals( o );
		SurfaceLight light;
		if ( R2Water )
			light = lighting.LightMaterialWithSpecular( o, r.Specular );
		else
			light = lighting.LightMaterial( o );
		// The baked lighting replaces the engine's ambient term; the sun stays a dynamic light
		if ( Lightmap )
		{
			light.IndirectDiffuse = indirect * LightmapScale;
			// The game scales a cubemap's reflection by the light baked where it's seen over that where it was taken. Without the
			// latter the open sky stands in, so water in a canyon's shade doesn't shine as if it lay under all of it.
			if ( R2Water )
			{
				float3 luminance = float3( 0.2126, 0.7152, 0.0722 );
				light.IndirectSpecular *= saturate( dot( indirect, luminance ) / max( dot( SkyLightColor, luminance ), 1e-4 ) );
			}
		}
		float3 color = light.Color( o );
		if ( fog )
			color = Fog::Apply( i.Position, i.ScreenPosition.xy, color );
		// Solid unless blended or cut out: some opaque materials have an opacity mask they don't use
		return float4( Translucent ? color * o.Opacity : color, Translucent || AlphaTest ? o.Opacity : 1.0 );
#else
		return 0;
#endif
	}
}
