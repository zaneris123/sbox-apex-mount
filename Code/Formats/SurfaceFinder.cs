using System;
using System.Collections.Generic;
using Vec3 = System.Numerics.Vector3;

namespace ApexMount.Formats;

/// <summary>
/// Says what the triangles of a model's simple movement shape are made of, which it doesn't itself: what's nearest to them in the
/// detailed shape. The detailed shape's triangles are kept in a tree of boxes, halved until a few are left.
/// </summary>
internal sealed class SurfaceFinder
{
	readonly record struct Triangle( Vec3 A, Vec3 B, Vec3 C, Vec3 Normal, Vec3 Center, byte Surface );

	/// <summary>A box round triangles [First, First + Count). Its halves are the nodes after it and at <paramref name="Second"/> (0 when it's a leaf).</summary>
	record struct Node( Vec3 Min, Vec3 Max, int First, int Count, int Second );

	const int LeafSize = 4;

	/// <summary>A triangle that faces much the same way is preferred to one this much nearer that doesn't.</summary>
	const float FacingBonus = 16, SameWay = 0.7f;

	readonly Triangle[] _triangles;
	readonly List<Node> _nodes = [];
	readonly bool _same = true;

	public SurfaceFinder( List<float> positions, List<int> indices, List<byte> surfaces )
	{
		_triangles = new Triangle[surfaces.Count];
		for ( var i = 0; i < _triangles.Length; i++ )
		{
			_triangles[i] = Make( positions, indices, i, surfaces[i] );
			_same &= surfaces[i] == surfaces[0];
		}
		if ( !_same )
			AddNode( 0, _triangles.Length );
	}

	static Triangle Make( IReadOnlyList<float> positions, IReadOnlyList<int> indices, int i, byte surface )
	{
		Vec3 Corner( int k ) => new( positions[indices[i * 3 + k] * 3], positions[indices[i * 3 + k] * 3 + 1], positions[indices[i * 3 + k] * 3 + 2] );
		Vec3 a = Corner( 0 ), b = Corner( 1 ), c = Corner( 2 );
		var normal = Vec3.Cross( b - a, c - a );
		return new Triangle( a, b, c, normal.LengthSquared() > 0 ? Vec3.Normalize( normal ) : default, (a + b + c) / 3, surface );
	}

	void AddNode( int first, int count )
	{
		Vec3 min = new( float.MaxValue ), max = new( float.MinValue ), low = min, high = max;
		var triangles = _triangles.AsSpan( first, count );
		foreach ( ref readonly var t in triangles )
		{
			min = Vec3.Min( min, Vec3.Min( t.A, Vec3.Min( t.B, t.C ) ) );
			max = Vec3.Max( max, Vec3.Max( t.A, Vec3.Max( t.B, t.C ) ) );
			low = Vec3.Min( low, t.Center );
			high = Vec3.Max( high, t.Center );
		}
		var index = _nodes.Count;
		_nodes.Add( new Node( min, max, first, count, 0 ) );
		if ( count <= LeafSize )
			return;
		var size = high - low;
		if ( size.X >= size.Y && size.X >= size.Z )
			triangles.Sort( static ( a, b ) => a.Center.X.CompareTo( b.Center.X ) );
		else if ( size.Y >= size.Z )
			triangles.Sort( static ( a, b ) => a.Center.Y.CompareTo( b.Center.Y ) );
		else
			triangles.Sort( static ( a, b ) => a.Center.Z.CompareTo( b.Center.Z ) );
		AddNode( first, count / 2 );
		_nodes[index] = _nodes[index] with { Second = _nodes.Count };
		AddNode( first + count / 2, count - count / 2 );
	}

	/// <summary>Sets the surface of each of a shape's triangles.</summary>
	public void Assign( ModelCollision shape )
	{
		if ( _triangles.Length == 0 )
			return;
		if ( _same )
		{
			Array.Fill( shape.Surfaces, _triangles[0].Surface );
			return;
		}
		Span<byte> found = stackalloc byte[4];
		for ( var i = 0; i < shape.Surfaces.Length; i++ )
		{
			// Large triangles can lie over several surfaces: what most of four points are on, the middle first
			var triangle = Make( shape.Positions, shape.Indices, i, 0 );
			found[0] = Nearest( triangle.Center, triangle.Normal );
			found[1] = Nearest( (triangle.Center + triangle.A) / 2, triangle.Normal );
			found[2] = Nearest( (triangle.Center + triangle.B) / 2, triangle.Normal );
			found[3] = Nearest( (triangle.Center + triangle.C) / 2, triangle.Normal );
			var most = 0;
			foreach ( var surface in found )
			{
				var count = found.Count( surface );
				if ( count > most )
					(most, shape.Surfaces[i]) = (count, surface);
			}
		}
	}

	byte Nearest( Vec3 point, Vec3 normal )
	{
		var best = float.MaxValue;
		byte surface = 0;
		Search( 0, point, normal, ref best, ref surface );
		return surface;
	}

	void Search( int index, Vec3 point, Vec3 normal, ref float best, ref byte surface )
	{
		var node = _nodes[index];
		if ( node.Second != 0 )
		{
			// The nearer half first, so the other can often be left out
			float first = ToBox( point, _nodes[index + 1] ), second = ToBox( point, _nodes[node.Second] );
			var swap = second < first;
			if ( (swap ? second : first) < best )
				Search( swap ? node.Second : index + 1, point, normal, ref best, ref surface );
			if ( (swap ? first : second) < best )
				Search( swap ? index + 1 : node.Second, point, normal, ref best, ref surface );
			return;
		}
		foreach ( ref readonly var triangle in _triangles.AsSpan( node.First, node.Count ) )
		{
			var distance = Distance( point, triangle ) + (Vec3.Dot( triangle.Normal, normal ) > SameWay ? 0 : FacingBonus);
			if ( distance < best )
				(best, surface) = (distance, triangle.Surface);
		}
	}

	static float ToBox( Vec3 point, in Node node ) => (Vec3.Clamp( point, node.Min, node.Max ) - point).Length();

	/// <summary>The distance from a point to the nearest one of a triangle.</summary>
	static float Distance( Vec3 p, in Triangle t )
	{
		if ( t.Normal != default && Vec3.Dot( Vec3.Cross( t.B - t.A, p - t.A ), t.Normal ) >= 0
			&& Vec3.Dot( Vec3.Cross( t.C - t.B, p - t.B ), t.Normal ) >= 0 && Vec3.Dot( Vec3.Cross( t.A - t.C, p - t.C ), t.Normal ) >= 0 )
			return MathF.Abs( Vec3.Dot( p - t.A, t.Normal ) );
		return MathF.Min( ToEdge( p, t.A, t.B ), MathF.Min( ToEdge( p, t.B, t.C ), ToEdge( p, t.C, t.A ) ) );
	}

	static float ToEdge( Vec3 p, Vec3 a, Vec3 b )
	{
		var edge = b - a;
		var along = Math.Clamp( Vec3.Dot( p - a, edge ) / MathF.Max( edge.LengthSquared(), 1e-12f ), 0, 1 );
		return (a + edge * along - p).Length();
	}
}
