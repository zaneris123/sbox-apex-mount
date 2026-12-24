using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace ApexMount.Formats;

/// Where a shader samples a material texture, as an affine function of the mesh's first UV set and the game time:
/// <c>u' = Xx * u + Xy * v + Tx + ScrollX * time</c>, <c>v' = Yx * u + Yy * v + Ty + ScrollY * time</c>. When
/// <paramref name="World"/> is set, (u, v) is the world position's (x, y) instead: terrain projected from above, whose
/// meshes carry no texture UVs.
/// </summary>
public readonly record struct TextureUvMapping( float Xx, float Xy, float Yx, float Yy, float Tx, float Ty, float ScrollX, float ScrollY,
	bool World = false )
{
	/// <summary>The mesh's UVs as they are.</summary>
	public static readonly TextureUvMapping Identity = new( 1, 0, 0, 1, 0, 0, 0, 0 );

	/// <summary>Moves with time.</summary>
	public bool Scrolls => ScrollX != 0 || ScrollY != 0;

	/// <summary>Within a small tolerance of <see cref="Identity"/>.</summary>
	public bool IsIdentity => !World && Near( Xx, 1 ) && Near( Xy, 0 ) && Near( Yx, 0 ) && Near( Yy, 1 ) && Near( Tx, 0 ) && Near( Ty, 0 ) && !Scrolls;

	static bool Near( float a, float b ) => Math.Abs( a - b ) < 1e-5f;
}

/// <summary>How far a distortion texture's red and green (-1 to 1) move coordinates: <c>u += Xx * r + Xy * g</c>, <c>v += Yx * r + Yy * g</c>.</summary>
public readonly record struct UvPush( float Xx, float Xy, float Yx, float Yy );

/// <summary>
/// Evaluates a <see cref="DxilShader"/> pair's texture coordinates with a material's uber constants, at a few mesh UVs
/// and times, and fits <see cref="TextureUvMapping"/> to the result. Anything the coordinates depend on besides the
/// mesh UV, the material's constants and c_gameTime (other textures, instance data, branches on unknown values) makes
/// the answer unknown, as does a result that isn't affine (a rotation that turns with time). Only the instance's scale is
/// taken as 1: some shaders multiply the mesh UV by it, so that a resized rock keeps the size of its grain. Coordinates that
/// aren't the mesh UV's are tried as the world position's: an interpolant the pixel shader adds c_cameraOrigin to (Respawn's
/// world-projected terrain), which must give an affine function of world x and y that doesn't change with z.
/// </summary>
public static class ShaderUvEvaluator
{
	/// <summary>
	/// Where the pixel shader samples texture register <paramref name="register"/>, or null when it doesn't sample it,
	/// samples it in different places, or at coordinates that aren't an affine function of the mesh UV.
	/// <paramref name="which"/> leaves out the samples whose channels (<see cref="DxilShader.Samples"/>) it's false for.
	/// <paramref name="textures"/> gives the value of a texture's channel (register * 4 + channel) the coordinates depend on,
	/// which are unknown without it.
	/// </summary>
	public static TextureUvMapping? Mapping( DxilShader vertex, DxilShader pixel, int register, byte[] constants, Func<int, bool> which = null,
		Func<int, double?> textures = null )
	{
		if ( pixel == null || !pixel.Samples.TryGetValue( register, out var samples ) || samples.Count == 0 )
			return null;
		TextureUvMapping? result = null;
		foreach ( var (u, v, channels) in samples )
		{
			if ( which?.Invoke( channels ) == false )
				continue;
			var m = Fit( vertex, pixel, u, v, constants, Unturned, textures ) ?? WorldFit( pixel, u, v, constants, textures );
			// Coordinates that turn with the object aren't the mesh UV's.
			if ( m is { World: false } && Array.IndexOf( pixel.Kinds, DxilShader.Kind.ObjectMatrix ) >= 0
				&& (Fit( vertex, pixel, u, v, constants, Turned, textures ) is not { } turned || !Same( m.Value, turned )) )
				return null;
			if ( m == null || ( result is { } r && !Same( r, m.Value ) ) )
				return null;
			result ??= m;
		}
		return result;
	}

	/// <summary>
	/// <see cref="Mapping"/> for coordinates pushed about by a distortion texture (water): where they are when it's flat, and
	/// how far each of its two channels moves them, the texture's values being -1 to 1. Null when they can't be told.
	/// </summary>
	public static (TextureUvMapping Uv, UvPush Push)? Distorted( DxilShader vertex, DxilShader pixel, int register, byte[] constants, int distortion )
	{
		// Any other texture in the coordinates is a second distortion: left flat
		TextureUvMapping? At( double x, double y ) => Mapping( vertex, pixel, register, constants, null,
			channel => channel == distortion * 4 ? 0.5 + 0.5 * x : channel == distortion * 4 + 1 ? 0.5 + 0.5 * y : 0.5 );
		if ( At( 0, 0 ) is not { } flat || At( 1, 0 ) is not { } x || At( 0, 1 ) is not { } y )
			return null;
		return (flat, new UvPush( x.Tx - flat.Tx, y.Tx - flat.Tx, x.Ty - flat.Ty, y.Ty - flat.Ty ));
	}

	/// <summary>The 3x3 of an instance's matrix at scale 1: as it is, and turned.</summary>
	static readonly double[] Unturned = [1, 0, 0, 0, 1, 0, 0, 0, 1], Turned = [2 / 3.0, -1 / 3.0, 2 / 3.0, 2 / 3.0, 2 / 3.0, -1 / 3.0, -1 / 3.0, 2 / 3.0, 2 / 3.0];

	static bool Same( TextureUvMapping a, TextureUvMapping b ) =>
		Near( a.Xx, b.Xx ) && Near( a.Xy, b.Xy ) && Near( a.Yx, b.Yx ) && Near( a.Yy, b.Yy ) && Near( a.Tx, b.Tx ) && Near( a.Ty, b.Ty )
		&& Near( a.ScrollX, b.ScrollX ) && Near( a.ScrollY, b.ScrollY );

	static bool Near( double a, double b ) => Math.Abs( a - b ) <= 1e-4 * Math.Max( 1, Math.Max( Math.Abs( a ), Math.Abs( b ) ) );

	static TextureUvMapping? Fit( DxilShader vertex, DxilShader pixel, int uNode, int vNode, byte[] constants, double[] instance, Func<int, double?> textures )
	{
		(double U, double V)? At( double u, double v, double t )
		{
			var vs = vertex == null ? null : new Evaluation( vertex, constants, t, ( name, index, component ) =>
				name == "TEXCOORD" && index == 0 && component < 2 ? ( component == 0 ? u : v ) : null, instance: instance );
			var ps = new Evaluation( pixel, constants, t, ( name, index, component ) =>
				vs != null && vertex.Outputs.TryGetValue( (name, index, component), out var node ) ? vs.Get( node ) : null, instance: instance, textures: textures );
			return ps.Get( uNode ) is double a && ps.Get( vNode ) is double b ? (a, b) : null;
		}

		if ( At( 0, 0, 0 ) is not { } o || At( 1, 0, 0 ) is not { } du || At( 0, 1, 0 ) is not { } dv || At( 0, 0, 1 ) is not { } dt )
			return null;
		var m = new TextureUvMapping( (float)( du.U - o.U ), (float)( dv.U - o.U ), (float)( du.V - o.V ), (float)( dv.V - o.V ),
			(float)o.U, (float)o.V, (float)( dt.U - o.U ), (float)( dt.V - o.V ) );

		// Checks: another point, a later time, and both together (a rotation that turns with time fails this).
		foreach ( var (u, v, t) in new[] { (0.37, 0.61, 0.0), (0.0, 0.0, 2.5), (0.8, 0.3, 1.7) } )
		{
			if ( At( u, v, t ) is not { } p )
				return null;
			if ( !Near( p.U, m.Xx * u + m.Xy * v + m.Tx + m.ScrollX * t ) || !Near( p.V, m.Yx * u + m.Yy * v + m.Ty + m.ScrollY * t ) )
				return null;
		}
		return m;
	}

	/// <summary>
	/// The coordinates as an affine function of the world position's x and y (and time), for a pixel shader that samples at
	/// an interpolant plus c_cameraOrigin: each TEXCOORD interpolant is tried as the camera-relative position. The camera
	/// is moved between checks, so only coordinates that cancel it out (a world position) fit.
	/// </summary>
	static TextureUvMapping? WorldFit( DxilShader pixel, int uNode, int vNode, byte[] constants, Func<int, double?> textures )
	{
		var interpolants = new HashSet<int>();
		for ( var i = 0; i < pixel.Kinds.Length; i++ )
		{
			if ( pixel.Kinds[i] == DxilShader.Kind.Input && pixel.InputNames[i] == "TEXCOORD" )
				interpolants.Add( (int)( pixel.Immediates[i] >> 8 ) );
		}
		foreach ( var index in interpolants )
		{
			(double U, double V)? At( double x, double y, double z, double t, double camera )
			{
				double[] cam = [camera, -2 * camera, 0.5 * camera];
				double[] world = [x, y, z];
				var ps = new Evaluation( pixel, constants, t, ( name, i, component ) =>
					name == "TEXCOORD" && i == index && component < 3 ? world[component] - cam[component] : null, c => c < 3 ? cam[c] : null, textures: textures );
				return ps.Get( uNode ) is double a && ps.Get( vNode ) is double b ? (a, b) : null;
			}

			if ( At( 0, 0, 0, 0, 1000 ) is not { } o || At( 1, 0, 0, 0, 1000 ) is not { } dx || At( 0, 1, 0, 0, 1000 ) is not { } dy
				|| At( 0, 0, 0, 1, 1000 ) is not { } dt )
				continue;
			var m = new TextureUvMapping( (float)( dx.U - o.U ), (float)( dy.U - o.U ), (float)( dx.V - o.V ), (float)( dy.V - o.V ),
				(float)o.U, (float)o.V, (float)( dt.U - o.U ), (float)( dt.V - o.V ), World: true );
			if ( m.Xx == 0 && m.Xy == 0 || m.Yx == 0 && m.Yy == 0 )
				continue;
			var fits = true;
			foreach ( var (x, y, z, t, camera) in new[] { (370.0, -610.0, 0.0, 0.0, 1000.0), (0.0, 0.0, 900.0, 0.0, 1000.0), (0.0, 0.0, 0.0, 0.0, -3500.0),
				(800.0, 300.0, -250.0, 1.7, 77.0) } )
			{
				if ( At( x, y, z, t, camera ) is not { } p || !Near( p.U, m.Xx * x + m.Xy * y + m.Tx + m.ScrollX * t )
					|| !Near( p.V, m.Yx * x + m.Yy * y + m.Ty + m.ScrollY * t ) )
				{
					fits = false;
					break;
				}
			}
			if ( fits )
				return m;
		}
		return null;
	}

	/// <summary>One evaluation of a graph: every node's value, or null where it isn't known.</summary>
	sealed class Evaluation
	{
		readonly DxilShader _s;
		readonly byte[] _constants;
		readonly double _time;
		readonly Func<string, int, int, double?> _input;
		readonly Func<int, double?> _camera;
		readonly double[] _instance;
		readonly Func<int, double?> _textures;
		readonly double?[] _values;
		readonly byte[] _state; // 0 not yet, 1 done, 2 in progress

		public Evaluation( DxilShader shader, byte[] constants, double time, Func<string, int, int, double?> input, Func<int, double?> camera = null, double[] instance = null, Func<int, double?> textures = null )
		{
			_s = shader;
			_constants = constants;
			_time = time;
			_input = input;
			_camera = camera;
			_instance = instance;
			_textures = textures;
			_values = new double?[shader.Kinds.Length];
			_state = new byte[shader.Kinds.Length];
		}

		public double? Get( int node )
		{
			if ( node < 0 || node >= _values.Length )
				return null;
			if ( _state[node] == 1 )
				return _values[node];
			if ( _state[node] == 2 )
				return null; // a loop through a phi: not followed
			_state[node] = 2;
			double? value;
			try { value = Compute( node ); }
			catch ( IndexOutOfRangeException ) { value = null; }
			if ( value is double d && ( double.IsNaN( d ) || double.IsInfinity( d ) ) )
				value = null;
			_values[node] = value;
			_state[node] = 1;
			return value;
		}

		DxilShader.ValueType Type( int node ) => _s.Types[node];

		static bool IsFloat( DxilShader.ValueType t ) => t is DxilShader.ValueType.F16 or DxilShader.ValueType.F32 or DxilShader.ValueType.F64;

		static int Width( DxilShader.ValueType t ) => t switch
		{
			DxilShader.ValueType.I1 => 1,
			DxilShader.ValueType.I8 => 8,
			DxilShader.ValueType.I16 => 16,
			DxilShader.ValueType.I32 => 32,
			DxilShader.ValueType.I64 => 64,
			_ => 0,
		};

		/// <summary>An integer value of this width, unsigned.</summary>
		static ulong Mask( double value, int width ) => width >= 64 ? (ulong)(long)value : (ulong)(long)value & ( ( 1UL << width ) - 1 );

		static long Signed( ulong value, int width ) => width >= 64 ? (long)value : (long)( value << ( 64 - width ) ) >> ( 64 - width );

		double? Compute( int node )
		{
			var ops = _s.Operands[node];
			double? A( int i ) => i < ops.Length ? Get( ops[i] ) : null;
			var type = Type( node );
			switch ( _s.Kinds[node] )
			{
				case DxilShader.Kind.Constant:
				{
					var bits = (ulong)_s.Immediates[node];
					return type switch
					{
						DxilShader.ValueType.F16 => HalfToFloat( (ushort)bits ),
						DxilShader.ValueType.F32 => BitConverter.Int32BitsToSingle( (int)(uint)bits ),
						DxilShader.ValueType.F64 => BitConverter.Int64BitsToDouble( (long)bits ),
						_ when Width( type ) > 0 => Mask( (long)bits, Width( type ) ),
						_ => null,
					};
				}
				case DxilShader.Kind.UberConstant:
				{
					var offset = (int)_s.Immediates[node];
					if ( offset < 0 || offset + 4 > _constants.Length )
						return null;
					var raw = BinaryPrimitives.ReadUInt32LittleEndian( _constants.AsSpan( offset ) );
					return IsFloat( type ) ? BitConverter.Int32BitsToSingle( (int)raw ) : raw;
				}
				case DxilShader.Kind.Time:
					return _time;
				case DxilShader.Kind.CameraOrigin:
					return _camera?.Invoke( (int)_s.Immediates[node] );
				case DxilShader.Kind.ObjectMatrix:
					return _instance?[(int)_s.Immediates[node]];
				case DxilShader.Kind.TextureChannel:
					return _textures?.Invoke( (int)_s.Immediates[node] );
				case DxilShader.Kind.Input:
				{
					var key = _s.Immediates[node];
					return _input( _s.InputNames[node], (int)( key >> 8 ), (int)( key & 0xFF ) );
				}
				case DxilShader.Kind.Binary:
				{
					if ( A( 0 ) is not double a || A( 1 ) is not double b )
						return null;
					if ( IsFloat( type ) )
						return _s.Codes[node] switch { 0 => a + b, 1 => a - b, 2 => a * b, 4 => a / b, 6 => a % b, _ => null };
					var w = Width( type );
					if ( w == 0 )
						return null;
					var x = Mask( a, w );
					var y = Mask( b, w );
					return _s.Codes[node] switch
					{
						0 => Mask( x + y, w ),
						1 => Mask( x - y, w ),
						2 => Mask( x * y, w ),
						7 => y < (ulong)w ? Mask( x << (int)y, w ) : null,
						8 => y < (ulong)w ? x >> (int)y : null,
						9 => y < (ulong)w ? Mask( Signed( x, w ) >> (int)y, w ) : null,
						10 => x & y,
						11 => x | y,
						12 => x ^ y,
						3 => y != 0 ? x / y : null,
						_ => null,
					};
				}
				case DxilShader.Kind.Cast:
				{
					if ( A( 0 ) is not double a )
						return null;
					var from = _s.Operands[node][0] is var o && o >= 0 ? Type( o ) : DxilShader.ValueType.Other;
					var w = Width( type );
					return _s.Codes[node] switch
					{
						0 or 1 => w > 0 ? Mask( a, w ) : null, // trunc, zext
						2 => w > 0 && Width( from ) > 0 ? Mask( Signed( Mask( a, Width( from ) ), Width( from ) ), w ) : null, // sext
						3 => w > 0 ? Mask( Math.Truncate( a ), w ) : null, // fptoui
						4 => w > 0 ? Mask( (long)Math.Truncate( a ), w ) : null, // fptosi
						5 => a, // uitofp
						6 => Width( from ) > 0 ? Signed( Mask( a, Width( from ) ), Width( from ) ) : null, // sitofp
						7 or 8 => a, // fptrunc, fpext
						11 => Bitcast( a, from, type ),
						_ => null,
					};
				}
				case DxilShader.Kind.Compare:
				{
					if ( A( 0 ) is not double a || A( 1 ) is not double b )
						return null;
					var p = _s.Codes[node];
					if ( p < 32 )
						return p switch
						{
							0 => 0, 15 => 1,
							1 or 9 => a == b ? 1 : 0,
							2 or 10 => a > b ? 1 : 0,
							3 or 11 => a >= b ? 1 : 0,
							4 or 12 => a < b ? 1 : 0,
							5 or 13 => a <= b ? 1 : 0,
							6 or 14 => a != b ? 1 : 0,
							7 => 1, 8 => 0,
							_ => null,
						};
					var w = Width( _s.Operands[node][0] is var o && o >= 0 ? Type( o ) : DxilShader.ValueType.Other );
					if ( w == 0 )
						return null;
					ulong x = Mask( a, w ), y = Mask( b, w );
					long sx = Signed( x, w ), sy = Signed( y, w );
					return p switch
					{
						32 => x == y ? 1 : 0, 33 => x != y ? 1 : 0,
						34 => x > y ? 1 : 0, 35 => x >= y ? 1 : 0, 36 => x < y ? 1 : 0, 37 => x <= y ? 1 : 0,
						38 => sx > sy ? 1 : 0, 39 => sx >= sy ? 1 : 0, 40 => sx < sy ? 1 : 0, 41 => sx <= sy ? 1 : 0,
						_ => null,
					};
				}
				case DxilShader.Kind.Select:
				{
					var c = A( 0 );
					if ( c is double cv )
						return cv != 0 ? A( 1 ) : A( 2 );
					return A( 1 ) is double t && A( 2 ) is double e && t == e ? t : null;
				}
				case DxilShader.Kind.Phi:
				{
					// Without the control flow, a phi is known only when every incoming value is the same.
					double? first = null;
					for ( var i = 0; i < ops.Length; i++ )
					{
						if ( A( i ) is not double x || ( first is double f && x != f ) )
							return null;
						first = x;
					}
					return first;
				}
				case DxilShader.Kind.DxOp:
					return DxOp( _s.Codes[node], A );
				default:
					return null;
			}
		}

		static double? Bitcast( double a, DxilShader.ValueType from, DxilShader.ValueType to )
		{
			if ( from == DxilShader.ValueType.F32 && to == DxilShader.ValueType.I32 )
				return (uint)BitConverter.SingleToInt32Bits( (float)a );
			if ( from == DxilShader.ValueType.I32 && to == DxilShader.ValueType.F32 )
				return BitConverter.Int32BitsToSingle( (int)(uint)Mask( a, 32 ) );
			return from == to ? a : null;
		}

		/// <summary>The DXIL operations texture coordinates are built from; others are unknown.</summary>
		static double? DxOp( int op, Func<int, double?> a )
		{
			double? Un( Func<double, double> f ) => a( 0 ) is double x ? f( x ) : null;
			double? Bin( Func<double, double, double> f ) => a( 0 ) is double x && a( 1 ) is double y ? f( x, y ) : null;
			switch ( op )
			{
				case 6: return Un( Math.Abs );
				case 7: return Un( x => Math.Clamp( x, 0, 1 ) );
				case 12: return Un( Math.Cos );
				case 13: return Un( Math.Sin );
				case 14: return Un( Math.Tan );
				case 21: return Un( x => Math.Pow( 2, x ) );
				case 22: return Un( x => x - Math.Floor( x ) );
				case 23: return Un( Math.Log2 );
				case 24: return Un( Math.Sqrt );
				case 25: return Un( x => 1 / Math.Sqrt( x ) );
				case 26: return Un( x => Math.Round( x, MidpointRounding.ToEven ) );
				case 27: return Un( Math.Floor );
				case 28: return Un( Math.Ceiling );
				case 29: return Un( Math.Truncate );
				case 35: return Bin( Math.Max );
				case 36: return Bin( Math.Min );
				case 46: case 47: return a( 0 ) is double m0 && a( 1 ) is double m1 && a( 2 ) is double m2 ? m0 * m1 + m2 : null;
				case 54: return Dot( a, 2 );
				case 55: return Dot( a, 3 );
				case 56: return Dot( a, 4 );
				case 131: return a( 0 ) is double h ? HalfToFloat( (ushort)( (ulong)(long)h & 0xFFFF ) ) : null;
				default: return null;
			}
		}

		static double? Dot( Func<int, double?> a, int n )
		{
			var sum = 0.0;
			for ( var i = 0; i < n; i++ )
			{
				if ( a( i ) is not double x || a( n + i ) is not double y )
					return null;
				sum += x * y;
			}
			return sum;
		}

		static double HalfToFloat( ushort h )
		{
			var sign = ( h & 0x8000 ) != 0 ? -1.0 : 1.0;
			var exponent = ( h >> 10 ) & 0x1F;
			var mantissa = h & 0x3FF;
			if ( exponent == 0 )
				return sign * mantissa * Math.Pow( 2, -24 );
			if ( exponent == 31 )
				return mantissa == 0 ? sign * double.PositiveInfinity : double.NaN;
			return sign * ( 1 + mantissa / 1024.0 ) * Math.Pow( 2, exponent - 15 );
		}
	}
}
