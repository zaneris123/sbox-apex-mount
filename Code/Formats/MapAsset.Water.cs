using System;
using System.Buffers.Binary;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// The open water of the maps that have it: a flat surface for each "water_body" entity, in square pieces, with a texture of how
/// the waves roll on it. None of the lumps is there, or all are empty, on a map without.
/// </summary>
partial class MapAsset
{
	/// <summary>
	/// 80 bytes for each water_body: float3 the entity's origin, float height, float3 mins, float3 maxs, u32 first node, u32 node
	/// count, u32 first vertex, u32 first index, u32 vertex count, u32 index count, u64 unknown, float a piece's size in the wave
	/// texture, float the entity's "nodesize".
	/// </summary>
	public const int LumpWaterBodies = 0x2C;
	/// <summary>24 bytes for each piece: its centre, where it is in the wave texture (0, 0: no waves), two u16 cubemaps.</summary>
	public const int LumpWaterNodes = 0x2D;
	/// <summary>24 bytes for each corner, laid out as the pieces are.</summary>
	public const int LumpWaterVertices = 0x2E;
	/// <summary>u16 indices from the body's first vertex, 6 for each piece.</summary>
	public const int LumpWaterIndices = 0x2F;
	/// <summary>A square RGBA8 texture: the waves' direction (a turn over 256) in red, their strength in green.</summary>
	public const int LumpWaterWaves = 0x30;

	/// <summary>A corner of a piece of water, and where it is in <see cref="Water.Waves"/>.</summary>
	public readonly record struct WaterVertex( System.Numerics.Vector3 Position, System.Numerics.Vector2 WaveUv );

	/// <summary>One water_body's surface: <see cref="Corners"/> has four for each piece.</summary>
	public sealed record WaterBody( System.Numerics.Vector3 Origin, float Height, WaterVertex[] Corners );

	public sealed record Water( WaterBody[] Bodies, byte[] Waves, int WavesSize );

	/// <summary>The map's open water, or null when it has none.</summary>
	/// <exception cref="InvalidDataException">The lumps don't fit together.</exception>
	public Water ReadWater()
	{
		const int bodySize = 80, vertexSize = 24;
		if ( !TryGetLump( LumpWaterBodies, out var bodies ) || bodies is not { Length: >= bodySize }
			|| !TryGetLump( LumpWaterVertices, out var vertices ) || vertices is not { Length: > 0 } )
			return null;
		TryGetLump( LumpWaterWaves, out var waves );
		var size = (int)Math.Sqrt( (waves?.Length ?? 0) / 4 );
		if ( size == 0 || waves.Length != size * size * 4 )
			(waves, size) = (new byte[4], 1);

		var result = new WaterBody[bodies.Length / bodySize];
		for ( var b = 0; b < result.Length; b++ )
		{
			var s = bodies.AsSpan( b * bodySize, bodySize );
			var nodes = BinaryPrimitives.ReadUInt32LittleEndian( s[44..] );
			var first = BinaryPrimitives.ReadUInt32LittleEndian( s[48..] );
			var count = BinaryPrimitives.ReadUInt32LittleEndian( s[56..] );
			if ( count != nodes * 4L || (first + (long)count) * vertexSize > vertices.Length )
				throw new InvalidDataException( $"{Name}: water body {b} has {count} corners from {first} for {nodes} pieces, of {vertices.Length / vertexSize}." );
			var corners = new WaterVertex[count];
			for ( var i = 0; i < corners.Length; i++ )
			{
				var at = (int)(first + i) * vertexSize;
				corners[i] = new WaterVertex( V3( vertices, at ), new System.Numerics.Vector2( F( vertices, at + 12 ), F( vertices, at + 16 ) ) );
			}
			result[b] = new WaterBody( V3( s, 0 ), F( s, 12 ), corners );
		}
		return new Water( result, waves, size );
	}
}
