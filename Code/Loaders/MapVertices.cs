using System;

namespace ApexMount;

// The vertices of a map's geometry. The engine keeps a copy of every vertex buffer for as long as its model lives, and a
// battle royale map has millions, so these hold what apex_model.shader reads and nothing else: s&box's own Vertex has four
// numbers for each UV where two are used.

/// <summary>A vertex of the world's meshes. <see cref="TexCoord1"/> is its place in the lightmap.</summary>
internal struct WorldVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord0;
	[VertexLayout.TexCoord] public Vector2 TexCoord1;
	[VertexLayout.Color] public Color32 Color;
}

/// <summary>A vertex of the terrain, which isn't lightmapped.</summary>
internal struct TerrainVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord0;
	[VertexLayout.Color] public Color32 Color;
}
