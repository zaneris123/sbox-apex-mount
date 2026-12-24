// HEADER: Description = "Apex Legends color correction and highlight roll-off";

#include "sbox/pass.slangh"
Mode( Default );
Mode( Forward );

#include "sbox/post/shared.slangh"
#include "sbox/post/common.slangh"

struct VertexInput
{
	float3 Position : POSITION < Semantic( PosXyz ); >;
	float2 Uv : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PixelInput
{
	float4 Position : SV_Position;
	float2 Uv : TEXCOORD0;
};

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
	PixelInput o;
	o.Position = float4( i.Position.xy, 0, 1 );
	o.Uv = i.Uv;
	return o;
}

Texture2D ColorBuffer < Attribute( "ColorBuffer" ); SrgbRead( true ); >;
Texture3D g_tGradingVolume < SrgbRead( false ); >;
float2 GradingUvTransform;

// The table is indexed by, and holds, SMPTE ST 2084 (PQ) values, with a scene brightness of 1 at 100 nits.
static const float PqM1 = 0.1593017578125, PqM2 = 78.84375, PqC1 = 0.8359375, PqC2 = 18.8515625, PqC3 = 18.6875;
static const float PqRange = 100; // 10,000 nits

// Where the highlights start to roll off (mat_debug_tonemapping_linear_segment_end, as the game's lighting mode sets it)
static const float Shoulder = 0.35;

// Linear Rec. 709 to cone responses, and those, PQ coded, to intensity and two color differences (ICtCp unscaled)
static const float3x3 RgbToLms = { 0.295752913, 0.623106062, 0.0811744183, 0.156138912, 0.727274954, 0.116519533, 0.0350881591, 0.156604961, 0.808322966 };
static const float3x3 LmsToRgb = { 6.17229366, -5.31988907, 0.147047371, -1.32321072, 2.55957365, -0.236090541, -0.0115710618, -0.264937162, 1.27648628 };
static const float3x3 LmsToIcp = { 0.5, 0.5, 0, 1.6137, -3.3234, 1.7097, 4.3781, -4.2455, -0.1325 };
static const float3x3 IcpToLms = { 1, 0.009, 0.111, 1, -0.009, -0.111, 1, 0.56, -0.321 };

float3 LinearToPq( float3 color )
{
	float3 p = pow( color / PqRange, PqM1 );
	return pow( ( PqC1 + PqC2 * p ) / ( 1 + PqC3 * p ), PqM2 );
}

float3 PqToLinear( float3 pq )
{
	float3 p = pow( pq, 1 / PqM2 );
	return pow( max( p - PqC1, 0 ) / ( PqC2 - PqC3 * p ), 1 / PqM1 ) * PqRange;
}

float3 ToIcp( float3 color )
{
	return mul( LmsToIcp, LinearToPq( max( mul( RgbToLms, color ), 0 ) ) );
}

float3 FromIcp( float3 icp )
{
	return clamp( mul( LmsToRgb, PqToLinear( max( mul( IcpToLms, icp ), 0 ) ) ), 0, PqRange );
}

// Linear up to Shoulder, then exponentially to 1
float3 RollOff( float3 x )
{
	return x < Shoulder ? x : Shoulder + ( 1 - Shoulder ) * ( 1 - exp( ( Shoulder - x ) / ( 1 - Shoulder ) ) );
}

// The grading pass's tone curve 5, the game's default: highlights lose color as they brighten, roll off partly by channel and
// partly by the brightest one, and get some of their hue back.
float3 ToneCurve( float3 color )
{
	float3 source = ToIcp( color );
	float keep = pow( smoothstep( 0, 1, ( 1 - source.x ) / 0.7 ), 1.3 );
	float3 pale = FromIcp( float3( source.x, source.yz * keep ) );
	float peak = max( max( pale.r, max( pale.g, pale.b ) ), 1e-6 );
	float3 rolled = ToIcp( lerp( RollOff( pale ), pale * ( RollOff( peak ).x / peak ), 0.6 ) );
	rolled.yz = lerp( rolled.yz, rolled.x * source.yz / max( source.x, 0.001 ), 0.3 * smoothstep( 0, 1, 2 * ( 1 - source.x ) ) );
	return FromIcp( rolled );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float4 source = ColorBuffer.SampleLevel( g_sBilinearClamp, i.Uv, 0 );
	float3 color = max( source.rgb * g_flToneMapScalarLinear, 0 );

	// Brighter than the table reaches: scaled into it, so the hue holds.
	color *= PqRange / max( max( color.r, max( color.g, color.b ) ), PqRange );
	float3 uvw = LinearToPq( color ) * GradingUvTransform.x + GradingUvTransform.y;
	color = PqToLinear( g_tGradingVolume.SampleLevel( g_sBilinearClamp, uvw, 0 ).rgb );

	// The tables already hold the game's filmic toe and contrast, and reach the 10,000 nits of an HDR display. What's left
	// is to bring the highlights down to this display's white.
	return float4( ToneCurve( color ), source.a );
}
