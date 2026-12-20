using System;
using System.IO;

namespace ApexMount.Formats;

/// <summary>Decodes one section of Respawn's compressed bone tracks (see <see cref="AnimSequenceFormat"/>).</summary>
internal static class AnimTrackDecoder
{
	/// <summary>Animated rotations are Euler angles (x roll, y pitch, z yaw) in units of pi / 16384.</summary>
	private const float RotationUnit = MathF.PI / 16384f;
	/// <summary>Animated scales are offsets from the bind scale in units of 100 / 32768.</summary>
	private const float ScaleUnit = 100f / 32768f;

	public static int FlagBytes( int boneCount ) => ((boneCount * 6 + 7) / 8 + 1) & ~1;

	public static int BoneFlags( byte[] d, int start, int bone )
	{
		var bit = bone * 6;
		var i = start + (bit >> 3);
		var v = d[i] | (i + 1 < d.Length ? d[i + 1] << 8 : 0);
		return (v >> (bit & 7)) & 0x3F;
	}

	public static void DecodeSection( byte[] d, int start, int frame, ModelAsset.Bone[] bones, AnimBoneTransform[] result, bool delta, string where )
	{
		var off = start + FlagBytes( bones.Length );
		for ( var b = 0; b < bones.Length; b++ )
		{
			var f = BoneFlags( d, start, b );
			if ( f == 0 ) continue;
			if ( off + 2 > d.Length )
				throw new InvalidDataException( $"{where}: bone {b} track is outside the data." );
			var hdr = AnimRead.U16( d, off );
			var size = hdr & 0x1FFF;
			var anim = hdr >> 13;
			if ( size < 2 )
				throw new InvalidDataException( $"{where}: bone {b} track has size {size}." );
			var p = off + 2;
			var t = result[b];
			var pos = t.Position;
			var rot = t.Rotation;
			var scale = t.Scale;

			if ( (f & 1) != 0 )
			{
				if ( (anim & 4) != 0 )
				{
					// f32 scale, then a track descriptor; the value is an offset from the bind position.
					var s = AnimRead.F32( d, p );
					pos = EvalVector( d, p + 4, frame ) * s;
					if ( !delta ) pos = System.Numerics.Vector3.Add( pos, bones[b].Position );
					p += 8;
				}
				else
				{
					pos = Half3( d, p );
					p += 6;
				}
			}
			if ( (f & 2) != 0 )
			{
				if ( (anim & 2) != 0 )
				{
					rot = AngleQuaternion( EvalVector( d, p, frame ) * RotationUnit );
					p += 4;
				}
				else
				{
					rot = Quaternion64( d, p );
					p += 8;
				}
			}
			if ( (f & 4) != 0 )
			{
				if ( (anim & 1) != 0 )
				{
					scale = EvalVector( d, p, frame ) * ScaleUnit;
					if ( !delta ) scale = System.Numerics.Vector3.Add( scale, bones[b].Scale );
					p += 4;
				}
				else
				{
					scale = Half3( d, p );
					p += 6;
				}
			}
			result[b] = new AnimBoneTransform( pos, rot, scale );
			off += size;
		}
	}

	/// <summary>One bone record of a section whose channels are animated (track descriptor offsets, -1 when static).</summary>
	internal readonly record struct AnimatedRecord( int Bone, int PosDesc, float PosScale, int RotDesc, int ScaleDesc );

	/// <summary>
	/// Parses the bone records of one section once, for decoding many of its frames: static channels are written into
	/// <paramref name="pose"/> (which starts as the pose <see cref="DecodeSection"/> would start from), and the bones with
	/// animated channels are returned. Throws where <see cref="DecodeSection"/> would.
	/// </summary>
	public static AnimatedRecord[] ParseSection( byte[] d, int start, ModelAsset.Bone[] bones, AnimBoneTransform[] pose, string where )
	{
		var off = start + FlagBytes( bones.Length );
		var records = new System.Collections.Generic.List<AnimatedRecord>();
		for ( var b = 0; b < bones.Length; b++ )
		{
			var f = BoneFlags( d, start, b );
			if ( f == 0 ) continue;
			if ( off + 2 > d.Length )
				throw new InvalidDataException( $"{where}: bone {b} track is outside the data." );
			var hdr = AnimRead.U16( d, off );
			var size = hdr & 0x1FFF;
			var anim = hdr >> 13;
			if ( size < 2 )
				throw new InvalidDataException( $"{where}: bone {b} track has size {size}." );
			var p = off + 2;
			var t = pose[b];
			var pos = t.Position;
			var rot = t.Rotation;
			var scale = t.Scale;
			int posDesc = -1, rotDesc = -1, scaleDesc = -1;
			var posScale = 0f;

			if ( (f & 1) != 0 )
			{
				if ( (anim & 4) != 0 )
				{
					posScale = AnimRead.F32( d, p );
					posDesc = p + 4;
					p += 8;
				}
				else
				{
					pos = Half3( d, p );
					p += 6;
				}
			}
			if ( (f & 2) != 0 )
			{
				if ( (anim & 2) != 0 )
				{
					rotDesc = p;
					p += 4;
				}
				else
				{
					rot = Quaternion64( d, p );
					p += 8;
				}
			}
			if ( (f & 4) != 0 )
			{
				if ( (anim & 1) != 0 )
				{
					scaleDesc = p;
					p += 4;
				}
				else
				{
					scale = Half3( d, p );
					p += 6;
				}
			}
			pose[b] = new AnimBoneTransform( pos, rot, scale );
			if ( posDesc >= 0 || rotDesc >= 0 || scaleDesc >= 0 )
				records.Add( new AnimatedRecord( b, posDesc, posScale, rotDesc, scaleDesc ) );
			off += size;
		}
		return records.ToArray();
	}

	/// <summary>
	/// Decodes an animated bone at several frames of its section (<paramref name="locals"/>, ascending and distinct),
	/// walking each track once: exactly the values <see cref="DecodeSection"/> gives for each frame (same arithmetic,
	/// same order). <paramref name="pose"/> is the bone's pose with its static channels (from <see cref="ParseSection"/>).
	/// <paramref name="write"/> gets each local frame's index in <paramref name="locals"/> and the transform.
	/// <paramref name="x"/>, <paramref name="y"/> and <paramref name="z"/> are scratch arrays as long as the frames.
	/// </summary>
	public static void DecodeBone( byte[] d, AnimatedRecord r, int[] locals, ModelAsset.Bone bind, AnimBoneTransform pose, bool delta,
		float[] x, float[] y, float[] z, AnimBoneTransform[] result )
	{
		var n = locals.Length;
		for ( var j = 0; j < n; j++ )
			result[j] = pose;
		if ( r.PosDesc >= 0 )
		{
			EvalVectorFrames( d, r.PosDesc, locals, x, y, z );
			for ( var j = 0; j < n; j++ )
			{
				var pos = new System.Numerics.Vector3( x[j], y[j], z[j] ) * r.PosScale;
				if ( !delta ) pos = System.Numerics.Vector3.Add( pos, bind.Position );
				result[j] = result[j] with { Position = pos };
			}
		}
		if ( r.RotDesc >= 0 )
		{
			EvalVectorFrames( d, r.RotDesc, locals, x, y, z );
			// Tracks often hold a value for several frames: reuse the quaternion while the angles are the same.
			var rot = System.Numerics.Quaternion.Identity;
			for ( var j = 0; j < n; j++ )
			{
				if ( j == 0 || !SameBits( x[j], x[j - 1] ) || !SameBits( y[j], y[j - 1] ) || !SameBits( z[j], z[j - 1] ) )
					rot = AngleQuaternion( new System.Numerics.Vector3( x[j], y[j], z[j] ) * RotationUnit );
				result[j] = result[j] with { Rotation = rot };
			}
		}
		if ( r.ScaleDesc >= 0 )
		{
			EvalVectorFrames( d, r.ScaleDesc, locals, x, y, z );
			for ( var j = 0; j < n; j++ )
			{
				var scale = new System.Numerics.Vector3( x[j], y[j], z[j] ) * ScaleUnit;
				if ( !delta ) scale = System.Numerics.Vector3.Add( scale, bind.Scale );
				result[j] = result[j] with { Scale = scale };
			}
		}
	}

	static bool SameBits( float a, float b ) => BitConverter.SingleToInt32Bits( a ) == BitConverter.SingleToInt32Bits( b );

	/// <summary><see cref="EvalVector"/> at several frames (ascending), walking each component's track once.</summary>
	static void EvalVectorFrames( byte[] d, int desc, int[] frames, float[] x, float[] y, float[] z )
	{
		var v = AnimRead.U16( d, desc );
		var data = desc + (v & 0x1FFF);
		var mask = v >> 13;
		if ( (mask & 4) != 0 ) EvalTrackFrames( d, data, frames, x ); else Array.Clear( x );
		if ( (mask & 2) != 0 ) EvalTrackFrames( d, data + 2 * d[desc + 2], frames, y ); else Array.Clear( y );
		if ( (mask & 1) != 0 ) EvalTrackFrames( d, data + 2 * d[desc + 3], frames, z ); else Array.Clear( z );
	}

	/// <summary>
	/// <see cref="EvalTrack"/> at several frames (ascending), walking the track's blocks once. Ends of data, empty blocks
	/// and the block limit give the same values as <see cref="EvalTrack"/>, and the same errors are thrown when a frame
	/// needs a block that is unknown or outside the data.
	/// </summary>
	public static void EvalTrackFrames( byte[] d, int at, int[] frames, float[] result )
	{
		var last = 0f;
		var j = 0;
		var first = 0; // frame at the start of the current block
		for ( var guard = 0; guard < 4096 && j < frames.Length; guard++ )
		{
			if ( at + 2 > d.Length ) break;
			int type = d[at], count = d[at + 1];
			if ( count == 0 ) break;
			var blockSize = BlockSize( type, count );
			if ( blockSize < 0 ) throw new InvalidDataException( $"unknown track block type {type} at 0x{at:X}" );
			if ( at + blockSize > d.Length ) throw new InvalidDataException( $"track block at 0x{at:X} (type {type}, {count} frames) is outside the data" );
			while ( j < frames.Length && frames[j] - first < count )
			{
				result[j] = BlockValue( d, at, type, count, frames[j] - first );
				j++;
			}
			if ( j < frames.Length )
				last = BlockValue( d, at, type, count, count - 1 );
			at += blockSize;
			first += count;
		}
		for ( ; j < frames.Length; j++ )
			result[j] = last;
	}

	/// <summary>Value <paramref name="i"/> (0 to count - 1) of one track block, as in <see cref="EvalTrack"/>.</summary>
	static float BlockValue( byte[] d, int at, int type, int count, int i )
	{
		float v;
		if ( type == 0 )
			v = (short)AnimRead.U16( d, at + 2 + i * 2 );
		else if ( type == 1 )
		{
			v = (short)AnimRead.U16( d, at + 2 );
			if ( i > 0 ) v += (sbyte)d[at + 3 + i];
		}
		else
		{
			int terms, bits;
			if ( type < 8 ) { terms = type - 2; bits = 0; }
			else { terms = (type - 8) % 6; bits = type < 14 ? 2 : 4; }
			v = (short)AnimRead.U16( d, at + 2 );
			float x = count > 1 ? i / (float)(count - 1) : 0;
			float xp = 1;
			for ( var k = 0; k < terms; k++ )
			{
				xp *= x;
				v += (short)AnimRead.U16( d, at + 4 + k * 2 ) * xp;
			}
			if ( bits > 0 )
			{
				var bitPos = i * bits;
				var byteAt = at + 4 + terms * 2 + (bitPos >> 3);
				var r = (d[byteAt] >> (bitPos & 7)) & ((1 << bits) - 1);
				v += 2 * r + 1 - (1 << bits);
			}
		}
		// Values are i16: polynomial blocks can overshoot and wrap.
		if ( v > 32767f ) v -= 65536f;
		else if ( v < -32768f ) v += 65536f;
		return v;
	}

	/// <summary>Source's AngleQuaternion for a RadianEuler (x = roll, y = pitch, z = yaw).</summary>
	internal static System.Numerics.Quaternion AngleQuaternion( System.Numerics.Vector3 a )
	{
		float sr = MathF.Sin( a.X * 0.5f ), cr = MathF.Cos( a.X * 0.5f );
		float sp = MathF.Sin( a.Y * 0.5f ), cp = MathF.Cos( a.Y * 0.5f );
		float sy = MathF.Sin( a.Z * 0.5f ), cy = MathF.Cos( a.Z * 0.5f );
		float srXcp = sr * cp, crXsp = cr * sp, crXcp = cr * cp, srXsp = sr * sp;
		return new System.Numerics.Quaternion(
			srXcp * cy - crXsp * sy,
			crXsp * cy + srXcp * sy,
			crXcp * sy - srXsp * cy,
			crXcp * cy + srXsp * sy );
	}

	/// <summary>Evaluates a 3 component track at a frame. <paramref name="desc"/> is the 4 byte track descriptor.</summary>
	public static System.Numerics.Vector3 EvalVector( byte[] d, int desc, int frame )
	{
		var v = AnimRead.U16( d, desc );
		var data = desc + (v & 0x1FFF);
		var mask = v >> 13;
		float x = 0, y = 0, z = 0;
		if ( (mask & 4) != 0 ) x = EvalTrack( d, data, frame );
		if ( (mask & 2) != 0 ) y = EvalTrack( d, data + 2 * d[desc + 2], frame );
		if ( (mask & 1) != 0 ) z = EvalTrack( d, data + 2 * d[desc + 3], frame );
		return new System.Numerics.Vector3( x, y, z );
	}

	/// <summary>
	/// Checks the structure of one section: every track covers exactly <paramref name="frames"/> frames and ends before
	/// the next track, and the bone records chain. Returns null when consistent, else a description of the problem.
	/// <paramref name="end"/> returns the offset just past the last record.
	/// </summary>
	public static string ValidateSection( byte[] d, int start, int frames, int boneCount, out int end )
	{
		var off = start + FlagBytes( boneCount );
		end = off;
		for ( var b = 0; b < boneCount; b++ )
		{
			var f = BoneFlags( d, start, b );
			if ( f == 0 ) continue;
			if ( (f & ~7) != 0 ) return $"bone {b}: unknown flags 0x{f:X}";
			if ( off + 2 > d.Length ) return $"bone {b}: record outside the data";
			var hdr = AnimRead.U16( d, off );
			int size = hdr & 0x1FFF, anim = hdr >> 13;
			if ( (anim & ~f & 7) != 0 && ((anim >> 2 & 1) > (f & 1) || (anim >> 1 & 1) > (f >> 1 & 1) || (anim & 1) > (f >> 2 & 1)) )
				return $"bone {b}: animated channels 0x{anim:X} not in flags 0x{f:X}";
			var recEnd = off + size;
			if ( recEnd > d.Length ) return $"bone {b}: record outside the data";
			var p = off + 2;
			var descs = new System.Collections.Generic.List<int>();
			if ( (f & 1) != 0 ) { if ( (anim & 4) != 0 ) { descs.Add( p + 4 ); p += 8; } else p += 6; }
			if ( (f & 2) != 0 ) { if ( (anim & 2) != 0 ) { descs.Add( p ); p += 4; } else p += 8; }
			if ( (f & 4) != 0 ) { if ( (anim & 1) != 0 ) { descs.Add( p ); p += 4; } else p += 6; }
			if ( p > recEnd ) return $"bone {b}: fixed part overruns the record";
			// Track starts, in order, then each must end before the next one.
			var starts = new System.Collections.Generic.List<int>();
			foreach ( var desc in descs )
			{
				var v = AnimRead.U16( d, desc );
				var data = desc + (v & 0x1FFF);
				var mask = v >> 13;
				if ( mask == 0 ) return $"bone {b}: empty component mask";
				if ( (mask & 4) != 0 ) starts.Add( data );
				if ( (mask & 2) != 0 ) starts.Add( data + 2 * d[desc + 2] );
				if ( (mask & 1) != 0 ) starts.Add( data + 2 * d[desc + 3] );
			}
			starts.Sort();
			for ( var i = 0; i < starts.Count; i++ )
			{
				var limit = i + 1 < starts.Count ? starts[i + 1] : recEnd;
				var at = starts[i];
				var total = 0;
				while ( total < frames )
				{
					if ( at + 2 > limit ) return $"bone {b}: track {i} ends after {total} of {frames} frames";
					var bs = BlockSize( d[at], d[at + 1] );
					if ( bs < 0 ) return $"bone {b}: track {i} has unknown block type {d[at]}";
					if ( d[at + 1] == 0 ) return $"bone {b}: track {i} has an empty block";
					total += d[at + 1];
					at += bs;
				}
				if ( total != frames ) return $"bone {b}: track {i} covers {total} frames, expected {frames}";
				if ( at > limit || limit - at > 1 ) return $"bone {b}: track {i} ends at 0x{at:X}, next starts at 0x{limit:X}";
			}
			off = recEnd;
		}
		end = off;
		return null;
	}

	/// <summary>Bytes taken by a track block; -1 for an unknown type.</summary>
	public static int BlockSize( int type, int count )
	{
		if ( type == 0 ) return 2 + count * 2;
		if ( type == 1 ) return 4 + (count & ~1); // i16 base, count - 1 i8 offsets, padded to 2 bytes
		if ( type < 8 ) return 4 + (type - 2) * 2;
		if ( type < 20 )
		{
			var bits = type < 14 ? 2 : 4;
			var terms = (type - 8) % 6;
			return 4 + terms * 2 + ((count * bits + 15) >> 4) * 2;
		}
		return -1;
	}

	/// <summary>
	/// Evaluates one track (one component) at a frame, in raw i16 units. A track is a run of blocks, each starting
	/// <c>u8 type, u8 frames</c>:
	/// type 0 = <c>frames</c> raw i16 values; type 1 = i16 first value then <c>frames - 1</c> i8 offsets from it;
	/// types 2..7 = i16 base then <c>type - 2</c> i16 coefficients of a polynomial in <c>x = i / (frames - 1)</c>;
	/// types 8..19 = the same with <c>(type - 8) % 6</c> coefficients plus a per-frame residual of 2 bits
	/// (types 8..13) or 4 bits (types 14..19), packed LSB first, worth <c>2r + 1 - 2^bits</c>.
	/// </summary>
	public static float EvalTrack( byte[] d, int at, int frame )
	{
		var last = 0f;
		for ( var guard = 0; guard < 4096; guard++ )
		{
			if ( at + 2 > d.Length ) return last;
			int type = d[at], count = d[at + 1];
			if ( count == 0 ) return last;
			var blockSize = BlockSize( type, count );
			if ( blockSize < 0 ) throw new InvalidDataException( $"unknown track block type {type} at 0x{at:X}" );
			if ( at + blockSize > d.Length ) throw new InvalidDataException( $"track block at 0x{at:X} (type {type}, {count} frames) is outside the data" );
			var v = BlockValue( d, at, type, count, Math.Min( frame, count - 1 ) );
			if ( frame < count ) return v;
			last = v;
			at += blockSize;
			frame -= count;
		}
		return last;
	}

	public static System.Numerics.Vector3 Half3( byte[] d, int p ) =>
		new( Half( AnimRead.U16( d, p ) ), Half( AnimRead.U16( d, p + 2 ) ), Half( AnimRead.U16( d, p + 4 ) ) );

	public static float Half( int h )
	{
		var sign = (h >> 15) != 0 ? -1f : 1f;
		var exp = (h >> 10) & 0x1F;
		var mant = h & 0x3FF;
		if ( exp == 0 ) return sign * mant * (1f / 16777216f); // 2^-24
		if ( exp == 31 ) return mant == 0 ? sign * float.PositiveInfinity : float.NaN;
		return sign * (1 + mant / 1024f) * MathF.Pow( 2, exp - 15 );
	}

	/// <summary>Source's Quaternion64: x, y, z as 21 bit unsigned (bias 2^20), w from unit length, sign bit 63.</summary>
	public static System.Numerics.Quaternion Quaternion64( byte[] d, int p )
	{
		var raw = BitConverter.ToUInt64( d, p );
		float x = ((int)(raw & 0x1FFFFF) - 1048576) * (1f / 1048576.5f);
		float y = ((int)((raw >> 21) & 0x1FFFFF) - 1048576) * (1f / 1048576.5f);
		float z = ((int)((raw >> 42) & 0x1FFFFF) - 1048576) * (1f / 1048576.5f);
		var w = MathF.Sqrt( MathF.Max( 0, 1 - x * x - y * y - z * z ) );
		if ( (raw >> 63) != 0 ) w = -w;
		return new System.Numerics.Quaternion( x, y, z, w );
	}
}
