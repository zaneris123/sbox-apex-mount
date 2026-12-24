using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// A named spot on a bone, like a weapon's "muzzle_flash". <see cref="Forward"/> and <see cref="Up"/> are the spot's x and z
/// axes. All three vectors are in the bone's space.
/// <para>
/// The studiohdr has the attachments' count at +0x83 (u8) and their offset at +0x84 (u16, <see cref="ModelAsset.DecodeOffset"/>).
/// An attachment is 0x38 bytes: name offset (the same kind of u16, relative to the attachment), u16 bone, u32 flags (0 in
/// every model of common.rpak), float3x4 matrix from the attachment to its bone (rows; the columns are x axis, y axis, z axis, position).
/// </para>
/// <para>
/// A few hundred matrices, mostly the corners of weapons' screens, are mirrored or scaled, or all zero. The y axis isn't
/// read, as s&amp;box's attachments hold a rotation only.
/// </para>
/// </summary>
public readonly record struct ModelAttachment( string Name, int Bone, Vector3 Position, Vector3 Forward, Vector3 Up )
{
	const int CountField = 0x83, OffsetField = 0x84;
	const int Size = 0x38, MatrixField = 8;

	/// <summary>The model's attachments in file order. Where a name is repeated, the game finds the first.</summary>
	public static ModelAttachment[] Read( ModelAsset model )
	{
		var data = model.RawStudioHdr;
		int U16( int o ) => BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( o ) );
		float F32( int o ) => BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( o ) );
		int Offset( int o ) => ModelAsset.DecodeOffset( (ushort)U16( o ) );
		Vector3 Column( int matrix, int column ) => new( F32( matrix + column * 4 ), F32( matrix + 16 + column * 4 ), F32( matrix + 32 + column * 4 ) );

		try
		{
			var attachments = new ModelAttachment[data[CountField]];
			for ( var i = 0; i < attachments.Length; i++ )
			{
				var start = Offset( OffsetField ) + i * Size;
				var name = data.AsSpan( start + Offset( start ) );
				var end = name.IndexOf( (byte)0 );
				var matrix = start + MatrixField;
				var attachment = attachments[i] = new ModelAttachment( Encoding.UTF8.GetString( end < 0 ? name : name[..end] ).Trim(),
					U16( start + 2 ), Column( matrix, 3 ), Column( matrix, 0 ), Column( matrix, 2 ) );
				if ( attachment.Bone >= model.Bones.Length )
					throw new InvalidDataException( $"{model.Name}: attachment {attachment.Name} is on bone {attachment.Bone} of {model.Bones.Length}." );
			}
			return attachments;
		}
		catch ( ArgumentException e )
		{
			// A span slice past the end.
			throw new InvalidDataException( $"{model.Name}: the attachments point outside the model.", e );
		}
	}
}
