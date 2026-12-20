using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// An Apex Legends animation rig (<c>arig</c>, asset version 7): a skeleton-only studiohdr plus the list of sequences
/// (<c>aseq</c>) authored against it. Models link to rigs through <see cref="ModelAsset.AnimRigGuids"/>.
/// <para><b>Asset header</b> (0x28 bytes):</para>
/// <list type="table">
/// <item><term>+0x00</term><description>ptr studiohdr (same layout as the model studiohdr, see <see cref="ModelAsset"/>;
/// only the name and the bone tables are filled in)</description></item>
/// <item><term>+0x08</term><description>ptr name, e.g. <c>animrig/props/smear/smear.rrig</c></description></item>
/// <item><term>+0x10</term><description>u16 unknown (always 0)</description></item>
/// <item><term>+0x12</term><description>u16 sequence count</description></item>
/// <item><term>+0x14</term><description>u32 unknown (always 0)</description></item>
/// <item><term>+0x18</term><description>ptr u64[] sequence GUIDs (<c>aseq</c>)</description></item>
/// <item><term>+0x20</term><description>u64 unknown (always 0)</description></item>
/// </list>
/// Verified on all 830 rigs of common.rpak and common_mp.rpak: every sequence GUID resolves to an <c>aseq</c>.
/// </summary>
public sealed class AnimRig
{
	public const string TypeName = "arig";
	public const int SupportedVersion = 7;
	public const int AssetHeaderSize = 0x28;

	public ulong Guid { get; private init; }
	public string Name { get; private init; }
	/// <summary>Bones in rig order. Their bind pose (position, rotation, scale) is the local reference pose.</summary>
	public ModelAsset.Bone[] Bones { get; private init; }
	public ulong[] SequenceGuids { get; private init; }

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == TypeName && asset.Version == SupportedVersion && asset.HeaderSize >= AssetHeaderSize;

	public override string ToString() => $"{Name} ({Bones.Length} bones, {SequenceGuids.Length} sequences)";

	public static AnimRig Read( RPak pak, RPak.Asset asset )
	{
		var where = $"{pak.Name}: anim rig {asset.Guid:X16}";
		if ( asset.TypeName != TypeName )
			throw new InvalidDataException( $"{where}: not an anim rig ({asset.TypeName})." );
		if ( asset.Version != SupportedVersion )
			throw new NotSupportedException( $"{where}: anim rig version {asset.Version} is not supported (only {SupportedVersion})." );

		var h = pak.Read( asset.Header, AssetHeaderSize );
		var hdrPtr = AnimRead.Ptr( h, 0 );
		if ( !AnimRead.InPak( pak, hdrPtr ) )
			throw new InvalidDataException( $"{where}: studiohdr pointer {hdrPtr} is outside the pak." );
		var studio = pak.Read( hdrPtr, pak.PageSize( hdrPtr.Index ) - hdrPtr.Offset );
		var namePtr = AnimRead.Ptr( h, 8 );
		var name = AnimRead.InPak( pak, namePtr ) ? pak.ReadString( namePtr ) : null;

		var count = BinaryPrimitives.ReadUInt16LittleEndian( h.AsSpan( 0x12 ) );
		var seqs = AnimRead.Guids( pak, AnimRead.Ptr( h, 0x18 ), count, where );

		return new AnimRig
		{
			Guid = asset.Guid,
			Name = name ?? AnimRead.StudioName( studio ),
			Bones = AnimRead.ReadStudioBones( studio, where ),
			SequenceGuids = seqs,
		};
	}
}

/// <summary>Small shared readers for the animation formats.</summary>
internal static class AnimRead
{
	public static RPak.PagePtr Ptr( byte[] b, int o ) =>
		new( BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( o + 4 ) ) );

	public static bool IsNull( RPak.PagePtr p ) => p.Index == 0 && p.Offset == 0;

	public static bool InPak( RPak pak, RPak.PagePtr p ) =>
		!IsNull( p ) && p.IsValid && p.Index < pak.PageCount && p.Offset < pak.PageSize( p.Index );

	/// <summary>Bytes from a pointer to the end of its page.</summary>
	public static byte[] ReadToPageEnd( RPak pak, RPak.PagePtr p ) => pak.Read( p, pak.PageSize( p.Index ) - p.Offset );

	/// <summary>
	/// Bytes from a pointer up to <paramref name="end"/> (or the end of its page, if nearer), read again with more
	/// whenever <see cref="Need"/> asks for bytes past what has been read. Reading only what the parsers touch keeps
	/// sequence reads from copying, and decompressing, the rest of a large page.
	/// </summary>
	public sealed class Window
	{
		readonly RPak _pak;
		readonly RPak.PagePtr _at;
		readonly int _limit;

		/// <summary>The bytes read so far, from the pointer on.</summary>
		public byte[] Data { get; private set; }
		/// <summary>Bytes from the pointer to the end of its page.</summary>
		public int Limit => _limit;

		public Window( RPak pak, RPak.PagePtr at, int initial )
		{
			_pak = pak;
			_at = at;
			_limit = pak.PageSize( at.Index ) - at.Offset;
			Data = pak.Read( at, Math.Clamp( initial, 0, _limit ) );
		}

		/// <summary>
		/// Makes sure bytes <c>[0, end)</c> are read, or all of them up to the end of the page, and returns
		/// <see cref="Data"/>. Parsers check offsets against <c>Data.Length</c> after calling this, so they see the same
		/// bounds as with the whole page.
		/// </summary>
		public byte[] Need( long end )
		{
			if ( end <= Data.Length || Data.Length >= _limit )
				return Data;
			var size = (int)Math.Min( _limit, Math.Max( end, Data.Length * 2L ) );
			var bigger = new byte[size];
			Data.CopyTo( bigger, 0 );
			var rest = _pak.Read( _at with { Offset = _at.Offset + Data.Length }, size - Data.Length );
			rest.CopyTo( bigger, Data.Length );
			Data = bigger;
			return Data;
		}
	}

	public static ulong[] Guids( RPak pak, RPak.PagePtr p, int count, string where )
	{
		if ( count == 0 ) return Array.Empty<ulong>();
		if ( count < 0 || count > 65535 || !InPak( pak, p ) || p.Offset + count * 8L > pak.PageSize( p.Index ) )
			throw new InvalidDataException( $"{where}: bad GUID array ({count} at {p})." );
		var b = pak.Read( p, count * 8 );
		var r = new ulong[count];
		for ( var i = 0; i < count; i++ ) r[i] = BinaryPrimitives.ReadUInt64LittleEndian( b.AsSpan( i * 8 ) );
		return r;
	}

	public static int U16( byte[] d, int o ) => BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( o ) );
	public static int I32( byte[] d, int o ) => BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( o ) );
	public static float F32( byte[] d, int o ) => BinaryPrimitives.ReadSingleLittleEndian( d.AsSpan( o ) );

	/// <summary>A u16 offset with the studiohdr bit-0 scaling (see <see cref="ModelAsset.DecodeOffset"/>).</summary>
	public static int Off( byte[] d, int o ) => ModelAsset.DecodeOffset( (ushort)U16( d, o ) );

	public static string String( byte[] d, int offset, int max = 512 )
	{
		if ( offset <= 0 || offset >= d.Length ) return null;
		var n = Math.Min( max, d.Length - offset );
		var end = Array.IndexOf( d, (byte)0, offset, n );
		return Encoding.UTF8.GetString( d, offset, (end < 0 ? offset + n : end) - offset );
	}

	public static string StudioName( byte[] studio ) => String( studio, Off( studio, 0x08 ) );

	/// <summary>
	/// Reads the bones of a studiohdr (model or rig): +0x74 count, +0x76 bone table (0xC each), +0x78 bone data
	/// (0x10 each), +0xDA linear bone table. Same layout as <see cref="ModelAsset"/>.
	/// </summary>
	public static ModelAsset.Bone[] ReadStudioBones( byte[] s, string where )
	{
		var count = U16( s, 0x74 );
		if ( count == 0 ) return Array.Empty<ModelAsset.Bone>();
		if ( count > 1024 ) throw new InvalidDataException( $"{where}: {count} bones." );
		int boneOffset = Off( s, 0x76 ), dataOffset = Off( s, 0x78 ), linear = Off( s, 0xDA );
		int Check( int offset, long length, string what )
		{
			if ( offset < 0 || offset + length > s.Length )
				throw new InvalidDataException( $"{where}: {what} at +0x{offset:X} ({length} bytes) is outside the studiohdr ({s.Length} bytes)." );
			return offset;
		}
		Check( boneOffset, count * 0xC, "bone table" );
		Check( dataOffset, count * 0x10, "bone data table" );

		int lPos = -1, lQuat = -1, lRot = -1, lPose = -1, lScale = -1;
		if ( linear != 0 )
		{
			Check( linear, 18, "linear bone table" );
			if ( U16( s, linear ) != count )
				throw new InvalidDataException( $"{where}: linear bone table has {U16( s, linear )} bones, expected {count}." );
			int L( int i, int size ) => Check( linear + U16( s, linear + 2 + i * 2 ), (long)size * count, "linear bone array" );
			lPos = L( 2, 12 ); lQuat = L( 3, 16 ); lRot = L( 4, 12 ); lPose = L( 5, 48 ); lScale = L( 7, 12 );
		}
		System.Numerics.Vector3 V3( int o ) => new( F32( s, o ), F32( s, o + 4 ), F32( s, o + 8 ) );

		var bones = new ModelAsset.Bone[count];
		for ( var i = 0; i < count; i++ )
		{
			var b = boneOffset + i * 0xC;
			var d = dataOffset + i * 0x10;
			var parent = (short)U16( s, d );
			if ( parent < -1 || parent >= i )
				throw new InvalidDataException( $"{where}: bone {i} has parent {parent}." );
			float[] pose = null;
			System.Numerics.Vector3 pos = default, rot = default, scale = System.Numerics.Vector3.One;
			var quat = System.Numerics.Quaternion.Identity;
			if ( lPos >= 0 )
			{
				pos = V3( lPos + i * 12 );
				quat = new System.Numerics.Quaternion( F32( s, lQuat + i * 16 ), F32( s, lQuat + i * 16 + 4 ), F32( s, lQuat + i * 16 + 8 ), F32( s, lQuat + i * 16 + 12 ) );
				rot = V3( lRot + i * 12 );
				scale = V3( lScale + i * 12 );
				pose = new float[12];
				for ( var k = 0; k < 12; k++ ) pose[k] = F32( s, lPose + i * 48 + k * 4 );
			}
			var nameOffset = b + Off( s, b + 0xA );
			bones[i] = new ModelAsset.Bone( i, String( s, Check( nameOffset, 1, "bone name" ) ) ?? $"bone{i}", parent,
				BinaryPrimitives.ReadUInt32LittleEndian( s.AsSpan( d + 4 ) ), pos, quat, rot, scale, pose,
				String( s, b + Off( s, b + 6 ) ), BinaryPrimitives.ReadUInt32LittleEndian( s.AsSpan( b ) ), s[d + 9] );
		}
		return bones;
	}
}
