using System;

namespace ApexMount;

/// <summary>Adds collision meshes that know what they're made of.</summary>
internal static class SurfaceCollision
{
	/// <summary>
	/// Adds a collision mesh whose triangles are made of <paramref name="surfaces"/> (a number each, see
	/// <see cref="GameMount.GetSurface"/>). When they're all the same the mesh as a whole is, which costs nothing; else s&amp;box keeps a
	/// byte for each triangle.
	/// </summary>
	public static void AddCollisionMesh( this ModelBuilder builder, Span<Vector3> vertices, Span<int> indices, ReadOnlySpan<byte> surfaces, Func<byte, Surface> getSurface )
	{
		if ( surfaces.Length == 0 || surfaces.Length != indices.Length / 3 || indices.Length % 3 != 0 )
		{
			builder.AddCollisionMesh( vertices, indices );
			return;
		}
		if ( surfaces.IndexOfAnyExcept( surfaces[0] ) < 0 )
		{
			if ( getSurface( surfaces[0] ) is { } surface )
				builder.WithSurface( surface.ResourcePath );
			builder.AddCollisionMesh( vertices, indices );
			return;
		}

		var used = new List<byte>();
		var materials = new byte[surfaces.Length];
		for ( var i = 0; i < materials.Length; i++ )
		{
			var index = used.IndexOf( surfaces[i] );
			if ( index < 0 )
			{
				index = used.Count;
				used.Add( surfaces[i] );
			}
			materials[i] = (byte)index;
		}
		foreach ( var surface in used )
			builder.AddSurface( getSurface( surface ) );
		builder.AddCollisionMesh( vertices, indices, materials );
	}
}
