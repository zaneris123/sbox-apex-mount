using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// One hitbox: a box in its bone's space. <see cref="Group"/> is Source's hit group (1 head, 2 chest, ...).
/// <see cref="Critical"/> boxes count as a critical hit whatever their group is, like a spider's abdomen.
/// </summary>
public readonly record struct ModelHitbox( int Bone, int Group, bool Critical, Vector3 Min, Vector3 Max );

/// <summary>
/// A model's named set of hitboxes: what bullets hit, with the body part each box stands for.
/// <para>
/// The studiohdr has the sets' offset at +0x34 (u16, <see cref="ModelAsset.DecodeOffset"/>) and their count at +0x36 (u8).
/// All other offsets are the same kind of u16, relative to the record they're in. A set is 6 bytes: name offset, hitbox
/// count, hitboxes offset. A hitbox is 0x20: u16 bone, u8 group, u8 critical, float3 min, float3 max, name offset (0 in
/// every model so far), offset of a hit data name ("body" on creatures and drones, else empty; not read).
/// </para>
/// </summary>
public sealed record ModelHitboxSet( string Name, ModelHitbox[] Hitboxes )
{
	const int OffsetField = 0x34, CountField = 0x36;
	const int SetSize = 6, HitboxSize = 0x20;

	/// <summary>The model's sets in file order; the first is the one the game uses unless told otherwise.</summary>
	public static ModelHitboxSet[] Read( ModelAsset model )
	{
		var data = model.RawStudioHdr;
		int U16( int o ) => BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( o ) );
		float F32( int o ) => BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( o ) );
		int Offset( int o ) => ModelAsset.DecodeOffset( (ushort)U16( o ) );

		// An offset field of the record at start, as a string; empty when there is none.
		string Text( int start, int field )
		{
			var offset = Offset( start + field );
			if ( offset == 0 )
				return "";
			var rest = data.AsSpan( start + offset );
			var end = rest.IndexOf( (byte)0 );
			return Encoding.UTF8.GetString( end < 0 ? rest : rest[..end] );
		}

		try
		{
			var sets = new ModelHitboxSet[data[CountField]];
			for ( var i = 0; i < sets.Length; i++ )
			{
				var set = Offset( OffsetField ) + i * SetSize;
				var boxes = new ModelHitbox[U16( set + 2 )];
				for ( var k = 0; k < boxes.Length; k++ )
				{
					var box = set + Offset( set + 4 ) + k * HitboxSize;
					boxes[k] = new ModelHitbox( U16( box ), data[box + 2], data[box + 3] != 0,
						new Vector3( F32( box + 4 ), F32( box + 8 ), F32( box + 12 ) ),
						new Vector3( F32( box + 16 ), F32( box + 20 ), F32( box + 24 ) ) );
					if ( boxes[k].Bone >= model.Bones.Length )
						throw new InvalidDataException( $"{model.Name}: hitbox {k} is on bone {boxes[k].Bone} of {model.Bones.Length}." );
				}
				sets[i] = new ModelHitboxSet( Text( set, 0 ), boxes );
			}
			return sets;
		}
		catch ( ArgumentException e )
		{
			// A span slice past the end.
			throw new InvalidDataException( $"{model.Name}: the hitboxes point outside the model.", e );
		}
	}
}
