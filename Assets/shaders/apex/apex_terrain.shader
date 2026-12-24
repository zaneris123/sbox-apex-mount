// Apex Legends terrain: up to four of a map's ground layers, mixed per pixel as the game's own shaders mix them (the
// compute shaders of startup_runtime_virtual_texture.rpak, which draw the ground into a virtual texture). Lit by the scene.
import sbox.surface.v1;

#include "sbox/engine.slangh"

// The mesh's UV is where the layers are sampled: the world position over 256, v growing southwards
[VertexLayout( VertexLayout.Common )]
public struct ApexTerrain : ISurface
{
	// A layer's three textures, all linear: albedo (or what LayerColors turns into it), its normal's slope along u in alpha;
	// gloss in blue, the slope along v in alpha; specular colour, and height in alpha, which is its occlusion too
	[Srgb( false )] Texture2D Color0;
	[Srgb( false )] Texture2D Gloss0;
	[Srgb( false )] Texture2D Height0;
	[Srgb( false )] Texture2D Color1;
	[Srgb( false )] Texture2D Gloss1;
	[Srgb( false )] Texture2D Height1;
	[Srgb( false )] Texture2D Color2;
	[Srgb( false )] Texture2D Gloss2;
	[Srgb( false )] Texture2D Height2;
	[Srgb( false )] Texture2D Color3;
	[Srgb( false )] Texture2D Gloss3;
	[Srgb( false )] Texture2D Height3;

	// A row for each layer: the square root of the albedo for each value of its colour texture
	[Srgb( false )] Texture2D LayerColors;
	[Sampler( Filter.Bilinear, Address.Clamp )] SamplerState LayerColorSampler;

	// Which layers each cell has (TerrainLayers in MapAsset.Terrain.cs), two by two texels for every four by four cells
	[Srgb( false )] Texture2D CellLayers;
	// How much a cell has of its first and second; the third has the rest
	[Srgb( false )] Texture2D CellWeights;

	float4 R2TerrainCells;                 // the terrain's corner, and cells per unit
	float4 R2TerrainLayers = 255;          // the material's layers in rising order, 255 for none
	float4 R2TerrainRamp;                  // how sharply each layer's height cuts it off
	float4 R2TerrainMidpoint = 0.5;

	uint4 CellWord( int2 cell, int word )
	{
		return (uint4)round( CellLayers.Load( int3( ( cell >> 2 ) * 2 + int2( word & 1, word >> 1 ), 0 ) ) * 255.0 );
	}

	// How much a cell has of each of the material's layers
	float4 WeightsOf( int2 cell )
	{
		int index = ( cell.y & 3 ) * 4 + ( cell.x & 3 );
		uint4 bits = CellWord( cell, index / 6 );
		uint has = ( bits.x | bits.y << 8 | bits.z << 16 | bits.w << 24 ) >> ( index % 6 * 5 );
		uint4 layers = CellWord( cell, 3 );
		uint fifth = CellWord( cell, 2 ).w;
		float2 stored = CellWeights.Load( int3( cell, 0 ) ).rg;
		float3 weights = float3( stored, saturate( 1.0 - stored.x - stored.y ) );

		float4 total = 0;
		int count = 0;
		[unroll]
		for ( int i = 0; i < 5; i++ )
		{
			if ( ( has >> i & 1 ) == 0 || count > 2 )
				continue;
			float layer = float( i < 4 ? layers[i] : fifth );
			total += ( abs( R2TerrainLayers - layer ) < 0.5 ? 1.0 : 0.0 ) * weights[count++];
		}
		return total;
	}

	// The cells' weights, blended between their centres
	float4 Weights( float2 position )
	{
		int2 size = int2( CellWeights.Size() );
		float2 at = ( position - R2TerrainCells.xy ) * R2TerrainCells.zw - 0.5;
		int2 low = int2( floor( at ) );
		float2 f = at - floor( at );
		int2 a = clamp( low, 0, size - 1 );
		int2 b = clamp( low + 1, 0, size - 1 );
		return lerp( lerp( WeightsOf( a ), WeightsOf( int2( b.x, a.y ) ), f.x ), lerp( WeightsOf( int2( a.x, b.y ) ), WeightsOf( b ), f.x ), f.y );
	}

	float3 LayerColor( float3 stored, float layer )
	{
		float3 u = ( stored * 255.0 + 0.5 ) / 256.0;
		float v = ( layer + 0.5 ) / float( LayerColors.Size().y );
		float3 root = float3( LayerColors.SampleLevel( LayerColorSampler, float2( u.x, v ), 0 ).r,
			LayerColors.SampleLevel( LayerColorSampler, float2( u.y, v ), 0 ).g,
			LayerColors.SampleLevel( LayerColorSampler, float2( u.z, v ), 0 ).b );
		return root * root;
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		MaterialTexture2D colors[4] = { Color0, Color1, Color2, Color3 };
		MaterialTexture2D glosses[4] = { Gloss0, Gloss1, Gloss2, Gloss3 };
		MaterialTexture2D heights[4] = { Height0, Height1, Height2, Height3 };

		float4 weights = Weights( i.Position.xy );
		float sum = dot( weights, 1.0 );
		weights = sum > 0.0 ? weights / sum : float4( 1, 0, 0, 0 );

		// From the last layer to the first, each takes what its weight and height give it of what's left
		float left = 1.0;
		float total = 0;
		float3 albedo = 0;
		float2 slope = 0;
		float gloss = 0;
		float occlusion = 0;
		[unroll]
		for ( int k = 3; k >= 0; k-- )
		{
			float weight = weights[k];
			if ( weight <= 0.0 || left <= 0.0 )
				continue;
			float height = i.SampleGrad( heights[k], i.Uv, i.UvDdx, i.UvDdy ).a;
			float part = left;
			if ( weight < 0.999 )
			{
				float low = saturate( 1.0 - weight * 4.0 );
				float raised = height * ( 1.0 - low * low * low * low );
				part *= saturate( weight + R2TerrainRamp[k] * ( weight - R2TerrainMidpoint[k] + raised ) );
			}
			if ( part <= 0.0 )
				continue;
			left = saturate( left - part );
			total += part;

			float4 color = i.SampleGrad( colors[k], i.Uv, i.UvDdx, i.UvDdy );
			float4 shine = i.SampleGrad( glosses[k], i.Uv, i.UvDdx, i.UvDdy );
			albedo += part * LayerColor( color.rgb, R2TerrainLayers[k] );
			slope += part * float2( color.a, shine.a );
			gloss += part * shine.b;
			occlusion += part * height;
		}
		if ( total > 0.0 )
		{
			float share = 1.0 / total;
			albedo *= share;
			slope = ( slope * share - 128.0 / 255.0 ) * 2.8676;
			gloss *= share;
			occlusion *= share;
		}
		else
		{
			albedo = 0.2;
			occlusion = 1.0;
		}

		o.Albedo = albedo;
		// The slopes tilt the surface along the world's x, and its y turned about
		o.Normal = normalize( i.Normal + slope.x * float3( 1, 0, 0 ) - slope.y * float3( 0, i.Normal.z, -i.Normal.y ) );
		o.Roughness = saturate( 1.0 - gloss );
		o.Metalness = 0;
		// Stored squared: the ordinary grounds' occlusion textures are its root
		o.AmbientOcclusion = sqrt( saturate( occlusion ) );
	}
}
