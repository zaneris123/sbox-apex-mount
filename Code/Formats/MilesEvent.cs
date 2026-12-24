using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// A sound event of a <see cref="MilesBank"/>, what the game asks for when something makes a sound: one or more voices that
/// start together. It's a list of steps, each a u16 type and a u16 size in dwords. A type whose low byte is 0 (or 0x10) starts a sound,
/// 8 (or 0x18) other events: u32 how many, u32, then where the name of each is in the string table, u32 ("/general/" and the
/// event's name). The rest, which stop sounds or set limits, aren't read. Of a step that starts a sound, little-endian:
/// <code>
/// 0x10 f32 gain   0x14 f32 pitch ratio   0x18 f32 distance scale, times 0x4C   0x20 u32 curve of the volume in dB over distance (-1: none)
/// 0x3C pitch in semitones   0x40 volume in dB   0x54 delay in ms: values (see <see cref="MilesValue"/>)
/// 0x76 u16 rest   0x78 u16 layers, which end at "rest"   0x7A u16 sounds   0x7C u16 end of the sounds: offsets in dwords from the step's start
///
/// layer: u32 root of its sounds, in dwords after "sounds" (-1: none)   u32 size and flags   f32 not known
///        u8 number of values, the type of each (three u8, or seven for more than three), then the values, u32 each
///        type: low half 0 volume in dB, 1 pitch in semitones, 2 delay in ms, 3 not known. They add to the step's.
/// sounds: a tree of { u8 kind, u8 weight, u16 children }. With children: 8 bytes, then the offset of each, u16, in dwords from the
///        root. Without: u32 the sound's number in the bank (-1: silence). One sound is picked each time.
/// rest:  +0x08 u16 number of rules   +0x38 the pause before it starts again, in ms: a value   +0x40 u32 how often the sound plays (0:
///        until it's stopped)   +0x64 the rules, 36 bytes each. One that begins with u16 0, u8 4, u8 1, u8 3 starts it again when it ends.
/// </code>
/// </summary>
public sealed class MilesEvent
{
	const int StepHeaderSize = 0x80;
	const int MaxTreeDepth = 8;

	/// <summary>Its voices: one for each layer of each step that starts a sound.</summary>
	public IReadOnlyList<MilesVoice> Voices { get; }

	/// <summary>The names of the events it starts besides.</summary>
	public IReadOnlyList<string> Events { get; }

	internal MilesEvent( ReadOnlySpan<byte> data, MilesCurves curves, int soundCount )
	{
		const int startSound = 0, startEvents = 8, optional = 0x10;
		var voices = new List<MilesVoice>();
		var events = new List<string>();
		for ( var at = 0; at + 4 <= data.Length; )
		{
			var type = data[at] & ~optional;
			var size = U16( data, at + 2 ) * 4;
			if ( size == 0 || at + size > data.Length )
				throw new InvalidDataException( "A step of the sound event is larger than the event." );
			if ( type == startSound && size >= StepHeaderSize )
			{
				try
				{
					ReadStep( data.Slice( at, size ), curves, soundCount, voices );
				}
				catch ( Exception e ) when ( e is IndexOutOfRangeException or ArgumentException )
				{
					throw new InvalidDataException( "A step of the sound event refers to data outside of it." );
				}
			}
			else if ( type == startEvents )
			{
				const int names = 12;
				for ( var name = at + names; name < at + size; name += 4 )
					events.Add( curves.ReadName( U32( data, name ) ).Split( '/' )[^1] );
			}
			at += size;
		}
		Voices = voices;
		Events = events;
	}

	static void ReadStep( ReadOnlySpan<byte> step, MilesCurves curves, int soundCount, List<MilesVoice> voices )
	{
		var layer = U16( step, 0x78 ) * 4;
		var rest = U16( step, 0x76 ) * 4;
		var sounds = U16( step, 0x7A ) * 4;
		var end = Math.Min( U16( step, 0x7C ) * 4, step.Length );
		var falloff = U32( step, 0x20 );
		var loops = (int)U32( step, rest + 0x40 );
		var volume = curves.ReadValue( U32( step, 0x40 ) );
		var pitch = curves.ReadValue( U32( step, 0x3C ) );
		var delay = curves.ReadValue( U32( step, 0x54 ) );
		MilesValue? pause = StartsAgain( step[rest..] ) ? curves.ReadValue( U32( step, rest + 0x38 ) ) : null;

		while ( layer < rest )
		{
			var root = U32( step, layer );
			var count = step[layer + 12];
			var types = step.Slice( layer + 13, count > 3 ? 7 : 3 );
			if ( count > types.Length )
				throw new InvalidDataException( "A layer of the sound event has too many values." );
			layer += 13 + types.Length;

			var volumes = new List<MilesValue> { volume };
			var pitches = new List<MilesValue> { pitch };
			var delays = new List<MilesValue> { delay };
			for ( var i = 0; i < count; i++, layer += 4 )
				((types[i] & 0xF) switch { 0 => volumes, 1 => pitches, 2 => delays, _ => null })?.Add( curves.ReadValue( U32( step, layer ) ) );
			if ( root == uint.MaxValue )
				continue;

			var choices = new List<int>();
			ReadSounds( step[..end], sounds + (int)root * 4, sounds + (int)root * 4, choices, soundCount, 0 );
			if ( choices.Count > 0 )
				voices.Add( new MilesVoice
				{
					Sounds = choices,
					Plays = loops,
					Pause = pause,
					Gain = F32( step, 0x10 ),
					PitchRatio = F32( step, 0x14 ),
					DistanceScale = F32( step, 0x18 ) * F32( step, 0x4C ),
					Falloff = falloff == uint.MaxValue ? null : curves.ReadCurve( falloff ),
					Volume = volumes,
					Pitch = pitches,
					Delay = delays,
				} );
		}
	}

	static bool StartsAgain( ReadOnlySpan<byte> rest )
	{
		const int rules = 0x64, ruleSize = 36;
		ReadOnlySpan<byte> again = [0, 0, 4, 1, 3, 0, 0, 0];
		for ( int i = 0, count = U16( rest, 8 ); i < count && rules + (i + 1) * ruleSize <= rest.Length; i++ )
			if ( rest.Slice( rules + i * ruleSize, again.Length ).SequenceEqual( again ) )
				return true;
		return false;
	}

	static void ReadSounds( ReadOnlySpan<byte> step, int root, int node, List<int> sounds, int soundCount, int depth )
	{
		if ( depth > MaxTreeDepth )
			throw new InvalidDataException( "The sounds of the sound event are nested too deeply." );
		var children = U16( step, node + 2 );
		if ( children == 0 )
		{
			if ( U32( step, node + 4 ) is var sound && sound < soundCount )
				sounds.Add( (int)sound );
			return;
		}
		for ( var i = 0; i < children; i++ )
			ReadSounds( step, root, root + U16( step, node + 12 + i * 2 ) * 4, sounds, soundCount, depth + 1 );
	}

	/// <summary>
	/// Unpacks the data of an event: u16 size, u16 packed size, then runs of bytes and of repeats of what came before:
	/// <code>
	/// u8 token: low half n, how many bytes follow (15: plus a length), those bytes, then a repeat, by the high half k:
	///   k &lt; 15     u16 distance back; k + 4 bytes
	///   k = 15     u8 x. From 0x80: distance (x &amp; 7), 0 for 8; (x >> 3 &amp; 15) + 4 bytes, plus a length if that half is 15
	///              below 0x80: u16 distance; x + 19 bytes, plus a length if x is 0x7F
	/// length: u8, and from 192 another u8 times 64
	/// </code>
	/// The last token has no repeat. When 8 bytes are left on both sides they are as they are, whatever the token says.
	/// </summary>
	internal static byte[] Unpack( ReadOnlySpan<byte> packed, int size )
	{
		if ( packed.Length == size )
			return packed.ToArray();

		var data = new byte[size];
		int from = 0, to = 0;
		try
		{
			while ( true )
			{
				var token = packed[from++];
				var run = token & 0xF;
				if ( packed.Length - from == 8 && size - to == 8 )
					run = 8;
				else if ( run == 15 )
					run += ReadLength( packed, ref from );
				packed.Slice( from, run ).CopyTo( data.AsSpan( to ) );
				from += run;
				to += run;
				if ( from >= packed.Length )
					break;

				var length = token >> 4;
				int distance;
				if ( length < 15 )
				{
					distance = U16( packed, from );
					from += 2;
				}
				else
				{
					var more = packed[from++];
					if ( more >= 0x80 )
					{
						distance = (more & 7) == 0 ? 8 : more & 7;
						length = more >> 3 & 15;
						if ( length == 15 )
							length += ReadLength( packed, ref from );
					}
					else
					{
						distance = U16( packed, from );
						from += 2;
						length += more;
						if ( more == 0x7F )
							length += ReadLength( packed, ref from );
					}
				}
				if ( distance == 0 || distance > to )
					throw new InvalidDataException( "The sound event's data is damaged." );
				for ( var end = to + length + 4; to < end; to++ )
					data[to] = data[to - distance];
			}
		}
		catch ( Exception e ) when ( e is IndexOutOfRangeException or ArgumentException )
		{
			throw new InvalidDataException( "The sound event's data is damaged." );
		}
		if ( to != size )
			throw new InvalidDataException( "The sound event's data is damaged." );
		return data;
	}

	static int ReadLength( ReadOnlySpan<byte> packed, ref int from )
	{
		int length = packed[from++];
		return length < 192 ? length : length + (packed[from++] << 6);
	}

	static ushort U16( ReadOnlySpan<byte> data, int at ) => BinaryPrimitives.ReadUInt16LittleEndian( data[at..] );
	static uint U32( ReadOnlySpan<byte> data, int at ) => BinaryPrimitives.ReadUInt32LittleEndian( data[at..] );
	static float F32( ReadOnlySpan<byte> data, int at ) => BinaryPrimitives.ReadSingleLittleEndian( data[at..] );
}

/// <summary>A voice of a <see cref="MilesEvent"/>: one of some sounds, how loud and how high.</summary>
public sealed class MilesVoice
{
	/// <summary>The sounds in the bank one of which is played each time.</summary>
	public IReadOnlyList<int> Sounds { get; init; }

	/// <summary>How often the sound plays in a row. 0: until it's stopped.</summary>
	public int Plays { get; init; }

	/// <summary>How long after it ended it starts again, with another of its sounds, in milliseconds. Null when it doesn't.</summary>
	public MilesValue? Pause { get; init; }

	public float Gain { get; init; }
	public float PitchRatio { get; init; }
	public float DistanceScale { get; init; }

	/// <summary>The volume in dB over the distance. Null when it's as loud everywhere.</summary>
	public MilesCurve Falloff { get; init; }

	/// <summary>Added up: the volume in dB, the pitch in semitones and the delay in milliseconds.</summary>
	public IReadOnlyList<MilesValue> Volume { get; init; }
	public IReadOnlyList<MilesValue> Pitch { get; init; }
	public IReadOnlyList<MilesValue> Delay { get; init; }
}

/// <summary>A number in a sound event: anything between two, or what a curve gives.</summary>
public readonly record struct MilesValue( float Min, float Max, MilesCurve Curve );

/// <summary>
/// A curve of a sound event over a variable of the game, such as "AmmoClipPct". How its pieces are shaped follows the Titanfall 2
/// support of Facepunch's sbox-mounts.
/// </summary>
/// <param name="Variable">The variable's name. Null for the distance to the listener, or whatever else the curve's place in the event means.</param>
/// <param name="X">Where each piece starts. The last goes on forever.</param>
/// <param name="Pieces">The pieces.</param>
public sealed record MilesCurve( string Variable, float[] X, MilesCurve.Piece[] Pieces )
{
	/// <summary>
	/// A piece from one value to another. A and B shape it: as angles of the slopes at its ends for a smooth one, as the part of
	/// the curve to use for an eased one.
	/// </summary>
	public readonly record struct Piece( float Start, float End, float A, float B, byte Shape );

	const byte Straight = 0, Smooth = 1, Hold = 2, Square = 3, Decibels = 4, HalfDecibels = 5, Cube = 6;
	/// <summary>Added to the eased shapes: the other way round.</summary>
	const byte Mirrored = 0x10;

	public float At( float x )
	{
		// Also for one that isn't a number.
		if ( !(x > X[0]) )
			return Pieces[0].Start;
		var i = X.Length - 1;
		if ( x >= X[i] )
			return Pieces[i].End;
		while ( x < X[i] )
			i--;

		var piece = Pieces[i];
		var span = X[i + 1] - X[i];
		var rise = piece.End - piece.Start;
		var t = (x - X[i]) / span;
		switch ( piece.Shape )
		{
			case Straight:
				return piece.Start + rise * t;
			case Smooth:
				var first = MathF.Tan( piece.A ) * span;
				var last = MathF.Tan( piece.B ) * span;
				return piece.Start + t * (first + t * (3 * rise - 2 * first - last + t * (first + last - 2 * rise)));
			case Hold:
				return piece.Start;
			default:
				if ( piece.A == piece.B )
					return piece.Start + rise * Ease( piece.Shape, t );
				var from = Ease( piece.Shape, piece.A );
				var part = Ease( piece.Shape, piece.B ) - from;
				return part == 0 ? piece.Start : piece.Start + rise * (Ease( piece.Shape, piece.A + (piece.B - piece.A) * t ) - from) / part;
		}
	}

	static float Ease( byte shape, float t )
	{
		const float quietest = 96f;
		if ( (shape & Mirrored) != 0 )
			return 1 - Ease( (byte)(shape & ~Mirrored), 1 - t );
		var eased = shape switch
		{
			Square => t * t,
			Cube => t * t * t,
			// Levels in dB, for two different ways to count them.
			Decibels => 1 + 14.476482f * MathF.Log( Math.Max( t, 1e-4f ) ) / quietest,
			HalfDecibels => 1 + 10 * MathF.Log10( Math.Max( t, 1e-10f ) ) / quietest,
			_ => t,
		};
		return Math.Clamp( eased, 0, 1 );
	}
}

/// <summary>
/// Reads the numbers and curves the bank's events share. A number of an event is a float, or where in the bank's curves it's described
/// (which no float worth writing down looks like):
/// <code>
/// u8 points n   u8   u16   u32 name of the variable (-1: none)
/// n = 0:  f32 lowest   f32 highest: a random number
/// else:   f32 x[n]   { f32 start, end, a, b   u8 shape, before the first, after the last   u8 }[n]
/// </code>
/// </summary>
internal sealed class MilesCurves( byte[] data, Func<uint, string> readName )
{
	const int HeaderSize = 8, PieceSize = 20;

	readonly Dictionary<uint, MilesCurve> _curves = new();

	public string ReadName( uint offset ) => readName( offset );

	public MilesValue ReadValue( uint value )
	{
		if ( value == 0 || value >= data.Length )
		{
			var number = BitConverter.UInt32BitsToSingle( value );
			return float.IsFinite( number ) ? new MilesValue( number, number, null ) : default;
		}
		if ( Slice( value, 1 )[0] != 0 )
			return new MilesValue( 0, 0, ReadCurve( value ) );
		var range = Slice( value + HeaderSize, 8 );
		return new MilesValue( BinaryPrimitives.ReadSingleLittleEndian( range ), BinaryPrimitives.ReadSingleLittleEndian( range[4..] ), null );
	}

	public MilesCurve ReadCurve( uint offset )
	{
		lock ( _curves )
		{
			if ( _curves.TryGetValue( offset, out var curve ) )
				return curve;

			var header = Slice( offset, HeaderSize );
			int count = header[0];
			if ( count == 0 )
				throw new InvalidDataException( "A curve of the sound bank has no points." );
			var name = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
			var body = Slice( offset + HeaderSize, count * (4 + PieceSize) );
			var x = new float[count];
			var pieces = new MilesCurve.Piece[count];
			for ( var i = 0; i < count; i++ )
			{
				x[i] = BinaryPrimitives.ReadSingleLittleEndian( body[(i * 4)..] );
				var piece = body.Slice( count * 4 + i * PieceSize, PieceSize );
				pieces[i] = new MilesCurve.Piece( BinaryPrimitives.ReadSingleLittleEndian( piece ), BinaryPrimitives.ReadSingleLittleEndian( piece[4..] ),
					BinaryPrimitives.ReadSingleLittleEndian( piece[8..] ), BinaryPrimitives.ReadSingleLittleEndian( piece[12..] ), piece[16] );
			}
			return _curves[offset] = new MilesCurve( name == uint.MaxValue ? null : readName( name ), x, pieces );
		}
	}

	ReadOnlySpan<byte> Slice( uint offset, int size ) =>
		offset + (long)size <= data.Length ? data.AsSpan( (int)offset, size ) : throw new InvalidDataException( "The sound bank is damaged: a curve is outside its data." );
}
