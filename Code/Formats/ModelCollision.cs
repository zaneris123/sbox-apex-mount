using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// A model's collision shape: the triangles Apex itself collides with, in model space, wound counter-clockwise seen from
/// outside (unlike the render meshes).
/// <para>
/// The studiohdr's u16 at +0xE6 (<see cref="ModelAsset.DecodeOffset"/>) is the offset of the collision data; 0 when the
/// model has none (plants, cables, decals, light shafts). A model has one or two shapes. The first follows the render mesh
/// closely. The second is a much simpler one for movement, whose index is the byte at +0xE8 (0xFF: there is none, and the
/// first shape does for everything).
/// </para>
/// <para><b>Collision data</b> (offsets are relative to it): i32 content masks offset, i32 surface properties offset, i32
/// surface names offset, i32 shape count, then the shapes (0x28 each): i32 unknown, i32 nodes offset, i32 vertices offset,
/// i32 leaves offset, i32 surface property data offset, u8 and u8 its counts, 2 bytes padding, float3 origin, float scale.</para>
/// <para><b>Surfaces</b>: a surface property is 8 bytes: u16 flags, u8 row, u8 content mask index, i32 name offset (names are
/// blank in models). The first shape's surface property data says what each row is made of, for all shapes: first count sets (for
/// other skins; the first is the default's) of second count rows of u8 surface number (<see cref="SurfaceProperty.Id"/>), u8 that of
/// a blended material's upper layer (else the same again), 2 bytes padding. The movement shape always names property 0, whatever
/// it stands for.</para>
/// <para><b>Node</b> (0x40, a 4-wide bounding volume tree; node 0 is the root): i16[24] child bounds, then four u32 with a
/// child index in the high 24 bits each. The first's low byte is the node's content mask index; the third's holds the types
/// of children 0 and 1 (4 bits each), the fourth's those of children 2 and 3. See <see cref="ChildType"/>.</para>
/// <para><b>Leaves</b> are addressed in dwords. A list is a u32 count, that many (u8 content mask index, u8 type, u16
/// length in dwords), then the leaves back to back. A polygon leaf is a u32 (11 bits surface property, 1 bit set when it's of
/// its upper layer, 4 bits count - 1, 16 bits base vertex / 1024) and a u32 per polygon: the first vertex relative to the
/// previous polygon's (11 bits, 10 for a parallelogram), then the second and third relative to the first + 1 (9 bits each); the
/// rest is edge flags. A parallelogram's fourth corner is b + c - a. A hull leaf is u8 vertex, face, triangle leaf and
/// parallelogram leaf counts, float3 origin, float scale, its packed vertices, 3 bytes per face, then the polygon leaves. Packed
/// vertices are i16[3], the high halves of 32 bit values to scale.</para>
/// The layout was worked out by the r5reloaded and RSX projects.
/// </summary>
public sealed class ModelCollision
{
	/// <summary>Three floats per vertex.</summary>
	public float[] Positions { get; private init; }
	public int[] Indices { get; private init; }
	/// <summary>What each triangle is made of (<see cref="SurfaceProperty.Id"/>).</summary>
	public byte[] Surfaces { get; private init; }

	const int OffsetField = 0xE6, MovementShapeField = 0xE8;
	const int ShapeSize = 0x28, NodeSize = 0x40, MaxDepth = 128;

	/// <summary>What a player is stopped by: solid, window, grate and player clip (Source's CONTENTS flags).</summary>
	const uint SolidContents = 0x1 | 0x2 | 0x8 | 0x10000;

	enum ChildType { Node, None, List = 3, Triangles, PackedTriangles, Parallelograms, PackedParallelograms, Hull }

	/// <summary>The shape players move against, or null when the model has none.</summary>
	public static ModelCollision Read( ModelAsset model )
	{
		var data = model.RawStudioHdr;
		var start = ModelAsset.DecodeOffset( BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( OffsetField ) ) );
		if ( start == 0 )
			return null;

		var shape = data[MovementShapeField];
		var reader = new Reader( data, start, shape );
		reader.ReadTree( model.Name );
		if ( reader.Indices.Count == 0 )
			return null;
		var collision = new ModelCollision { Positions = reader.Positions.ToArray(), Indices = reader.Indices.ToArray(), Surfaces = reader.Surfaces.ToArray() };
		if ( shape is not (0 or 0xFF) && reader.HasSeveralSurfaces )
		{
			var detailed = new Reader( data, start, 0 );
			detailed.ReadTree( model.Name );
			new SurfaceFinder( detailed.Positions, detailed.Indices, detailed.Surfaces ).Assign( collision );
		}
		return collision;
	}

	/// <summary>
	/// The convex hulls of collision data on its own, as a map stores each trigger's shape: three floats per corner, relative to
	/// the trigger's origin.
	/// </summary>
	public static List<float[]> ReadHulls( byte[] data )
	{
		var reader = new Reader( data, 0, 0xFF ) { Hulls = [] };
		reader.ReadTree( "trigger" );
		return reader.Hulls;
	}

	sealed class Reader
	{
		public readonly List<float> Positions = [];
		public readonly List<int> Indices = [];
		public readonly List<byte> Surfaces = [];

		/// <summary>When set, hulls of any contents go here as corners, and nothing is made into triangles.</summary>
		public List<float[]> Hulls { get; init; }

		readonly byte[] _data;
		readonly Dictionary<(float X, float Y, float Z), int> _vertices = [];
		readonly int _masks, _nodes, _verts, _leaves, _properties, _surfaceRows, _surfaceRowCount;
		readonly Packing _packing;

		/// <summary>Where packed vertices sit and how they unpack.</summary>
		readonly record struct Packing( int Start, float X, float Y, float Z, float Scale );

		public Reader( byte[] data, int start, int shape )
		{
			_data = data;
			var count = I32( start + 0xC );
			if ( shape == 0xFF )
				shape = 0;
			if ( shape >= count )
				throw new InvalidDataException( $"collision shape {shape} of {count}." );
			var s = start + 0x10 + shape * ShapeSize;
			_masks = start + I32( start );
			_nodes = start + I32( s + 0x4 );
			_verts = start + I32( s + 0x8 );
			_leaves = start + I32( s + 0xC );
			const int first = 0x10;
			_properties = start + I32( start + 0x4 );
			_surfaceRows = start + I32( start + first + 0x10 );
			_surfaceRowCount = data[start + first + 0x15];
			_packing = ReadPacking( s + 0x18, _verts );
		}

		int I32( int o ) => BinaryPrimitives.ReadInt32LittleEndian( _data.AsSpan( o ) );
		uint U32( int o ) => BinaryPrimitives.ReadUInt32LittleEndian( _data.AsSpan( o ) );
		float F32( int o ) => BinaryPrimitives.ReadSingleLittleEndian( _data.AsSpan( o ) );
		short I16( int o ) => BinaryPrimitives.ReadInt16LittleEndian( _data.AsSpan( o ) );
		uint Mask( uint index ) => U32( _masks + (int)index * 4 );

		/// <summary>Whether the model's rows (of the default skin) aren't all of one surface.</summary>
		public bool HasSeveralSurfaces
		{
			get
			{
				for ( var i = 0; i < _surfaceRowCount; i++ )
					if ( _data[_surfaceRows + i * 4] != _data[_surfaceRows] || _data[_surfaceRows + i * 4 + 1] != _data[_surfaceRows] )
						return true;
				return false;
			}
		}

		/// <summary>What a polygon leaf is made of; 0, the default surface, when it doesn't say.</summary>
		byte Surface( uint header )
		{
			var row = _data[_properties + (int)(header & 0x7FF) * 8 + 2];
			return row < _surfaceRowCount ? _data[_surfaceRows + row * 4 + (int)(header >> 11 & 1)] : (byte)0;
		}

		Packing ReadPacking( int o, int vertices ) => new( vertices, F32( o ), F32( o + 4 ), F32( o + 8 ), F32( o + 12 ) * 65536f );

		/// <summary>Reads everything from the root down.</summary>
		public void ReadTree( string name )
		{
			try
			{
				ReadNode( 0, 0 );
			}
			catch ( Exception e ) when ( e is ArgumentException or IndexOutOfRangeException )
			{
				// Something past the end.
				throw new InvalidDataException( $"{name}: the collision data points outside the file.", e );
			}
		}

		void ReadNode( int index, int depth )
		{
			if ( depth > MaxDepth )
				throw new InvalidDataException( "the collision tree doesn't end." );
			var o = _nodes + index * NodeSize + 0x30;
			uint a = U32( o ), b = U32( o + 4 ), c = U32( o + 8 ), d = U32( o + 12 );
			var contents = Mask( a & 0xFF );
			ReadChild( (ChildType)(c & 0xF), (int)(a >> 8), contents, depth );
			ReadChild( (ChildType)(c >> 4 & 0xF), (int)(b >> 8), contents, depth );
			ReadChild( (ChildType)(d & 0xF), (int)(c >> 8), contents, depth );
			ReadChild( (ChildType)(d >> 4 & 0xF), (int)(d >> 8), contents, depth );
		}

		void ReadChild( ChildType type, int index, uint contents, int depth )
		{
			if ( type == ChildType.None )
				return;
			if ( type == ChildType.Node )
			{
				ReadNode( index, depth + 1 );
				return;
			}
			var o = _leaves + index * 4;
			if ( type == ChildType.List )
			{
				if ( depth > MaxDepth )
					throw new InvalidDataException( "the collision tree doesn't end." );
				var count = I32( o );
				var leaf = index + 1 + count;
				for ( var i = 0; i < count; i++ )
				{
					var entry = U32( o + 4 + i * 4 );
					ReadChild( (ChildType)(entry >> 8 & 0xFF), leaf, Mask( entry & 0xFF ), depth + 1 );
					leaf += (int)(entry >> 16);
				}
				return;
			}
			if ( Hulls is not null )
			{
				if ( type != ChildType.Hull )
					throw new InvalidDataException( $"collision leaf type {(int)type} where a hull was expected." );
				Hulls.Add( ReadCorners( o ) );
				return;
			}
			if ( (contents & SolidContents) == 0 )
				return;
			switch ( type )
			{
				case ChildType.Triangles: ReadPolygons( o, false, null ); break;
				case ChildType.PackedTriangles: ReadPolygons( o, false, _packing ); break;
				case ChildType.Parallelograms: ReadPolygons( o, true, null ); break;
				case ChildType.PackedParallelograms: ReadPolygons( o, true, _packing ); break;
				case ChildType.Hull: ReadHull( o ); break;
				default: throw new InvalidDataException( $"unknown collision leaf type {(int)type}." );
			}
		}

		float[] ReadCorners( int o )
		{
			var packing = ReadPacking( o + 4, o + 0x14 );
			var corners = new float[_data[o] * 3];
			for ( var i = 0; i < corners.Length; i += 3 )
				(corners[i], corners[i + 1], corners[i + 2]) = Vertex( i / 3, packing );
			return corners;
		}

		void ReadHull( int o )
		{
			int vertices = _data[o], faces = _data[o + 1], triangles = _data[o + 2], parallelograms = _data[o + 3];
			var packing = ReadPacking( o + 4, o + 0x14 );
			o += 0x14 + (vertices * 6 + faces * 3 + 3) / 4 * 4;
			for ( var i = 0; i < triangles + parallelograms; i++ )
				o = ReadPolygons( o, i >= triangles, packing );
		}

		/// <summary>Adds a polygon leaf's triangles and returns the offset after it.</summary>
		int ReadPolygons( int o, bool parallelograms, Packing? packing )
		{
			var header = U32( o );
			var count = (int)(header >> 12 & 0xF) + 1;
			var vertex = (int)(header >> 16) << 10;
			var firstBits = parallelograms ? 10 : 11;
			var surface = Surface( header );
			for ( var i = 0; i < count; i++ )
			{
				var polygon = U32( o + 4 + i * 4 );
				vertex += (int)(polygon & (1u << firstBits) - 1);
				var a = Vertex( vertex, packing );
				var b = Vertex( vertex + 1 + (int)(polygon >> firstBits & 0x1FF), packing );
				var c = Vertex( vertex + 1 + (int)(polygon >> firstBits + 9 & 0x1FF), packing );
				AddTriangle( a, b, c, surface );
				if ( parallelograms )
					AddTriangle( b, (b.X + c.X - a.X, b.Y + c.Y - a.Y, b.Z + c.Z - a.Z), c, surface );
			}
			return o + 4 + count * 4;
		}

		(float X, float Y, float Z) Vertex( int index, Packing? packing )
		{
			if ( packing is not { } p )
				return (F32( _verts + index * 12 ), F32( _verts + index * 12 + 4 ), F32( _verts + index * 12 + 8 ));
			var o = p.Start + index * 6;
			return (p.X + I16( o ) * p.Scale, p.Y + I16( o + 2 ) * p.Scale, p.Z + I16( o + 4 ) * p.Scale);
		}

		void AddTriangle( (float, float, float) a, (float, float, float) b, (float, float, float) c, byte surface )
		{
			int ia = Index( a ), ib = Index( b ), ic = Index( c );
			if ( ia == ib || ib == ic || ia == ic )
				return;
			Indices.Add( ia );
			Indices.Add( ib );
			Indices.Add( ic );
			Surfaces.Add( surface );
		}

		int Index( (float X, float Y, float Z) v )
		{
			if ( _vertices.TryGetValue( v, out var index ) )
				return index;
			index = _vertices.Count;
			_vertices.Add( v, index );
			Positions.Add( v.X );
			Positions.Add( v.Y );
			Positions.Add( v.Z );
			return index;
		}
	}
}
