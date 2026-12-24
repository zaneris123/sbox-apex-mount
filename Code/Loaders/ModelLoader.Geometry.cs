using System;

namespace ApexMount;

/// <summary>
/// A model's vertices: bounds, tangents, bone weights and the vertex layout.
/// </summary>
partial class ModelLoader
{
	static BBox ComputeBounds( IEnumerable<ModelMeshData> meshes )
	{
		BBox? bounds = null;
		foreach ( var mesh in meshes )
			foreach ( var p in mesh.Positions )
				if ( float.IsFinite( p.x ) && float.IsFinite( p.y ) && float.IsFinite( p.z ) )
					bounds = bounds?.AddPoint( p ) ?? new BBox( p, p );
		return bounds ?? new BBox( -Vector3.One, Vector3.One );
	}

	/// <summary>A mesh's whole triangles, their winding turned from Source's to s&amp;box's (as the Source loader does for every studio model).</summary>
	static int[] CreateIndices( ModelMeshData data, string modelName )
	{
		var indices = new int[data.Indices.Length - data.Indices.Length % 3];
		for ( var i = 0; i < indices.Length; i++ )
		{
			var index = data.Indices[i];
			if ( (uint)index >= (uint)data.Positions.Length )
				throw new InvalidDataException( $"{modelName}: mesh index {index} is out of range ({data.Positions.Length} vertices)." );
			indices[i] = index;
		}
		for ( var i = 0; i < indices.Length; i += 3 )
			(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
		return indices;
	}

	static SkinnedVertex[] CreateVertices( ModelMeshData data, int boneCount )
	{
		var rigid = CreateRigidVertices( data );
		var vertices = new SkinnedVertex[rigid.Length];
		for ( var i = 0; i < vertices.Length; i++ )
		{
			GetBlendWeights( data, i, boneCount, out var blendIndices, out var blendWeights );
			vertices[i] = new SkinnedVertex( rigid[i].position, rigid[i].normal, rigid[i].tangent, rigid[i].texcoord, blendIndices, blendWeights, rigid[i].color );
		}
		return vertices;
	}

	static RigidVertex[] CreateRigidVertices( ModelMeshData data )
	{
		var count = data.Positions.Length;
		var tangents = data.Tangents is { } t && t.Length >= count ? t : ComputeTangents( data );
		var vertices = new RigidVertex[count];
		for ( var i = 0; i < count; i++ )
		{
			var normal = data.Normals is { } n && n.Length > i ? n[i] : Vector3.Up;
			var uv = data.Uv0 is { } uv0 && uv0.Length > i ? uv0[i] : Vector2.Zero;
			var color = data.Colors is { } c && c.Length >= i * 4 + 4 ? new Color32( c[i * 4], c[i * 4 + 1], c[i * 4 + 2], c[i * 4 + 3] ) : Color32.White;
			vertices[i] = new RigidVertex( data.Positions[i], normal, tangents[i], uv, color );
		}
		return vertices;
	}

	/// <summary>
	/// Up to four weights scaled to bytes that sum to exactly 255, the remainder going to the largest fractions (as the Source
	/// mount's GetBlendWeights does for three). No weights: bone 0, fully.
	/// </summary>
	static void GetBlendWeights( ModelMeshData data, int vertex, int boneCount, out Color32 indices, out Color32 weights )
	{
		if ( data.BoneIndices is null || data.BoneWeights is null || data.BoneIndices.Length < vertex * 4 + 4 || data.BoneWeights.Length < vertex * 4 + 4 )
		{
			indices = new Color32( 0, 0, 0, 0 );
			weights = new Color32( 255, 0, 0, 0 );
			return;
		}

		Span<byte> bone = stackalloc byte[4];
		Span<double> scaled = stackalloc double[4];
		Span<int> whole = stackalloc int[4];
		double total = 0;
		for ( var k = 0; k < 4; k++ )
		{
			var w = data.BoneWeights[vertex * 4 + k];
			bone[k] = data.BoneIndices[vertex * 4 + k];
			if ( !float.IsFinite( w ) || w < 0 )
				throw new InvalidDataException( "RMDL vertex has an invalid bone weight." );
			if ( w > 0 && bone[k] >= boneCount )
				throw new InvalidDataException( $"RMDL vertex references bone {bone[k]} of {boneCount}." );
			if ( w == 0 ) bone[k] = 0;
			scaled[k] = w;
			total += w;
		}
		if ( total <= 0 )
		{
			indices = new Color32( bone[0], 0, 0, 0 );
			weights = new Color32( 255, 0, 0, 0 );
			return;
		}

		var remainder = 255;
		for ( var k = 0; k < 4; k++ )
		{
			scaled[k] = scaled[k] / total * 255;
			whole[k] = (int)scaled[k];
			remainder -= whole[k];
			scaled[k] -= whole[k];
		}
		while ( remainder-- > 0 )
		{
			var best = 0;
			for ( var k = 1; k < 4; k++ )
				if ( scaled[k] > scaled[best] ) best = k;
			whole[best]++;
			scaled[best] = -1;
		}
		indices = new Color32( bone[0], bone[1], bone[2], bone[3] );
		weights = new Color32( (byte)whole[0], (byte)whole[1], (byte)whole[2], (byte)whole[3] );
	}

	/// <summary>Per-vertex tangents from the triangles' UV derivatives, for meshes the format gives none for.</summary>
	static Vector4[] ComputeTangents( ModelMeshData data )
	{
		var count = data.Positions.Length;
		var tan = new Vector3[count];
		var bitan = new Vector3[count];
		if ( data.Uv0 is { } uv && uv.Length >= count )
		{
			for ( var i = 0; i + 2 < data.Indices.Length; i += 3 )
			{
				int a = data.Indices[i], b = data.Indices[i + 1], c = data.Indices[i + 2];
				if ( (uint)a >= count || (uint)b >= count || (uint)c >= count ) continue;
				var e1 = data.Positions[b] - data.Positions[a];
				var e2 = data.Positions[c] - data.Positions[a];
				var d1 = uv[b] - uv[a];
				var d2 = uv[c] - uv[a];
				var det = d1.x * d2.y - d2.x * d1.y;
				if ( MathF.Abs( det ) < 1e-12f ) continue;
				var r = 1 / det;
				var s = (e1 * d2.y - e2 * d1.y) * r;
				var t = (e2 * d1.x - e1 * d2.x) * r;
				tan[a] += s; tan[b] += s; tan[c] += s;
				bitan[a] += t; bitan[b] += t; bitan[c] += t;
			}
		}
		var result = new Vector4[count];
		for ( var i = 0; i < count; i++ )
		{
			var n = data.Normals is { } normals && normals.Length > i ? normals[i] : Vector3.Up;
			var t = tan[i] - n * Vector3.Dot( n, tan[i] );
			if ( t.LengthSquared < 1e-12f )
				t = MathF.Abs( n.x ) < 0.9f ? Vector3.Cross( n, Vector3.Forward ) : Vector3.Cross( n, Vector3.Left );
			t = t.Normal;
			var w = Vector3.Dot( Vector3.Cross( n, t ), bitan[i] ) < 0 ? -1f : 1f;
			result[i] = new Vector4( t.x, t.y, t.z, w );
		}
		return result;
	}

	static (SkinnedVertex[] Vertices, int[] Indices) CreateBox( BBox box )
	{
		var vertices = new List<SkinnedVertex>();
		var indices = new List<int>();
		var min = box.Mins;
		var max = box.Maxs;
		void Face( Vector3 normal, Vector3 tangent, Vector3 a, Vector3 b, Vector3 c, Vector3 d )
		{
			var start = vertices.Count;
			var t = new Vector4( tangent.x, tangent.y, tangent.z, 1 );
			var index = new Color32( 0, 0, 0, 0 );
			var weight = new Color32( 255, 0, 0, 0 );
			vertices.Add( new SkinnedVertex( a, normal, t, new Vector2( 0, 0 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( b, normal, t, new Vector2( 1, 0 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( c, normal, t, new Vector2( 1, 1 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( d, normal, t, new Vector2( 0, 1 ), index, weight, Color32.White ) );
			// Counter-clockwise seen from outside (s&box's front face).
			indices.AddRange( [start, start + 1, start + 2, start, start + 2, start + 3] );
		}
		var (x0, y0, z0, x1, y1, z1) = (min.x, min.y, min.z, max.x, max.y, max.z);
		Face( Vector3.Up, Vector3.Forward, new( x0, y0, z1 ), new( x1, y0, z1 ), new( x1, y1, z1 ), new( x0, y1, z1 ) );
		Face( Vector3.Down, Vector3.Forward, new( x0, y1, z0 ), new( x1, y1, z0 ), new( x1, y0, z0 ), new( x0, y0, z0 ) );
		Face( Vector3.Forward, Vector3.Left, new( x1, y0, z0 ), new( x1, y1, z0 ), new( x1, y1, z1 ), new( x1, y0, z1 ) );
		Face( Vector3.Backward, Vector3.Right, new( x0, y1, z0 ), new( x0, y0, z0 ), new( x0, y0, z1 ), new( x0, y1, z1 ) );
		Face( Vector3.Left, Vector3.Backward, new( x1, y1, z0 ), new( x0, y1, z0 ), new( x0, y1, z1 ), new( x1, y1, z1 ) );
		Face( Vector3.Right, Vector3.Forward, new( x0, y0, z0 ), new( x1, y0, z0 ), new( x1, y0, z1 ), new( x0, y0, z1 ) );
		return (vertices.ToArray(), indices.ToArray());
	}

	/// <summary>
	/// The Source mount's skinned model vertex (Model.Geometry.cs). Its [StructLayout( LayoutKind.Sequential )] is left out:
	/// that attribute isn't on the whitelist, and sequential is a struct's default layout anyway.
	/// </summary>
	public struct SkinnedVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Color32 blendIndices, Color32 blendWeights, Color32 color )
	{
		[VertexLayout.Position]
		public Vector3 position = position;

		[VertexLayout.Normal]
		public Vector3 normal = normal;

		[VertexLayout.Tangent]
		public Vector4 tangent = tangent;

		[VertexLayout.TexCoord]
		public Vector2 texcoord = texcoord;

		[VertexLayout.BlendIndices]
		public Color32 blendIndices = blendIndices;

		[VertexLayout.BlendWeight]
		public Color32 blendWeights = blendWeights;

		[VertexLayout.Color]
		public Color32 color = color;
	}

	/// <summary><see cref="SkinnedVertex"/> without the bones, for a model that has none.</summary>
	public struct RigidVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Color32 color )
	{
		[VertexLayout.Position]
		public Vector3 position = position;

		[VertexLayout.Normal]
		public Vector3 normal = normal;

		[VertexLayout.Tangent]
		public Vector4 tangent = tangent;

		[VertexLayout.TexCoord]
		public Vector2 texcoord = texcoord;

		[VertexLayout.Color]
		public Color32 color = color;
	}
}
