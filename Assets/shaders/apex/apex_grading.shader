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

// Where the highlights start to roll off. The game sets it at run time, so this is a choice, not its value.
static const float Shoulder = 0.5;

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

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	float4 source = ColorBuffer.SampleLevel( g_sBilinearClamp, i.Uv, 0 );
	float3 color = max( source.rgb * g_flToneMapScalarLinear, 0 );

	// Brighter than the table reaches: scaled into it, so the hue holds.
	color *= PqRange / max( max( color.r, max( color.g, color.b ) ), PqRange );
	float3 uvw = LinearToPq( color ) * GradingUvTransform.x + GradingUvTransform.y;
	color = PqToLinear( g_tGradingVolume.SampleLevel( g_sBilinearClamp, uvw, 0 ).rgb );

	// The tables already hold the game's filmic toe and contrast, and reach the 10,000 nits of an HDR display. What's left
	// is to roll the highlights off to this display's white: linear up to Shoulder, then exponentially to 1, by the
	// brightest channel so the hue holds (the grading pass's tone curve 4).
	float peak = max( max( color.r, max( color.g, color.b ) ), 1e-6 );
	float rolled = Shoulder + ( 1 - Shoulder ) * ( 1 - exp( ( Shoulder - peak ) / ( 1 - Shoulder ) ) );
	color *= ( peak < Shoulder ? peak : rolled ) / peak;
	return float4( color, source.a );
}
