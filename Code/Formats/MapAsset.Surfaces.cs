using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ApexMount.Formats;

/// <summary>
/// What a map's world is made of.
/// <para><b>Lump 0x11</b> has the surface properties the collision data refers to, 8 bytes each: u16 flags, u8 surface number
/// (<see cref="SurfaceProperty.Id"/>), u8 content mask index, i32 offset of the texdata's name in lump 0x0F (the terrain's have
/// none). A name whose material blends two layers can be there for each: first the upper layer's surface, then the base's.</para>
/// </summary>
public sealed partial class MapAsset
{
	public const int LumpSurfaceProperties = 0x11;

	const int SurfacePropertySize = 8;

	/// <summary>The surfaces of the world's materials by texdata name: that of the upper layer, and of the base (mostly the same).</summary>
	public IReadOnlyDictionary<string, (byte Upper, byte Base)> ReadSurfaces()
	{
		var surfaces = new Dictionary<string, (byte Upper, byte Base)>( StringComparer.OrdinalIgnoreCase );
		if ( !TryGetLump( LumpSurfaceProperties, out var d ) )
			return surfaces;
		for ( var o = 0; o + SurfacePropertySize <= d.Length; o += SurfacePropertySize )
		{
			var name = GetSurfaceName( BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( o + 4 ) ) );
			if ( string.IsNullOrEmpty( name ) )
				continue;
			if ( !surfaces.TryGetValue( name, out var known ) )
				surfaces[name] = (d[o + 2], d[o + 2]);
			else if ( known.Upper == known.Base )
				surfaces[name] = known with { Base = d[o + 2] };
		}
		return surfaces;
	}

	/// <summary>The surface number of an entry in lump 0x11; 0, the default surface, when there's no such entry.</summary>
	static byte SurfaceAt( byte[] properties, int index ) =>
		index * SurfacePropertySize + 2 is var o && o < properties.Length ? properties[o] : (byte)0;
}
