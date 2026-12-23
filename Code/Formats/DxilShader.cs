using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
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

/// <summary>
/// The part of a DXIL shader (a "shdr" asset's bytecode) that decides where material textures are sampled, read from the
/// shader's code: the coordinates of every sample of a material texture register (pixel shaders), every TEXCOORD
/// output (vertex shaders), and which bytes of the uber constant buffer (<c>CBufUberStaticSingular</c>) the code reads.
/// <para>
/// The DXIL part of Respawn's shaders is a full LLVM 3.7 bitcode module, function body included. It is read here into a
/// small expression graph that <see cref="ShaderUvEvaluator"/> evaluates with a material's constants, which works for
/// every way Respawn's shader variants build texture coordinates (a static matrix, a rotation about a half-float
/// pivot, scrolling with <c>c_gameTime</c>) without matching each variant's code.
/// </para>
/// </summary>
public sealed class DxilShader
{
	/// <summary>Graph node kinds.</summary>
	internal enum Kind : byte { Unknown, Constant, Input, UberConstant, Time, Binary, Cast, Compare, Select, Phi, DxOp, CameraOrigin }

	/// <summary>Result type classes: floats, integers of a width, or anything else.</summary>
	internal enum ValueType : byte { Other, F16, F32, F64, I1, I8, I16, I32, I64 }

	internal Kind[] Kinds;
	internal ValueType[] Types;
	internal int[] Codes;
	internal long[] Immediates;
	internal int[][] Operands;
	internal string[] InputNames;

	/// <summary>Texture registers below this are material texture slots; the shaders' global textures (shadow maps,
	/// cubemaps, lightmaps) are bound from t40 up.</summary>
	const int MaterialRegisters = 32;

	/// <summary>Pixel shader: texture register (space 0) to the (u, v) node pairs of each sample of it.</summary>
	internal readonly Dictionary<int, List<(int U, int V)>> Samples = new();

	/// <summary>Vertex shader: TEXCOORD output (semantic, semantic index, component) to its node.</summary>
	internal readonly Dictionary<(string Semantic, int Index, int Component), int> Outputs = new();

	/// <summary>Byte offsets into <c>CBufUberStaticSingular</c> that the code reads.</summary>
	public HashSet<int> UberOffsetsRead { get; } = new();

	/// <summary>
	/// The pixel shader's z-up blend (its second layer goes where the surface faces up, c_zUpBlending*) takes the
	/// normal-mapped normal, not only the mesh's: what it subtracts c_zUpBlendingMin from depends on a texture sample.
	/// </summary>
	public bool ZUpBlendUsesNormalMap { get; private set; }

	/// <summary>True for a pixel shader (program kind 0), false for a vertex shader.</summary>
	public bool IsPixelShader { get; private set; }

	/// <summary>Reads a DXBC container's DXIL part, or returns null when it can't be read (no DXIL, unknown records).</summary>
	public static DxilShader Read( byte[] container )
	{
		try
		{
			// The DXIL part has the code but its resource names are stripped; the STAT part (the same module without
			// function bodies) has the names.
			if ( Bitcode( container, "DXIL", out var kind ) is not { } code || Bitcode( container, "STAT", out _ ) is not { } stat )
				return null;
			var names = new DxilModuleReader( stat );
			if ( !names.Parse( false ) )
				return null;
			var reader = new DxilModuleReader( code );
			if ( !reader.Parse( true ) )
				return null;
			var shader = new DxilShader { IsPixelShader = kind == 0 };
			return reader.Build( shader, names.Resources() ) ? shader : null;
		}
		catch ( InvalidDataException )
		{
			return null;
		}
		catch ( IndexOutOfRangeException )
		{
			return null;
		}
		catch ( ArgumentOutOfRangeException )
		{
			return null;
		}
	}

	/// <summary>The material textures a shader container names: register (space 0) to name. Null when it can't be read.</summary>
	public static Dictionary<int, string> ReadTextureNames( byte[] container )
	{
		if ( Bitcode( container, "STAT", out _ ) is not { } stat )
			return null;
		var module = new DxilModuleReader( stat );
		if ( !module.Parse( false ) )
			return null;
		var names = new Dictionary<int, string>();
		foreach ( var ((kind, _), (name, space, register)) in module.Resources() )
			if ( kind == 0 && space == 0 )
				names.TryAdd( register, name );
		return names;
	}

	/// <summary>The LLVM bitcode of a DXIL program part (DXIL or STAT) and its shader kind (0 pixel, 1 vertex, ...), or null.</summary>
	static byte[] Bitcode( byte[] container, string part, out uint kind )
	{
		kind = uint.MaxValue;
		// Program header: u32 version and kind, u32 size in dwords, "DXIL", u32 dxil version, u32 bitcode offset, u32 bitcode size.
		var program = ShaderSetReflection.FindDxbcPart( container, part );
		if ( program == null || program.Length < 24 || Encoding.ASCII.GetString( program, 8, 4 ) != "DXIL" )
			return null;
		kind = BinaryPrimitives.ReadUInt32LittleEndian( program ) >> 16;
		var offset = 8 + BinaryPrimitives.ReadInt32LittleEndian( program.AsSpan( 16 ) );
		var size = BinaryPrimitives.ReadInt32LittleEndian( program.AsSpan( 20 ) );
		return offset < 0 || size < 0 || offset + (long)size > program.Length ? null : program.AsSpan( offset, size ).ToArray();
	}

	/// <summary>
	/// LLVM 3.7 bitcode reader for one DXIL module: types, module values, metadata (resources and signatures), the
	/// value symbol table and the entry function's instructions.
	/// </summary>
	sealed class DxilModuleReader
	{
		readonly byte[] _b;
		long _pos;
		readonly Dictionary<int, List<Op[]>> _blockInfo = new();

		readonly record struct Op( int Kind, long Value ); // Kind: 0 literal, 1 fixed, 2 vbr, 3 array, 4 char6, 5 blob
		const string Char6 = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._";

		// Types: kind (0 void, 1 float, 2 int, 3 pointer, 4 function, 5 struct, 6 array, 7 vector, 8 label, 9 other),
		// width (floats and ints), element types (pointer: pointee; function: return then parameters; aggregates).
		readonly List<(int Kind, int Width, int[] Elements)> _types = new();

		// Values in LLVM numbering: module globals and functions, constants, then the function's instructions.
		readonly List<Value> _values = new();
		readonly Dictionary<int, string> _names = new();

		// Metadata: string, value index (long), or node operand list (ids + 1, 0 = null).
		readonly List<object> _md = new();
		readonly Dictionary<string, int[]> _named = new();

		bool _sawFunction;
		bool _failed;

		sealed class Value
		{
			public int Code = -1;          // instruction record code; -1 for module values and constants
			public int Type = -1;          // type id
			public bool IsConstant;
			public bool IsUndef;
			public ulong Bits;             // constant integer (signed) or float bits
			public int[] Operands = Array.Empty<int>();
			public int Sub;                // binop / cast opcode, compare predicate, extract index
			public int FunctionType = -1;  // functions: their function type
			public int Callee = -1;        // calls: callee value
		}

		public DxilModuleReader( byte[] bytes ) => _b = bytes;

		ulong Fixed( int n )
		{
			ulong v = 0;
			for ( var i = 0; i < n; i++, _pos++ )
			{
				var byteIndex = (int)( _pos >> 3 );
				if ( byteIndex >= _b.Length )
					throw new InvalidDataException( "bitcode: read past end" );
				v |= (ulong)( ( _b[byteIndex] >> (int)( _pos & 7 ) ) & 1 ) << i;
			}
			return v;
		}

		ulong Vbr( int n )
		{
			ulong v = 0;
			var shift = 0;
			while ( true )
			{
				var x = Fixed( n );
				v |= ( x & ( ( 1UL << ( n - 1 ) ) - 1 ) ) << shift;
				if ( ( x >> ( n - 1 ) ) == 0 )
					return v;
				shift += n - 1;
				if ( shift > 63 )
					throw new InvalidDataException( "bitcode: bad vbr" );
			}
		}

		void Align32() => _pos = ( _pos + 31 ) & ~31L;

		/// <summary>Reads the module; with <paramref name="code"/>, it must have a function body.</summary>
		public bool Parse( bool code )
		{
			if ( _b.Length < 4 || _b[0] != (byte)'B' || _b[1] != (byte)'C' || _b[2] != 0xC0 || _b[3] != 0xDE )
				return false;
			_pos = 32;
			ReadBlock( 2, -1, new List<Op[]>(), (long)_b.Length * 8 );
			return ( _sawFunction || !code ) && !_failed;
		}

		void ReadBlock( int width, int blockId, List<Op[]> abbrevs, long end )
		{
			var blockInfoTarget = -1;
			var constantType = -1;
			string pendingName = null;
			while ( _pos < end && !_failed )
			{
				var id = (int)Fixed( width );
				if ( id == 0 ) { Align32(); return; }
				if ( id == 1 )
				{
					var newId = (int)Vbr( 8 );
					var newWidth = (int)Vbr( 4 );
					Align32();
					var words = (long)Fixed( 32 );
					var blockEnd = _pos + words * 32;
					// Module level: blockinfo, types, constants, metadata, symbol table, and the first function body.
					// Inside the function: its constants. Everything else (attributes, use lists, local metadata) is skipped.
					var wanted = blockId == -1 ? newId == 8
						: blockId == 8 ? newId is 0 or 17 or 11 or 15 or 14 || ( newId == 12 && !_sawFunction )
						: blockId == 12 && newId == 11;
					if ( wanted )
					{
						var inherited = _blockInfo.TryGetValue( newId, out var list ) ? new List<Op[]>( list ) : new List<Op[]>();
						ReadBlock( newWidth, newId, inherited, blockEnd );
						if ( newId == 12 )
							_sawFunction = true;
					}
					_pos = blockEnd;
					continue;
				}
				if ( id == 2 )
				{
					var count = (int)Vbr( 5 );
					var ops = new Op[count];
					for ( var i = 0; i < count; i++ )
					{
						if ( Fixed( 1 ) == 1 ) { ops[i] = new Op( 0, (long)Vbr( 8 ) ); continue; }
						var e = (int)Fixed( 3 );
						ops[i] = e is 1 or 2 ? new Op( e, (long)Vbr( 5 ) ) : new Op( e, 0 );
					}
					if ( blockId == 0 )
					{
						if ( !_blockInfo.TryGetValue( blockInfoTarget, out var list ) )
							_blockInfo[blockInfoTarget] = list = new List<Op[]>();
						list.Add( ops );
					}
					else
						abbrevs.Add( ops );
					continue;
				}

				var (code, f) = ReadRecord( id, abbrevs );
				switch ( blockId )
				{
					case 0:
						if ( code == 1 && f.Count > 0 ) blockInfoTarget = (int)f[0];
						break;
					case 17:
						ReadType( code, f );
						break;
					case 8:
						ReadModuleRecord( code, f );
						break;
					case 11:
						if ( code == 1 && f.Count > 0 ) { constantType = (int)f[0]; break; }
						ReadConstant( code, f, constantType );
						break;
					case 14:
						if ( ( code == 1 && f.Count > 1 ) || ( code == 3 && f.Count > 2 ) )
						{
							var skip = code == 1 ? 1 : 2;
							var sb = new StringBuilder( f.Count - skip );
							for ( var i = skip; i < f.Count; i++ ) sb.Append( (char)f[i] );
							_names[(int)f[0]] = sb.ToString();
						}
						break;
					case 15:
						switch ( code )
						{
							case 4: pendingName = Text( f, 0 ); break; // NAME
							case 10: if ( pendingName != null ) _named[pendingName] = f.ConvertAll( x => (int)x ).ToArray(); pendingName = null; break;
							case 6: case 11: break; // KIND, ATTACHMENT
							case 1: _md.Add( Text( f, 0 ) ); break; // STRING
							case 2: _md.Add( f.Count > 1 ? (long)f[1] : -1L ); break; // VALUE (type, value)
							case 3: case 5: case 8: _md.Add( f.ConvertAll( x => (int)x ).ToArray() ); break; // NODE
							default: _md.Add( null ); break;
						}
						break;
					case 12:
						ReadInstruction( code, f );
						break;
				}
			}
		}

		(int Code, List<ulong> Fields) ReadRecord( int id, List<Op[]> abbrevs )
		{
			if ( id == 3 )
			{
				var code = (int)Vbr( 6 );
				var n = (int)Vbr( 6 );
				var fields = new List<ulong>( n );
				for ( var i = 0; i < n; i++ )
					fields.Add( Vbr( 6 ) );
				return (code, fields);
			}
			if ( id - 4 >= abbrevs.Count )
				throw new InvalidDataException( "bitcode: unknown abbreviation" );
			var abbrev = abbrevs[id - 4];
			var all = new List<ulong>();
			for ( var i = 0; i < abbrev.Length; i++ )
			{
				var op = abbrev[i];
				if ( op.Kind == 3 )
				{
					var n = (int)Vbr( 6 );
					var element = abbrev[++i];
					for ( var k = 0; k < n; k++ )
						all.Add( ReadScalar( element ) );
				}
				else if ( op.Kind == 5 )
				{
					var n = (int)Vbr( 6 );
					Align32();
					for ( var k = 0; k < n; k++ )
						all.Add( Fixed( 8 ) );
					Align32();
				}
				else
					all.Add( ReadScalar( op ) );
			}
			var c = (int)all[0];
			all.RemoveAt( 0 );
			return (c, all);
		}

		ulong ReadScalar( Op op ) => op.Kind switch
		{
			0 => (ulong)op.Value,
			1 => Fixed( (int)op.Value ),
			2 => Vbr( (int)op.Value ),
			4 => Char6[(int)Fixed( 6 )],
			_ => throw new InvalidDataException( "bitcode: bad operand" ),
		};

		static string Text( List<ulong> chars, int start )
		{
			var sb = new StringBuilder( chars.Count );
			for ( var i = start; i < chars.Count; i++ )
				sb.Append( (char)chars[i] );
			return sb.ToString();
		}

		void ReadType( int code, List<ulong> f )
		{
			int[] Ids( int from ) { var a = new int[Math.Max( 0, f.Count - from )]; for ( var i = 0; i < a.Length; i++ ) a[i] = (int)f[from + i]; return a; }
			switch ( code )
			{
				case 1: case 19: return; // NUMENTRY, STRUCT_NAME
				case 2: _types.Add( (0, 0, null) ); return; // VOID
				case 10: _types.Add( (1, 16, null) ); return; // HALF
				case 3: _types.Add( (1, 32, null) ); return; // FLOAT
				case 4: _types.Add( (1, 64, null) ); return; // DOUBLE
				case 7: _types.Add( (2, f.Count > 0 ? (int)f[0] : 32, null) ); return; // INTEGER
				case 8: _types.Add( (3, 0, new[] { f.Count > 0 ? (int)f[0] : -1 }) ); return; // POINTER
				case 21: _types.Add( (4, 0, Ids( 1 )) ); return; // FUNCTION [vararg, retty, paramty...]
				case 9: _types.Add( (4, 0, Ids( 2 )) ); return; // FUNCTION_OLD [vararg, attrid, retty, paramty...]
				case 18: case 20: _types.Add( (5, 0, Ids( 1 )) ); return; // STRUCT_ANON / STRUCT_NAMED [ispacked, elts...]
				case 11: _types.Add( (6, 0, new[] { f.Count > 1 ? (int)f[1] : -1 }) ); return; // ARRAY [n, elt]
				case 12: _types.Add( (7, 0, new[] { f.Count > 1 ? (int)f[1] : -1 }) ); return; // VECTOR [n, elt]
				case 5: _types.Add( (8, 0, null) ); return; // LABEL
				default: _types.Add( (9, 0, null) ); return; // OPAQUE, METADATA, X86_MMX, ...
			}
		}

		(int Kind, int Width, int[] Elements) TypeOf( int id ) => id >= 0 && id < _types.Count ? _types[id] : (9, 0, null);

		void ReadModuleRecord( int code, List<ulong> f )
		{
			if ( code == 7 ) // GLOBALVAR
				_values.Add( new Value { Type = -1 } );
			else if ( code == 8 && f.Count > 0 ) // FUNCTION [type, cc, isproto, ...]
			{
				var t = (int)f[0];
				if ( TypeOf( t ).Kind == 3 ) t = TypeOf( t ).Elements[0];
				_values.Add( new Value { FunctionType = t } );
			}
			else if ( code is 9 or 14 ) // ALIAS
				_values.Add( new Value() );
		}

		void ReadConstant( int code, List<ulong> f, int type )
		{
			var v = new Value { IsConstant = true, Type = type };
			switch ( code )
			{
				case 2: v.Bits = 0; break; // NULL
				case 3: v.IsUndef = true; break; // UNDEF
				case 4: // INTEGER (signed vbr)
					if ( f.Count > 0 ) v.Bits = ( f[0] & 1 ) == 0 ? f[0] >> 1 : (ulong)-(long)( f[0] >> 1 );
					break;
				case 6: if ( f.Count > 0 ) v.Bits = f[0]; break; // FLOAT
				default: v.IsUndef = true; v.IsConstant = false; break; // aggregates, expressions: not evaluated
			}
			_values.Add( v );
		}

		// ---- function body ----------------------------------------------------------------------------------

		int Relative( List<ulong> f, ref int slot ) => (int)( (uint)_values.Count - (uint)f[slot++] );

		/// <summary>A value operand with its type: forward references carry the type in the record.</summary>
		(int Id, int Type) ValueTypePair( List<ulong> f, ref int slot )
		{
			var id = Relative( f, ref slot );
			if ( (uint)id < (uint)_values.Count )
				return (id, _values[id].Type);
			var type = (int)f[slot++];
			return (id, type);
		}

		void Add( int code, int type, int[] operands, int sub = 0, int callee = -1 ) =>
			_values.Add( new Value { Code = code, Type = type, Operands = operands, Sub = sub, Callee = callee } );

		void ReadInstruction( int code, List<ulong> f )
		{
			var s = 0;
			switch ( code )
			{
				case 1: case 33: case 35: case 55: return; // DECLAREBLOCKS, DEBUG_LOC_AGAIN, DEBUG_LOC, OPERAND_BUNDLE
				case 10: case 11: case 12: case 15: case 31: case 36: case 39: return; // RET, BR, SWITCH, UNREACHABLE, INDIRECTBR, FENCE, RESUME
				case 44: case 45: return; // STORE, STOREATOMIC
				case 2: // BINOP [opval+ty, opval, opcode, flags?]
				{
					var a = ValueTypePair( f, ref s );
					var b = Relative( f, ref s );
					Add( code, a.Type, new[] { a.Id, b }, (int)f[s] );
					return;
				}
				case 3: // CAST [opval+ty, destty, castopc]
				{
					var a = ValueTypePair( f, ref s );
					Add( code, (int)f[s], new[] { a.Id }, (int)f[s + 1] );
					return;
				}
				case 9: case 28: // CMP, CMP2 [opval+ty, opval, pred]
				{
					var a = ValueTypePair( f, ref s );
					var b = Relative( f, ref s );
					Add( code, TypeOf( a.Type ).Kind == 7 ? -1 : BoolType(), new[] { a.Id, b }, (int)f[s] );
					return;
				}
				case 5: // SELECT [opval+ty, opval, opval]
				{
					var t = ValueTypePair( f, ref s );
					var e = Relative( f, ref s );
					var c = Relative( f, ref s );
					Add( 29, t.Type, new[] { c, t.Id, e } );
					return;
				}
				case 29: // VSELECT [opval+ty, opval, pred+ty]
				{
					var t = ValueTypePair( f, ref s );
					var e = Relative( f, ref s );
					var c = ValueTypePair( f, ref s );
					Add( 29, t.Type, new[] { c.Id, t.Id, e } );
					return;
				}
				case 16: // PHI [ty, (val signed, bb)...]
				{
					var ops = new List<int>();
					for ( var i = 1; i + 1 < f.Count; i += 2 )
					{
						var r = f[i];
						var delta = ( r & 1 ) == 0 ? (long)( r >> 1 ) : -(long)( r >> 1 );
						ops.Add( (int)( _values.Count - delta ) );
					}
					Add( code, (int)f[0], ops.ToArray() );
					return;
				}
				case 26: // EXTRACTVAL [opval+ty, idx...]
				{
					var a = ValueTypePair( f, ref s );
					var t = a.Type;
					var first = s < f.Count ? (int)f[s] : 0;
					for ( ; s < f.Count; s++ )
					{
						var ty = TypeOf( t );
						t = ty.Kind == 5 && (int)f[s] < ty.Elements.Length ? ty.Elements[(int)f[s]] : ty.Kind is 6 or 7 ? ty.Elements[0] : -1;
					}
					Add( code, t, new[] { a.Id }, first );
					return;
				}
				case 34: // CALL [paramattrs, cc, fmf?, fnty?, fnid, args...]
				{
					s = 1;
					var cc = f[s++];
					if ( ( ( cc >> 17 ) & 1 ) != 0 ) s++;
					var fnType = -1;
					if ( ( ( cc >> 15 ) & 1 ) != 0 ) fnType = (int)f[s++];
					var callee = ValueTypePair( f, ref s );
					if ( fnType < 0 && callee.Id >= 0 && callee.Id < _values.Count )
						fnType = _values[callee.Id].FunctionType;
					var ft = TypeOf( fnType );
					if ( ft.Kind != 4 || ft.Elements == null || ft.Elements.Length == 0 ) { _failed = true; return; }
					var args = new int[ft.Elements.Length - 1];
					for ( var i = 0; i < args.Length; i++ )
						args[i] = TypeOf( ft.Elements[i + 1] ).Kind == 8 ? -1 : Relative( f, ref s );
					if ( TypeOf( ft.Elements[0] ).Kind != 0 )
						Add( code, ft.Elements[0], args, 0, callee.Id );
					else
						_voidCalls.Add( (callee.Id, args) );
					return;
				}
				case 20: // LOAD [op+ty, ty?, align, vol]
				{
					var a = ValueTypePair( f, ref s );
					var t = s + 3 == f.Count ? (int)f[s] : TypeOf( a.Type ).Kind == 3 ? TypeOf( a.Type ).Elements[0] : -1;
					Add( code, t, new[] { a.Id } );
					return;
				}
				case 19: // ALLOCA [instty, opty, op, align]
					Add( code, -1, Array.Empty<int>() );
					return;
				case 43: case 4: case 30: // GEP
				case 6: case 7: case 8: // EXTRACTELT, INSERTELT, SHUFFLEVEC
				case 27: case 38: case 46: case 37: case 41: case 23: // INSERTVAL, ATOMICRMW, CMPXCHG, CMPXCHG_OLD, LOADATOMIC, VAARG
					// Values the evaluator doesn't look into; their operands aren't decoded.
					Add( code, -1, Array.Empty<int>() );
					return;
				default:
					_failed = true; // an instruction this reader doesn't know: stop rather than misnumber values
					return;
			}
		}

		int _boolType = -2;

		int BoolType()
		{
			if ( _boolType == -2 )
			{
				_boolType = -1;
				for ( var i = 0; i < _types.Count; i++ )
					if ( _types[i].Kind == 2 && _types[i].Width == 1 ) { _boolType = i; break; }
			}
			return _boolType;
		}

		// ---- metadata -------------------------------------------------------------------------------------------

		object Md( int idPlusOne ) => idPlusOne <= 0 || idPlusOne > _md.Count ? null : _md[idPlusOne - 1];

		long? IntOf( int valueId ) => valueId >= 0 && valueId < _values.Count && _values[valueId].IsConstant && !_values[valueId].IsUndef
			&& TypeOf( _values[valueId].Type ).Kind == 2 ? (long)_values[valueId].Bits : null;

		long? MdInt( int idPlusOne ) => Md( idPlusOne ) is long v ? IntOf( (int)v ) : null;

		/// <summary>Resource class (0 SRV, 2 CBV) and range id to (name, space, lower bound).</summary>
		public Dictionary<(int, int), (string Name, int Space, int Lower)> Resources()
		{
			var result = new Dictionary<(int, int), (string, int, int)>();
			if ( !_named.TryGetValue( "dx.resources", out var roots ) || roots.Length == 0 || roots[0] < 0 || roots[0] >= _md.Count || _md[roots[0]] is not int[] top )
				return result;
			for ( var cls = 0; cls < top.Length && cls < 4; cls++ )
			{
				if ( Md( top[cls] ) is not int[] list )
					continue;
				foreach ( var entryId in list )
				{
					if ( Md( entryId ) is not int[] e || e.Length < 5 || MdInt( e[0] ) is not long rangeId || Md( e[2] ) is not string name
						|| MdInt( e[3] ) is not long space || MdInt( e[4] ) is not long lower )
						continue;
					result[(cls, (int)rangeId)] = (name, (int)space, (int)lower);
				}
			}
			return result;
		}

		/// <summary>Signature element id to (semantic, semantic indices), for inputs (0) or outputs (1).</summary>
		Dictionary<int, (string Semantic, int[] Indices)> Signature( int which )
		{
			var result = new Dictionary<int, (string, int[])>();
			if ( !_named.TryGetValue( "dx.entryPoints", out var roots ) || roots.Length == 0 || roots[0] < 0 || roots[0] >= _md.Count
				|| _md[roots[0]] is not int[] entry || entry.Length < 3 || Md( entry[2] ) is not int[] sigs || sigs.Length <= which
				|| Md( sigs[which] ) is not int[] elements )
				return result;
			foreach ( var elementId in elements )
			{
				if ( Md( elementId ) is not int[] e || e.Length < 5 || MdInt( e[0] ) is not long id || Md( e[1] ) is not string semantic )
					continue;
				var indices = new List<int>();
				if ( Md( e[4] ) is int[] list )
					foreach ( var x in list )
						indices.Add( MdInt( x ) is long i ? (int)i : 0 );
				result[(int)id] = (semantic.ToUpperInvariant(), indices.ToArray());
			}
			return result;
		}

		// ---- graph --------------------------------------------------------------------------------------------

		/// <summary>
		/// Builds the shader's expression graph from the parsed values, naming resources by class and range id from
		/// <paramref name="resources"/>.
		/// </summary>
		public bool Build( DxilShader shader, Dictionary<(int, int), (string Name, int Space, int Lower)> resources )
		{
			var inputs = Signature( 0 );
			var outputs = Signature( 1 );

			string Name( int callee ) => callee >= 0 && _names.TryGetValue( callee, out var n ) ? n : null;
			bool IsDxOp( Value v ) => v.Code == 34 && Name( v.Callee ) is { } n && n.StartsWith( "dx.op.", StringComparison.Ordinal );
			int OpCode( Value v ) => v.Operands.Length > 0 && IntOf( v.Operands[0] ) is long c ? (int)c : -1;
			long? ConstArg( Value v, int i ) => i < v.Operands.Length ? IntOf( v.Operands[i] ) : null;

			// Handles: value id to (resource class, name, register).
			var handles = new Dictionary<int, (int Class, string Name, int Space, int Register)>();
			for ( var i = 0; i < _values.Count; i++ )
			{
				var v = _values[i];
				if ( !IsDxOp( v ) || OpCode( v ) != 57 || ConstArg( v, 1 ) is not long cls || ConstArg( v, 2 ) is not long range )
					continue;
				if ( resources.TryGetValue( ((int)cls, (int)range), out var r ) )
					handles[i] = ((int)cls, r.Name, r.Space, (int)( ConstArg( v, 3 ) ?? r.Lower ));
			}
			bool IsUber( int handle ) => handles.TryGetValue( handle, out var h ) && h.Class == 2 && h.Name == "CBufUberStaticSingular";
			bool IsCamera( int handle ) => handles.TryGetValue( handle, out var h ) && h.Class == 2 && h.Name == "CBufCommonPerCamera";

			// Roots: sample coordinates (pixel shaders) and outputs (vertex shaders); uber constant reads.
			var samples = new List<(int Register, int U, int V)>();
			var stores = new List<((string, int, int) Key, int Value)>();
			for ( var i = 0; i < _values.Count; i++ )
			{
				var v = _values[i];
				if ( v.Code == 26 && v.Operands[0] is var agg && agg >= 0 && agg < _values.Count && _values[agg] is { } load
					&& IsDxOp( load ) && OpCode( load ) == 59 && IsUber( load.Operands[1] ) && ConstArg( load, 2 ) is long row )
					shader.UberOffsetsRead.Add( (int)row * 16 + v.Sub * 4 );
				if ( !IsDxOp( v ) )
					continue;
				var op = OpCode( v );
				// Sample, SampleBias, SampleLevel, SampleGrad, SampleCmp, SampleCmpLevelZero: (srv, sampler, coord0, coord1, ...).
				if ( op is >= 60 and <= 65 && v.Operands.Length > 4 && handles.TryGetValue( v.Operands[1], out var srv ) && srv.Class == 0 && srv.Space == 0
					&& srv.Register < MaterialRegisters )
					samples.Add( (srv.Register, v.Operands[3], v.Operands[4]) );
			}
			// The z-up blend's (normal.z - c_zUpBlendingMin): does the normal come from a texture?
			bool IsZUpMin( int id ) => id >= 0 && id < _values.Count && _values[id] is { Code: 26, Sub: 3 } e && e.Operands[0] is var row && row >= 0
				&& row < _values.Count && _values[row] is var load && IsDxOp( load ) && OpCode( load ) == 59 && IsUber( load.Operands[1] )
				&& ConstArg( load, 2 ) == MaterialAsset.ZUpBlendMinOffset / 16;
			bool DependsOnSample( int root )
			{
				var seen = new HashSet<int>();
				var pending = new Stack<int>( [root] );
				while ( pending.Count > 0 )
				{
					var id = pending.Pop();
					if ( id < 0 || id >= _values.Count || !seen.Add( id ) )
						continue;
					var v = _values[id];
					if ( v.IsConstant )
						continue;
					if ( IsDxOp( v ) && OpCode( v ) is >= 60 and <= 65 )
						return true;
					if ( v.Code is 16 or 2 or 3 or 9 or 28 or 29 || IsDxOp( v ) && OpCode( v ) is not (59 or 4 or 57) )
						foreach ( var o in v.Operands ) pending.Push( o );
					else if ( v.Code == 26 )
						pending.Push( v.Operands[0] );
				}
				return false;
			}
			foreach ( var v in _values )
				if ( v.Code == 2 && v.Sub == 1 && v.Operands.Length > 1 && IsZUpMin( v.Operands[1] ) && DependsOnSample( v.Operands[0] ) )
				{
					shader.ZUpBlendUsesNormalMap = true;
					break;
				}

			// StoreOutput (opcode 5: output id, row, column, value) returns nothing, so it's kept apart from the values.
			foreach ( var (callee, args) in _voidCalls )
			{
				if ( Name( callee ) is not { } name || !name.StartsWith( "dx.op.storeOutput", StringComparison.Ordinal ) || args.Length < 5
					|| IntOf( args[1] ) is not long sigId || IntOf( args[3] ) is not long col || !outputs.TryGetValue( (int)sigId, out var o )
					|| o.Semantic != "TEXCOORD" )
					continue;
				var row = (int)( IntOf( args[2] ) ?? 0 );
				stores.Add( ((o.Semantic, row < o.Indices.Length ? o.Indices[row] : row, (int)col), args[4]) );
			}

			// Keep only what the roots depend on, renumbered.
			var map = new Dictionary<int, int>();
			var order = new List<int>();
			var stack = new Stack<int>();
			void Visit( int root )
			{
				stack.Push( root );
				while ( stack.Count > 0 )
				{
					var id = stack.Pop();
					if ( id < 0 || id >= _values.Count || map.ContainsKey( id ) )
						continue;
					map[id] = -1;
					order.Add( id );
					var v = _values[id];
					if ( v.Code is 16 or 2 or 3 or 9 or 28 or 29 )
						foreach ( var o in v.Operands ) stack.Push( o );
					else if ( IsDxOp( v ) && OpCode( v ) is not (59 or 4 or 57) )
						foreach ( var o in v.Operands ) stack.Push( o );
					else if ( v.Code == 26 )
						stack.Push( v.Operands[0] );
				}
			}
			foreach ( var s in samples ) { Visit( s.U ); Visit( s.V ); }
			foreach ( var s in stores ) Visit( s.Value );

			var n = order.Count;
			shader.Kinds = new Kind[n];
			shader.Types = new ValueType[n];
			shader.Codes = new int[n];
			shader.Immediates = new long[n];
			shader.Operands = new int[n][];
			shader.InputNames = new string[n];
			for ( var i = 0; i < n; i++ )
				map[order[i]] = i;
			int Map( int id ) => id >= 0 && map.TryGetValue( id, out var m ) ? m : -1;

			for ( var i = 0; i < n; i++ )
			{
				var v = _values[order[i]];
				shader.Types[i] = Classify( v.Type );
				shader.Operands[i] = Array.Empty<int>();
				if ( v.IsConstant )
				{
					shader.Kinds[i] = v.IsUndef ? Kind.Unknown : Kind.Constant;
					shader.Immediates[i] = (long)v.Bits;
					continue;
				}
				switch ( v.Code )
				{
					case 2: Set( i, Kind.Binary, v.Sub, v ); continue;
					case 3: Set( i, Kind.Cast, v.Sub, v ); continue;
					case 9: case 28: Set( i, Kind.Compare, v.Sub, v ); continue;
					case 29: Set( i, Kind.Select, 0, v ); continue;
					case 16: Set( i, Kind.Phi, 0, v ); continue;
					case 26:
					{
						// A component of a constant buffer row: the uber buffer's bytes, c_gameTime, or unknown.
						var agg = v.Operands[0] >= 0 && v.Operands[0] < _values.Count ? _values[v.Operands[0]] : null;
						if ( agg != null && IsDxOp( agg ) && OpCode( agg ) == 59 && ConstArg( agg, 2 ) is long row )
						{
							var offset = (int)row * 16 + v.Sub * 4;
							if ( IsUber( agg.Operands[1] ) ) { shader.Kinds[i] = Kind.UberConstant; shader.Immediates[i] = offset; continue; }
							if ( IsCamera( agg.Operands[1] ) && offset == 12 ) { shader.Kinds[i] = Kind.Time; continue; }
							// c_cameraOrigin: what camera-relative positions are made world positions with
							if ( IsCamera( agg.Operands[1] ) && offset is 0 or 4 or 8 ) { shader.Kinds[i] = Kind.CameraOrigin; shader.Immediates[i] = offset / 4; continue; }
						}
						shader.Kinds[i] = Kind.Unknown;
						continue;
					}
				}
				if ( IsDxOp( v ) )
				{
					var op = OpCode( v );
					if ( op == 4 && ConstArg( v, 1 ) is long sigId && ConstArg( v, 3 ) is long col && inputs.TryGetValue( (int)sigId, out var input ) )
					{
						var row = (int)( ConstArg( v, 2 ) ?? 0 );
						shader.Kinds[i] = Kind.Input;
						shader.InputNames[i] = input.Semantic;
						shader.Immediates[i] = ( (long)( row < input.Indices.Length ? input.Indices[row] : row ) << 8 ) | (uint)col;
						continue;
					}
					if ( op is not (59 or 4 or 57) )
					{
						Set( i, Kind.DxOp, op, v );
						var args = new int[v.Operands.Length - 1];
						for ( var k = 0; k < args.Length; k++ )
							args[k] = Map( v.Operands[k + 1] );
						shader.Operands[i] = args;
						continue;
					}
				}
				shader.Kinds[i] = Kind.Unknown;
			}

			void Set( int i, Kind kind, int code, Value v )
			{
				shader.Kinds[i] = kind;
				shader.Codes[i] = code;
				shader.Operands[i] = Array.ConvertAll( v.Operands, Map );
			}

			foreach ( var s in samples )
			{
				if ( !shader.Samples.TryGetValue( s.Register, out var list ) )
					shader.Samples[s.Register] = list = new List<(int, int)>();
				list.Add( (Map( s.U ), Map( s.V )) );
			}
			foreach ( var s in stores )
				shader.Outputs[s.Key] = Map( s.Value );
			return true;
		}

		ValueType Classify( int type )
		{
			var t = TypeOf( type );
			return t.Kind switch
			{
				1 => t.Width switch { 16 => ValueType.F16, 32 => ValueType.F32, 64 => ValueType.F64, _ => ValueType.Other },
				2 => t.Width switch { 1 => ValueType.I1, 8 => ValueType.I8, 16 => ValueType.I16, 32 => ValueType.I32, 64 => ValueType.I64, _ => ValueType.Other },
				_ => ValueType.Other,
			};
		}

		readonly List<(int Callee, int[] Args)> _voidCalls = new();
	}
}

/// <summary>
/// Evaluates a <see cref="DxilShader"/> pair's texture coordinates with a material's uber constants, at a few mesh UVs
/// and times, and fits <see cref="TextureUvMapping"/> to the result. Anything the coordinates depend on besides the
/// mesh UV, the material's constants and c_gameTime (other textures, instance data, branches on unknown values) makes
/// the answer unknown, as does a result that isn't affine (a rotation that turns with time). Coordinates that aren't the
/// mesh UV's are tried as the world position's: an interpolant the pixel shader adds c_cameraOrigin to (Respawn's
/// world-projected terrain), which must give an affine function of world x and y that doesn't change with z.
/// </summary>
public static class ShaderUvEvaluator
{
	/// <summary>
	/// Where the pixel shader samples texture register <paramref name="register"/>, or null when it doesn't sample it,
	/// samples it in different places, or at coordinates that aren't an affine function of the mesh UV.
	/// </summary>
	public static TextureUvMapping? Mapping( DxilShader vertex, DxilShader pixel, int register, byte[] constants )
	{
		if ( pixel == null || !pixel.Samples.TryGetValue( register, out var samples ) || samples.Count == 0 )
			return null;
		TextureUvMapping? result = null;
		foreach ( var (u, v) in samples )
		{
			var m = Fit( vertex, pixel, u, v, constants ) ?? WorldFit( pixel, u, v, constants );
			if ( m == null || ( result is { } r && !Same( r, m.Value ) ) )
				return null;
			result ??= m;
		}
		return result;
	}

	static bool Same( TextureUvMapping a, TextureUvMapping b ) =>
		Near( a.Xx, b.Xx ) && Near( a.Xy, b.Xy ) && Near( a.Yx, b.Yx ) && Near( a.Yy, b.Yy ) && Near( a.Tx, b.Tx ) && Near( a.Ty, b.Ty )
		&& Near( a.ScrollX, b.ScrollX ) && Near( a.ScrollY, b.ScrollY );

	static bool Near( double a, double b ) => Math.Abs( a - b ) <= 1e-4 * Math.Max( 1, Math.Max( Math.Abs( a ), Math.Abs( b ) ) );

	static TextureUvMapping? Fit( DxilShader vertex, DxilShader pixel, int uNode, int vNode, byte[] constants )
	{
		(double U, double V)? At( double u, double v, double t )
		{
			var vs = vertex == null ? null : new Evaluation( vertex, constants, t, ( name, index, component ) =>
				name == "TEXCOORD" && index == 0 && component < 2 ? ( component == 0 ? u : v ) : null);
			var ps = new Evaluation( pixel, constants, t, ( name, index, component ) =>
				vs != null && vertex.Outputs.TryGetValue( (name, index, component), out var node ) ? vs.Get( node ) : null);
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
	static TextureUvMapping? WorldFit( DxilShader pixel, int uNode, int vNode, byte[] constants )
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
					name == "TEXCOORD" && i == index && component < 3 ? world[component] - cam[component] : null, c => c < 3 ? cam[c] : null );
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
		readonly double?[] _values;
		readonly byte[] _state; // 0 not yet, 1 done, 2 in progress

		public Evaluation( DxilShader shader, byte[] constants, double time, Func<string, int, int, double?> input, Func<int, double?> camera = null )
		{
			_s = shader;
			_constants = constants;
			_time = time;
			_input = input;
			_camera = camera;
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
