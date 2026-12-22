using System;
using System.Buffers.Binary;

namespace ApexMount.Formats;

/// <summary>
/// An HDR color correction table ("materials/correction/&lt;name&gt;.raw_hdr", loose in the install): a u32 version (2),
/// then 33x33x33 u32 colors, red varying fastest, then green, then blue. Each holds 10 bits per channel, red lowest.
/// Both the index and the colors are SMPTE ST 2084 (PQ) encoded; blank.raw_hdr is the identity.
/// </summary>
public static class ColorGrade
{
	/// <summary>The table's size along each axis.</summary>
	public const int Size = 33;

	const int Version = 2;

	/// <summary>The file's length in bytes.</summary>
	public const int FileLength = 4 + Size * Size * Size * 4;

	/// <summary>The table's colors as 16-bit RGBA texels, in the order of a volume texture. Null for another format.</summary>
	public static byte[] Read( ReadOnlySpan<byte> file )
	{
		if ( file.Length != FileLength || BinaryPrimitives.ReadUInt32LittleEndian( file ) != Version )
			return null;
		var texels = new byte[Size * Size * Size * 8];
		for ( var i = 0; i < Size * Size * Size; i++ )
		{
			var color = BinaryPrimitives.ReadUInt32LittleEndian( file[(4 + i * 4)..] );
			var texel = texels.AsSpan( i * 8, 8 );
			for ( var channel = 0; channel < 3; channel++ )
			{
				var value = (color >> (channel * 10)) & 1023;
				BinaryPrimitives.WriteUInt16LittleEndian( texel[(channel * 2)..], (ushort)(value * 65535 / 1023) );
			}
			BinaryPrimitives.WriteUInt16LittleEndian( texel[6..], ushort.MaxValue );
		}
		return texels;
	}
}
