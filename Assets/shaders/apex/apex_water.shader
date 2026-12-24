// Apex Legends open water (the shader set of its ocean materials): waves that roll the way the map says, foam, refraction and
// absorption by depth, and reflections. The parameters are the material's constants (CBufWaterStatic) by their own names.
// Two things of the game's aren't in its data, as it simulates them while it runs: small waves' heights, which are left out,
// and their normals, which the material's own normal map stands in for. Lit by the scene.
import sbox.surface.v1;

#include "sbox/engine.slangh"

public struct WaterVaryings
{
	public float2 WaveUv;          // where the waves' direction and strength are in WaveParam
}

// How the waves roll at a point
struct WaterWave
{
	float2 Direction;              // sine and minus cosine of the direction's angle
	float Strength;
	float2 Uv;                     // where the wave textures are sampled
	float Along;                   // how far along the waves the point is
}

[VertexLayout( VertexLayout.Common ), Translucent, NoDepthWrite, ShaderFlag( "translucent" ), ShaderFlag( "DoNotCastShadows" ),
	ShaderFlag( "AnimatesVertices" ), ShaderFlag( "bWantsFBCopyTexture" )]
public struct ApexWater : ISurface
{
	typealias Varyings = WaterVaryings;

	[Feature, TwoSided] bool DoubleSided;

	// Of the whole of the water, seen from above
	[Srgb( false )] Texture2D WaterScatter;                // the colour the water lets through
	[Srgb( false )] Texture2D Mask;                        // how opaque it is, the waves' strength, the shore's foam
	[Srgb] Texture2D WaterDetailCol;
	// Along the waves
	[Srgb( false )] Texture2D WaveDisplace;                // height, and the strength's variation
	[Srgb] Texture2D WaveAlbedo;
	[Srgb( false )] Texture2D WaveNormal;
	[Srgb( false )] Texture2D WaveGloss;
	[Srgb( false )] Texture2D UvDistortion;
	// Over the world
	[Srgb( false )] Texture2D UvDistortion2;
	[Srgb] Texture2D FoamAlbedo;
	[Srgb( false )] Texture2D FoamNormal;
	[Srgb( false )] Texture2D FoamHeight;
	[Srgb( false )] Texture2D WaterDetailNrm;
	[Srgb( false )] Texture2D Caustics;
	// The map's: the waves' direction in red, their strength in green
	[Srgb( false )] Texture2D WaveParam;

	[Engine( EngineResource.FrameBufferCopy )] Texture2D Background;
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState WrapSampler;
	[Sampler( Filter.Bilinear, Address.Clamp )] SamplerState ClampSampler;

	float LightScale = 1;                                  // the scene's light for the game's
	float3 WaterMaskWorld = float3( 0, 0, 0 );             // where the textures of the whole start, and one over their size
	float WaveSpeed;
	float WaveScale;

	float RefractScale;
	float SkylightScale;
	float2 DisplacementFoamMinMax = float2( 0, 1 );
	float WorldUVScale;
	float2 WaterDepthMinMax;
	float2 UvDetailNrmTranslate;
	float2 UvDetailNrmRotScaleX;
	float2 UvDetailNrmRotScaleY;
	float2 UvFoamTranslate;
	float2 UvFoamRotScaleX;
	float2 UvFoamRotScaleY;
	float FoamSpecColMul;
	float EdgeBlendDepth = 1;
	float2 SkyBlendOffset;
	float2 SkyBlendMinMaxSqr = float2( 1e20, 2e20 );
	float2 CausticFadeMinMax = float2( 0, 1 );
	float CausticDistortionScale;
	float CausticUVScale;
	float2 WaveModUVScale;
	float2 UvDistortionIntensity;
	float2 UvDistortion2Intensity;
	float2 UvDistortionScale;
	float2 UvDistortion2Scale;
	float2 UvDistortionPan;
	float2 UvDistortion2Pan;
	float WaveModSpeed;
	float WaveDisplaceScale;
	float FoamWakeDistortScale;
	float2 FoamHeightMaskTranslate;
	float FoamHeightMaskScale;
	float ScatterStrength;
	float SwellDisplacement;
	float2 DetailNormalFadeDist = float2( 0, 1 );
	float SwellUVCentre;
	float WaveSpec;
	float FoamHeightBlendRamp = 1;
	float FoamOverlayDesaturate;
	float2 FoamHeightUVScale = 1;
	float SwellPullStrength;
	float WaveWakeDragScale = 1;

	float2 MaskUv( float2 position )
	{
		return 1.0 - ( position.yx - WaterMaskWorld.yx ) * WaterMaskWorld.z;
	}

	// distortion: UvDistortion at DistortionUv
	float2 DistortionUv( float2 position, float2 direction, float time )
	{
		return ( time * UvDistortionPan + Rolled( position, direction ) ) * UvDistortionScale;
	}

	// A position turned to the waves: along them, and across
	float2 Rolled( float2 position, float2 direction )
	{
		return float2( position.x * direction.y - position.y * direction.x, position.x * direction.x + position.y * direction.y );
	}

	float2 DirectionOf( float param )
	{
		float angle = param * 6.2831853;
		return float2( sin( angle ), -cos( angle ) );
	}

	WaterWave WaveAt( float2 position, float2 direction, float strength, float2 distortion, float time )
	{
		WaterWave w;
		w.Direction = direction;
		w.Strength = strength;
		float2 rolled = Rolled( position, direction );
		w.Along = rolled.x;
		w.Uv = ( rolled + ( distortion * 2.0 - 1.0 ) * UvDistortionIntensity + float2( time * WaveSpeed, 0 ) ) * WaveScale;
		return w;
	}

	float2 ModUv( float2 position, float2 direction, float time )
	{
		return ( Rolled( position, direction ) + float2( time * WaveModSpeed, 0 ) ) * WaveModUVScale;
	}

	public void Vertex( inout WorldVertexInput v, inout Varyings varyings )
	{
		varyings.WaveUv = v.Uv;
		float2 position = v.Position.xy;
		float2 param = WaveParam.SampleLevel( ClampSampler, v.Uv, 0 ).rg;
		float strength = param.y * Mask.SampleLevel( WrapSampler, MaskUv( position ), 0 ).g;
		if ( strength <= 0.0 )
			return;
		float2 direction = DirectionOf( param.x );
		float2 distortion = UvDistortion.SampleLevel( WrapSampler, DistortionUv( position, direction, v.Time ), 0 ).rg;
		WaterWave w = WaveAt( position, direction, strength, distortion, v.Time );
		float swell = SwellDisplacement * ( sin( frac( SwellUVCentre + w.Uv.x ) * 6.2831853 ) - 1.0 );
		float rise = WaveDisplace.SampleLevel( WrapSampler, ModUv( position, direction, v.Time ), 0 ).g * WaveDisplaceScale
			* WaveDisplace.SampleLevel( WrapSampler, w.Uv, 0 ).r;
		v.Position.z += strength * ( swell + rise );
	}

	// The game's normal maps hold slopes
	float2 Slope( float2 texel )
	{
		return ( texel * 2.86766 - 1.43945 ) / 1.43945;
	}

	// Stands in for the normals of the game's simulated small waves: the material's normal map at their size, twice, one
	// turned and rolling across the other
	float3 Ripples( SurfaceInput<Varyings> i, float2 position, float scale )
	{
		float2 a = Slope( i.Sample( WaterDetailNrm, ( position + i.Time * UvDetailNrmTranslate ) * scale, WrapSampler ).rg );
		float2 b = Slope( i.Sample( WaterDetailNrm, ( float2( position.y, -position.x ) + i.Time * UvDetailNrmTranslate ) * scale, WrapSampler ).rg );
		return normalize( float3( 0.5 * ( a + float2( -b.y, b.x ) ), 1.0 ) );
	}

	float3 Overlay( float3 over, float3 color )
	{
		return any( over < 0.5 ) ? 2.0 * over * color : 1.0 - 2.0 * ( 1.0 - over ) * ( 1.0 - color );
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		o.Albedo = 0;
		o.Normal = float3( 0, 0, 1 );
		o.Roughness = 0.04;
	}

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
		float2 position = i.Position.xy;
		float time = i.Time;
		float range = length( i.Position - i.Camera );
		float2 maskUv = MaskUv( position );
		float4 mask = i.Sample( Mask, maskUv, WrapSampler );
		float2 param = WaveParam.SampleLevel( ClampSampler, i.Varyings.WaveUv, 0 ).rg;
		float2 direction = DirectionOf( param.x );
		float2 distortion = i.Sample( UvDistortion, DistortionUv( position, direction, time ), WrapSampler ).rg;
		WaterWave w = WaveAt( position, direction, param.y * mask.g, distortion, time );

		// The swell pulls the surface to and fro
		float pull = SwellPullStrength * w.Strength * ( 2.0 * sin( frac( ( time * WaveSpeed + w.Along ) * WaveScale + SwellUVCentre ) * 6.2831853 ) - 1.0 );
		float2 pulled = position + pull * float2( direction.y, -direction.x );
		float3 ripple = Ripples( i, pulled, WorldUVScale );
		float3 flat = normalize( float3( ripple.xy, ripple.z + min( max( range - 300.0, 0.0 ) * 0.003, 3.0 ) ) );

		// What's under the water, bent
		float surfaceDepth = dot( i.Position - i.Camera, i.CameraDirection );
		float3 behind = lighting.ScenePosition( i.ScreenPosition.xy );
		float depth = dot( behind - i.Camera, i.CameraDirection ) - surfaceDepth;
		float edge = smoothstep( 0.0, 1.0, saturate( depth / EdgeBlendDepth ) );
		float2 bend = flat.xy * ( RefractScale * saturate( 1.0 - range * 0.001 ) * ( saturate( depth * 0.0333333 ) * 0.9 + 0.1 ) );
		float2 uv = clamp( i.ScreenUv + bend, 0.0, 1.0 - 0.5 / i.ViewportSize );
		float3 through = lighting.ScenePosition( i.ViewportOffset + uv * i.ViewportSize );
		float throughDepth = dot( through - i.Camera, i.CameraDirection ) - surfaceDepth;
		if ( throughDepth < 0.0 )
		{
			uv = i.ScreenUv;
			through = behind;
			throughDepth = depth;
		}
		float3 under = Background.SampleLevel( ClampSampler, uv * i.FrameBufferUvScale, 0 ).rgb / LightScale;
		float2 causticUv = through.xy * CausticUVScale + CausticDistortionScale * Ripples( i, through.xy, 0.5 * WorldUVScale ).xy;
		float causticFade = 1.0 - smoothstep( 0.0, 1.0, saturate( ( range - CausticFadeMinMax.x ) / ( CausticFadeMinMax.y - CausticFadeMinMax.x ) ) );
		under *= max( causticFade * ( 0.75 + 0.25 * Caustics.SampleLevel( WrapSampler, causticUv, 0 ).r ), 0.75 );

		// What the water takes from it, by depth in metres
		float4 scatter = i.Sample( WaterScatter, maskUv, WrapSampler );
		float metres = WaterDepthMinMax.x + min( max( throughDepth, 0.0 ) * 0.0254, 50.0 ) + ( WaterDepthMinMax.y - WaterDepthMinMax.x ) * mask.r;
		under *= exp( -metres * max( ScatterStrength * scatter.a, 1.0 ) * ( 1.0 - scatter.rgb ) );
		float3 detail = i.Sample( WaterDetailCol, maskUv, WrapSampler ).rgb;
		float3 body = lerp( under, SkylightScale * detail, mask.r );

		// Far off, and where it's opaque, the material's normal map takes over
		float2 detailAt = position + time * UvDetailNrmTranslate;
		float3 detailNormal = float3( Slope( i.Sample( WaterDetailNrm, float2( dot( detailAt, UvDetailNrmRotScaleX ), dot( detailAt, UvDetailNrmRotScaleY ) ), WrapSampler ).rg ), 1.0 ) * 1.43945;
		float detailAmount = max( smoothstep( 0.0, 1.0, saturate( ( range - DetailNormalFadeDist.x ) / ( DetailNormalFadeDist.y - DetailNormalFadeDist.x ) ) ), mask.r * 0.5 );

		// The surface: the sun's glint, and the surroundings reflected, never from below the horizon
		o.Albedo = 0;
		o.Metalness = 0;
		o.Roughness = 0.04;
		o.Normal = normalize( lerp( ripple, detailNormal, detailAmount ) );
		SurfaceLight glint = lighting.LightMaterialWithSpecular( o, saturate( body ) );
		float3 mirror = normalize( lerp( flat, detailNormal, detailAmount ) );
		float facing = saturate( dot( mirror, i.View ) );
		float3 reflected = reflect( -i.View, mirror );
		reflected.z = max( reflected.z, 0.0 );
		float3 between = reflected + i.View;
		mirror = dot( between, between ) > 1e-6 ? normalize( between ) : mirror;
		float3 color = body * LightScale + glint.Specular
			+ lighting.Environment( mirror, o.Roughness ) * lerp( saturate( body ), 1.0, pow( 1.0 - facing, 5.0 ) );

		// The foam on the waves' crests, and on the shore and in their wake
		if ( w.Strength + mask.b > 0.0 )
		{
			float modulated = i.Sample( WaveDisplace, ModUv( position, direction, time ), WrapSampler ).g * w.Strength;
			float rise = i.Sample( WaveDisplace, w.Uv, WrapSampler ).r * modulated * WaveDisplaceScale;
			float crest = smoothstep( 0.0, 1.0, saturate( ( rise - DisplacementFoamMinMax.x ) / ( DisplacementFoamMinMax.y - DisplacementFoamMinMax.x ) ) );
			float phase = frac( SwellUVCentre + w.Uv.x );
			float wake = modulated * ( 1.0 - phase - ( phase < 0.1 ? 1.0 - phase * 10.0 : 0.0 ) );

			float2 push = i.Sample( UvDistortion2, ( time * UvDistortion2Pan + pulled ) * UvDistortion2Scale, WrapSampler ).rg * 2.0 - 1.0;
			float2 foamAt = UvFoamTranslate + pulled + UvDistortion2Intensity * max( 1.0, FoamWakeDistortScale * wake ) * push;
			float2 foamUv = float2( dot( foamAt, UvFoamRotScaleX ), dot( foamAt, UvFoamRotScaleY ) );
			float patches = i.Sample( FoamHeight, ( time * FoamHeightMaskTranslate + pulled ) * FoamHeightMaskScale, WrapSampler ).b
				* max( mask.b, pow( abs( wake ), WaveWakeDragScale ) );
			float height = saturate( i.Sample( FoamHeight, foamUv * FoamHeightUVScale, WrapSampler ).r );
			float coverage = max( crest, saturate( patches - FoamHeightBlendRamp + FoamHeightBlendRamp * ( height + patches ) ) );

			float3 tone = lerp( detail, dot( detail, float3( 0.2126, 0.7152, 0.0722 ) ), FoamOverlayDesaturate );
			o.Albedo = lerp( Overlay( i.Sample( FoamAlbedo, foamUv, WrapSampler ).rgb, tone ), Overlay( i.Sample( WaveAlbedo, w.Uv, WrapSampler ).rgb, tone ), crest );
			o.Normal = normalize( lerp( normalize( float3( Slope( i.Sample( FoamNormal, foamUv, WrapSampler ).rg ), 1.0 ) ),
				normalize( float3( Slope( i.Sample( WaveNormal, w.Uv, WrapSampler ).rg ), 1.0 ) ), crest ) );
			o.Roughness = max( 1.0 - lerp( i.Sample( FoamHeight, foamUv, WrapSampler ).g, i.Sample( WaveGloss, w.Uv, WrapSampler ).r, crest ), 0.04 );
			if ( coverage > 0.004 )
				color = lerp( color, lighting.LightMaterialWithSpecular( o, lerp( FoamSpecColMul, WaveSpec, crest ) ).Color( o ), coverage );
		}
		if ( lighting.FogEnabled() )
			color = lighting.VolumetricFog( lighting.Fog( color ) );

		// Into the shore, and into the sky at the water's far edge
		float2 offCentre = position - SkyBlendOffset;
		float far = smoothstep( 0.0, 1.0, saturate( ( dot( offCentre, offCentre ) - SkyBlendMinMaxSqr.x ) / ( SkyBlendMinMaxSqr.y - SkyBlendMinMaxSqr.x ) ) );
		o.Opacity = edge * ( 1.0 - far );
		return float4( color, o.Opacity );
	}
}
