using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// The operators of particle systems that are understood, by class id. The ids are Apex's: every operator class in alphabetical
/// order. They have no names in the paks; the names come from older paks, whose operators had them and carry the same GUIDs
/// as today's (30,533 operators in both). Most are Source's own, with its parameters in its order, given here as the offset
/// each has in <see cref="EffectOperator"/>.
/// </summary>
public enum EffectOperatorType : ushort
{
	/// <summary>0 start alpha, 4 end alpha, 8 start fade in, C end fade in, 10 start fade out, 14 end fade out.</summary>
	AlphaFadeAndDecay = 0x00,
	/// <summary>0 min, 4 max, 8 exponent, C proportional to the lifetime.</summary>
	AlphaFadeInRandom = 0x02,
	/// <summary>0 share of the lifetime.</summary>
	AlphaFadeInSimple = 0x03,
	/// <summary>0 min, 4 max, 8 exponent, C proportional to the lifetime, D ease, 10 bias.</summary>
	AlphaFadeOutRandom = 0x04,
	/// <summary>0 share of the lifetime.</summary>
	AlphaFadeOutSimple = 0x05,
	/// <summary>0 min, 4 max (both 0 to 255), 10 exponent.</summary>
	AlphaRandom = 0x06,
	/// <summary>8 bounce, C slide, 14 radius scale, 18 brushes only, AC kill on collision.</summary>
	CollisionViaTraces = 0x0A,
	/// <summary>0 color, 4 start, 8 end, C ease.</summary>
	ColorFade = 0x0B,
	/// <summary>18 and 1C colors, 20 how much the light there tints them, 28 and 2C brightness.</summary>
	ColorLitPerParticle = 0x0D,
	/// <summary>18 and 1C colors, 20 how much the light there tints them, 34 and 38 brightness.</summary>
	ColorRandom = 0x0E,
	EmitDecal = 0x17,
	/// <summary>0 start, 4 duration, 18 min rate, 1C max rate.</summary>
	EmitNoise = 0x18,
	/// <summary>0 distance between particles, 4 start.</summary>
	EmitOverDistance = 0x19,
	/// <summary>0 start, 4 count to keep alive.</summary>
	EmitMaintainCount = 0x1A,
	/// <summary>0 start, 4 rate, 8 duration (0: for good).</summary>
	EmitContinuously = 0x1B,
	/// <summary>0 start, 4 latest start (-1: none), 8 min count (-1: none), C count.</summary>
	EmitInstantaneously = 0x1D,
	/// <summary>0 sixteen (time, value) points, 80 loops, 84 seconds, 88 time is in lifetimes, 8C field, 90 <see cref="EffectOutput"/>, 98 and 9C output range.</summary>
	GraphScalar = 0x21,
	/// <summary>0 field, 4 scale. The parent particle's value, every frame.</summary>
	InheritAttributeFromParent = 0x23,
	/// <summary>0 scale, 4 field. The parent particle's value, at the start.</summary>
	InheritInitialValueFromParent = 0x24,
	/// <summary>0 seconds, 4 field, 8 value.</summary>
	LerpEndCapScalar = 0x27,
	/// <summary>0 start, 4 end, 8 field, C value.</summary>
	LerpInitialScalar = 0x28,
	LifespanDecay = 0x29,
	LifespanMinimumAlphaDecay = 0x2A,
	LifespanMinimumRadiusDecay = 0x2B,
	LifespanMinimumVelocityDecay = 0x2D,
	/// <summary>0 min, 4 max, 8 exponent.</summary>
	LifetimeRandom = 0x32,
	/// <summary>0 gravity, C drag.</summary>
	MovementBasic = 0x37,
	MovementLockToBone = 0x3A,
	/// <summary>0 control point, 4 and 8 start of the fade, 10 and 14 end, 1C distance it lets go at, 20 lock rotation.</summary>
	MovementLockToControlPoint = 0x3B,
	/// <summary>0 control point.</summary>
	NormalAlignToControlPoint = 0x46,
	/// <summary>0 control point.</summary>
	NormalLockToControlPoint = 0x47,
	/// <summary>0 max distance, 4 start and 8 end control point, 14 mid point.</summary>
	PositionAlongPathRandom = 0x52,
	/// <summary>0 start and 4 end control point, C max distance, 10 mid point, 18 particles from start to end.</summary>
	PositionAlongPathSequential = 0x53,
	/// <summary>0 control point, 4 radius, 8 thickness, C and 10 speed, 14 pitch, 18 roll, 1C yaw, 20 evenly spread, 24 count for that.</summary>
	PositionAlongRing = 0x54,
	/// <summary>0 share of the parent's velocity, 4 a random parent.</summary>
	PositionFromParentParticles = 0x57,
	/// <summary>0 min, C max, 18 control point, 1C in its space, 1D times the radius.</summary>
	PositionModifyOffsetRandom = 0x59,
	/// <summary>0 min, C max, 18 control point.</summary>
	PositionModifyWarpRandom = 0x5B,
	/// <summary>0 min, C max, 18 control point.</summary>
	PositionWithinBoxRandom = 0x5D,
	/// <summary>0 and 4 distance, 8 bias, 14 bias made positive, 20 control point, 28 and 2C speed, 30 exponent, 34 bias in its space, 3C and 48 speed in its space.</summary>
	PositionWithinSphereRandom = 0x5F,
	/// <summary>0 force, 4 falloff power, 8 control point.</summary>
	PullTowardsControlPoint = 0x62,
	/// <summary>0 min, 4 max, 8 exponent.</summary>
	RadiusRandom = 0x63,
	/// <summary>0 start, 4 end, 8 start scale, C end scale, 10 ease, 14 bias.</summary>
	RadiusScale = 0x64,
	/// <summary>0 field, 4 rate, 8 start, C end.</summary>
	RampScalarLinearSimple = 0x66,
	/// <summary>0 min, C max.</summary>
	RandomForce = 0x69,
	/// <summary>
	/// As an initializer: 0 control point, 4 field, 8 which axis, C and 10 its range, 14 and 18 output, 24 scales what is there.
	/// As an operator: 8 control point, C and 10 its range, 14 which axis, 18 field, 1C and 20 output, 24 scales what is there.
	/// </summary>
	RemapControlPointToScalar = 0x6C,
	/// <summary>8 control point, C and 18 its range, 24 field, 28 and 34 output range.</summary>
	RemapControlPointToVector = 0x6D,
	/// <summary>0 and 4 distance, 8 field, C and 10 output, 14 and 18 control points, A8 scales what is there.</summary>
	RemapDistanceBetweenControlPoints = 0x74,
	/// <summary>0 and 4 distance, 8 field, C and 10 output, 14 control point, A4 scales what is there.</summary>
	RemapDistanceToControlPoint = 0x75,
	/// <summary>0 field, 4 field out, 8 and C input, 10 and 14 output, 20 scales what is there.</summary>
	RemapInitialScalar = 0x79,
	/// <summary>0 field, C and 10 output.</summary>
	RemapNoiseToScalar = 0x7B,
	/// <summary>4 field, 8 and C count, 10 and 14 output, 18 scales what is there.</summary>
	RemapParticleCountToScalar = 0x7D,
	/// <summary>0 field, 4 and 8 input, C field out, 10 and 14 output, 18 and 19 scale what is there.</summary>
	RemapScalar = 0x80,
	/// <summary>0 brightness, 8 radius scale.</summary>
	RenderLight = 0x86,
	/// <summary>0 model name.</summary>
	RenderModels = 0x87,
	/// <summary>0 animation rate, 4 fit it to the lifetime, 8 orientation, C the rate is in frames, 24 orientation control point.</summary>
	RenderSprites = 0x89,
	/// <summary>10 texture per unit, 18 scroll rate.</summary>
	RenderRope = 0x8C,
	/// <summary>0 animation rate, 4 length fade in time, 8 max length, C min length.</summary>
	RenderSpriteTrail = 0x8F,
	/// <summary>0 min, 4 max seconds.</summary>
	RestartEffect = 0x90,
	RotationBasic = 0x93,
	/// <summary>0 and 4 offset, 8 angle.</summary>
	RotationRandom = 0x97,
	/// <summary>0 and 4 offset, 8 speed, 1C either way.</summary>
	RotationSpeedRandom = 0x99,
	/// <summary>0 rate, 4 stop time, 8 min rate.</summary>
	RotationSpinRoll = 0x9A,
	/// <summary>0 rate, 4 stop time, 8 min rate.</summary>
	RotationSpinYaw = 0x9B,
	RotationYawFlipRandom = 0x9C,
	/// <summary>0 and 4 offset, 8 angle.</summary>
	RotationYawRandom = 0x9D,
	/// <summary>0 min, 4 max, 8 exponent, C field.</summary>
	ScalarRandom = 0x9E,
	/// <summary>0 min, 4 max.</summary>
	SequenceRandom = 0xA0,
	/// <summary>Four of: 0 control point, 4 the one it's relative to, 8 position; at 0, 14, 28 and 3C. 50 in world space.</summary>
	SetControlPointPositions = 0xA3,
	/// <summary>0 control point.</summary>
	SetControlPointToPlayer = 0xA8,
	/// <summary>0 first control point, 4 count.</summary>
	SetControlPointsFromParticles = 0xA9,
	/// <summary>0 seconds.</summary>
	StopEffect = 0xB3,
	/// <summary>0 min, 4 max, 8 exponent.</summary>
	TrailLengthRandom = 0xB5,
	/// <summary>0 four noise scales, 10 the force of each.</summary>
	TurbulentForce = 0xB6,
	/// <summary>0 force, 4 axis, 10 in the control point's space.</summary>
	TwistAroundAxis = 0xB7,
	/// <summary>0 control point, 4 share.</summary>
	VelocityInheritFromControlPoint = 0xBC,
	/// <summary>28 min, 34 max, 50 in the control point's space.</summary>
	VelocityNoise = 0xBD,
	/// <summary>0 control point, 4 and 8 speed, C and 18 speed in its space.</summary>
	VelocityRandom = 0xBE,
}

/// <summary>What of a particle an operator writes: Source's particle attributes, by their number.</summary>
public enum EffectField
{
	Lifetime = 1,
	Radius = 3,
	Rotation = 4,
	Color = 6,
	Alpha = 7,
	/// <summary>Read, it's how long the particle has lived.</summary>
	CreationTime = 8,
	TrailLength = 10,
	Yaw = 12,
	/// <summary>A second alpha, a factor of the first.</summary>
	Alpha2 = 16,
	/// <summary>Respawn's: the color's brightness, which goes over 1.</summary>
	Brightness = 23,
}

/// <summary>What <see cref="EffectOperatorType.GraphScalar"/> does with its value.</summary>
public enum EffectOutput { Set, ScaleInitial, AddInitial, ScaleCurrent, AddCurrent }

/// <summary>One operator of a particle system, with its parameters as they are in the pak.</summary>
public sealed class EffectOperator
{
	readonly byte[] _parameters;

	public EffectOperatorType Type { get; }

	/// <summary>When it runs: -1 always, 0 until the effect is stopped, 1 only from then on (Source's end cap).</summary>
	public int EndCap { get; }

	internal EffectOperator( EffectOperatorType type, int endCap, byte[] parameters )
	{
		Type = type;
		EndCap = endCap;
		_parameters = parameters;
	}

	/// <summary>A float parameter. Older or shorter forms of an operator leave out later ones, which are 0.</summary>
	public float Float( int offset ) => offset + 4 <= _parameters.Length && BinaryPrimitives.ReadSingleLittleEndian( _parameters.AsSpan( offset ) ) is var v && float.IsFinite( v ) ? v : 0;
	public int Int( int offset ) => offset + 4 <= _parameters.Length ? BinaryPrimitives.ReadInt32LittleEndian( _parameters.AsSpan( offset ) ) : 0;
	public bool Bool( int offset ) => offset < _parameters.Length && _parameters[offset] != 0;
	public (float X, float Y, float Z) Vector( int offset ) => (Float( offset ), Float( offset + 4 ), Float( offset + 8 ));
	public EffectColor Color( int offset ) => new( (uint)Int( offset ) );

	/// <summary>Text stored in place, <paramref name="length"/> bytes at most.</summary>
	public string Text( int offset, int length )
	{
		var bytes = _parameters.AsSpan( Math.Min( offset, _parameters.Length ) );
		bytes = bytes[..Math.Min( length, bytes.Length )];
		var end = bytes.IndexOf( (byte)0 );
		return System.Text.Encoding.UTF8.GetString( end < 0 ? bytes : bytes[..end] );
	}
}

/// <summary>A color stored as red, green, blue and alpha bytes.</summary>
public readonly record struct EffectColor( uint Packed )
{
	/// <summary>A channel as the game's shaders use it: they square it, which makes it linear.</summary>
	float Linear( int shift ) => ((Packed >> shift) & 255) / 255f is var c ? c * c : 0;
	public float R => Linear( 0 );
	public float G => Linear( 8 );
	public float B => Linear( 16 );
	public float A => (Packed >> 24) / 255f;
}

/// <summary>A system another one starts, <paramref name="Delay"/> seconds after it.</summary>
public readonly record struct EffectChild( ulong Guid, float Delay );

/// <summary>
/// A particle system ("efct" v38): Source's particle system definitions, one per asset, in Respawn's packed form.
/// <para>
/// Header (0x18 bytes): pointer to the children's GUIDs, pointer to the GUIDs of the materials it uses, u32 child count, u32
/// material count. The GUID is that of <c>effect/&lt;name&gt;.rpak</c> (<see cref="GuidFromName"/>; checked on all 36,582).
/// </para>
/// <para>
/// The definition (0x1E8 bytes, at the asset's data) has the name's pointer at 0x00, the children's (0x28 bytes each, the delay
/// first) at 0x10, the most particles at 0x28 and those it starts with at 0x2C, the bounds at 0x30, and what particles have when
/// no initializer says otherwise: radius 0x54, color 0x58, brightness 0x5C, rotation 0x60, sequence 0x78. How far away it's
/// drawn is at 0xA0, and the material's name at 0x108. From 0x188 come six lists of operators, each a pointer to pointers and a count: initializers, operators,
/// renderers, emitters, forces and constraints.
/// </para>
/// <para>
/// An operator: u16 class (<see cref="EffectOperatorType"/>), u16 size of its parameters, u32, u16 offset of its parameters (0x80
/// to 0xC0), its GUID at 0x10, the times its strength fades at 0x20, and <see cref="EffectOperator.EndCap"/> at 0x58.
/// </para>
/// </summary>
public sealed class EffectAsset
{
	public const int SupportedVersion = 38;
	/// <summary>Source's default <see cref="DrawDistance"/>, further than any map is wide.</summary>
	public const float NoDrawDistance = 100000;
	const int HeaderSize = 0x18;
	const int DefinitionSize = 0x1E8;
	const int ChildSize = 0x28;
	const int OperatorHeaderSize = 0x5C;
	const int MaxCount = 1024;

	public string Name { get; }
	public IReadOnlyList<EffectChild> Children { get; }

	/// <summary>The materials it uses: the sprites' first, or 0 without one. The rest are its decals'.</summary>
	public ulong MaterialGuid { get; }

	public int MaxParticles { get; }
	public int InitialParticles { get; }
	public float Radius { get; }
	public EffectColor Color { get; }
	public float Brightness { get; }
	public float Rotation { get; }
	public int Sequence { get; }

	/// <summary>How far from the camera it's still drawn; <see cref="NoDrawDistance"/> when nobody set it.</summary>
	public float DrawDistance { get; }

	public IReadOnlyList<EffectOperator> Initializers { get; }
	public IReadOnlyList<EffectOperator> Operators { get; }
	public IReadOnlyList<EffectOperator> Renderers { get; }
	public IReadOnlyList<EffectOperator> Emitters { get; }
	public IReadOnlyList<EffectOperator> Forces { get; }
	public IReadOnlyList<EffectOperator> Constraints { get; }

	/// <summary>The GUID of an effect's asset by its name, in any case.</summary>
	public static ulong GuidFromName( string name ) => MapEntities.GuidFromPath( $"effect/{name}.rpak" );

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == "efct" && asset.Version == SupportedVersion && asset.HeaderSize == HeaderSize && asset.Data.IsValid;

	/// <summary>An effect's name and the GUIDs of its children, without the rest.</summary>
	public static (string Name, ulong[] Children) ReadName( RPak pak, RPak.Asset asset )
	{
		var header = pak.Read( asset.Header, HeaderSize );
		return (pak.ReadString( pak.ReadPointer( asset.Data, 0 ), 128 ), ReadGuids( pak, header, 0x00, 0x10 ));
	}

	public static EffectAsset Read( RPak pak, RPak.Asset asset ) => new( pak, asset );

	EffectAsset( RPak pak, RPak.Asset asset )
	{
		if ( !CanRead( asset ) )
			throw new InvalidDataException( $"{asset.Guid:X16}: efct v{asset.Version} is not supported." );

		var header = pak.Read( asset.Header, HeaderSize );
		var d = pak.Read( asset.Data, DefinitionSize );
		int Int( int offset ) => BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( offset ) );
		float Float( int offset ) => BinaryPrimitives.ReadSingleLittleEndian( d.AsSpan( offset ) );

		Name = pak.ReadString( Pointer( d, 0 ), 128 );
		var guids = ReadGuids( pak, header, 0x00, 0x10 );
		var children = new EffectChild[guids.Length];
		var entries = guids.Length == 0 ? [] : pak.Read( Pointer( d, 0x10 ), guids.Length * ChildSize );
		for ( var i = 0; i < guids.Length; i++ )
			children[i] = new EffectChild( guids[i], BinaryPrimitives.ReadSingleLittleEndian( entries.AsSpan( i * ChildSize ) ) );
		Children = children;
		MaterialGuid = ReadGuids( pak, header, 0x08, 0x14 ) is [var first, ..] ? first : 0;

		MaxParticles = Int( 0x28 );
		InitialParticles = Int( 0x2C );
		Radius = Float( 0x54 );
		Color = new EffectColor( (uint)Int( 0x58 ) );
		Brightness = Float( 0x5C );
		Rotation = Float( 0x60 );
		Sequence = Int( 0x78 );
		DrawDistance = Float( 0xA0 );

		Initializers = ReadOperators( pak, d, 0x188 );
		Operators = ReadOperators( pak, d, 0x198 );
		Renderers = ReadOperators( pak, d, 0x1A8 );
		Emitters = ReadOperators( pak, d, 0x1B8 );
		Forces = ReadOperators( pak, d, 0x1C8 );
		Constraints = ReadOperators( pak, d, 0x1D8 );
	}

	static RPak.PagePtr Pointer( byte[] data, int offset ) =>
		new( BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( offset ) ), BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( offset + 4 ) ) );

	static ulong[] ReadGuids( RPak pak, byte[] header, int pointer, int count )
	{
		var guids = new ulong[CheckCount( BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( count ) ) )];
		if ( guids.Length == 0 )
			return guids;
		var bytes = pak.Read( Pointer( header, pointer ), guids.Length * 8 );
		for ( var i = 0; i < guids.Length; i++ )
			guids[i] = BinaryPrimitives.ReadUInt64LittleEndian( bytes.AsSpan( i * 8 ) );
		return guids;
	}

	static int CheckCount( int count ) => count is >= 0 and <= MaxCount ? count : throw new InvalidDataException( $"An effect with {count} parts." );

	static EffectOperator[] ReadOperators( RPak pak, byte[] definition, int offset )
	{
		var operators = new EffectOperator[CheckCount( BinaryPrimitives.ReadInt32LittleEndian( definition.AsSpan( offset + 8 ) ) )];
		if ( operators.Length == 0 )
			return operators;
		var pointers = pak.Read( Pointer( definition, offset ), operators.Length * 8 );
		for ( var i = 0; i < operators.Length; i++ )
		{
			var at = Pointer( pointers, i * 8 );
			var h = pak.Read( at, OperatorHeaderSize ).AsSpan();
			var start = BinaryPrimitives.ReadUInt16LittleEndian( h[8..] );
			operators[i] = new EffectOperator( (EffectOperatorType)BinaryPrimitives.ReadUInt16LittleEndian( h ), BinaryPrimitives.ReadInt32LittleEndian( h[0x58..] ),
				pak.Read( at with { Offset = at.Offset + start }, BinaryPrimitives.ReadUInt16LittleEndian( h[2..] ) ) );
		}
		return operators;
	}
}
