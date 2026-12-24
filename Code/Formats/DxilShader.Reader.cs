using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ApexMount.Formats;

partial class DxilShader
{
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
		readonly List<Value> _values = new( 2048 );
		readonly Dictionary<int, string> _names = new();

		// Metadata: string, value index (long), or node operand list (ids + 1, 0 = null).
		readonly List<object> _md = new( 2048 );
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
			if ( n == 0 )
				return 0;
			if ( n is < 0 or > 64 || ( _pos + n + 7 ) >> 3 > _b.Length )
				throw new InvalidDataException( "bitcode: read past end" );
			var at = (int)( _pos >> 3 );
			var shift = (int)( _pos & 7 );
			_pos += n;
			ulong v;
			if ( at + 8 <= _b.Length )
				v = BinaryPrimitives.ReadUInt64LittleEndian( _b.AsSpan( at, 8 ) );
			else
			{
				v = 0;
				for ( var i = at; i < _b.Length; i++ )
					v |= (ulong)_b[i] << ( ( i - at ) * 8 );
			}
			v >>= shift;
			if ( shift + n > 64 ) // the last bits are in a ninth byte
				v |= (ulong)_b[at + 8] << ( 64 - shift );
			return n == 64 ? v : v & ( ( 1UL << n ) - 1 );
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
			// The record's first value is its code, the others its fields.
			var recordCode = -1L;
			var all = new List<ulong>();
			void Take( ulong value )
			{
				if ( recordCode < 0 )
					recordCode = (uint)value;
				else
					all.Add( value );
			}
			for ( var i = 0; i < abbrev.Length; i++ )
			{
				var op = abbrev[i];
				if ( op.Kind == 3 )
				{
					var n = (int)Vbr( 6 );
					var element = abbrev[++i];
					for ( var k = 0; k < n; k++ )
						Take( ReadScalar( element ) );
				}
				else if ( op.Kind == 5 )
				{
					var n = (int)Vbr( 6 );
					Align32();
					for ( var k = 0; k < n; k++ )
						Take( Fixed( 8 ) );
					Align32();
				}
				else
					Take( ReadScalar( op ) );
			}
			if ( recordCode < 0 )
				throw new InvalidDataException( "bitcode: a record without a code" );
			return ((int)recordCode, all);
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

		/// <summary>
		/// The members of the constant buffer struct of this size: name to byte offset. Null when no struct is that large. The type
		/// annotations hold a node for each struct, of its size and a node for each member: tag 6 and its name, tag 3 and its
		/// offset, and more pairs.
		/// </summary>
		public Dictionary<string, int> StructMembers( int size )
		{
			foreach ( var node in _md )
			{
				if ( node is not int[] { Length: > 1 } fields || MdInt( fields[0] ) is not long bytes || bytes != size )
					continue;
				var members = new Dictionary<string, int>();
				for ( var f = 1; f < fields.Length; f++ )
				{
					if ( Md( fields[f] ) is not int[] { Length: >= 4 } pairs || pairs.Length % 2 != 0 )
						continue;
					string name = null;
					long? offset = null;
					for ( var p = 0; p < pairs.Length; p += 2 )
					{
						if ( MdInt( pairs[p] ) == 6 )
							name = Md( pairs[p + 1] ) as string;
						else if ( MdInt( pairs[p] ) == 3 )
							offset = MdInt( pairs[p + 1] );
					}
					if ( name is not null && offset is { } at && at >= 0 && at < size )
						members[name] = (int)at;
				}
				if ( members.Count > 0 )
					return members;
			}
			return null;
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
			bool IsInstance( int handle ) => handles.TryGetValue( handle, out var h ) && h.Name is "g_modelInst" or "CBufModelInstance";
			bool IsCamera( int handle ) => handles.TryGetValue( handle, out var h ) && h.Class == 2 && h.Name == "CBufCommonPerCamera";

			// Roots: sample coordinates (pixel shaders) and outputs (vertex shaders); uber constant reads.
			var samples = new List<(int Register, int U, int V, int Value)>();
			var channels = new Dictionary<int, int>();
			var stores = new List<((string, int, int) Key, int Value)>();
			for ( var i = 0; i < _values.Count; i++ )
			{
				var v = _values[i];
				if ( v.Code == 26 )
					channels[v.Operands[0]] = channels.GetValueOrDefault( v.Operands[0] ) | 1 << v.Sub;
				if ( v.Code == 26 && v.Operands[0] is var agg && agg >= 0 && agg < _values.Count && _values[agg] is { } load
					&& IsDxOp( load ) && OpCode( load ) == 59 && IsUber( load.Operands[1] ) && ConstArg( load, 2 ) is long row )
					shader.UberOffsetsRead.Add( (int)row * 16 + v.Sub * 4 );
				if ( !IsDxOp( v ) )
					continue;
				var op = OpCode( v );
				if ( op == 4 && ConstArg( v, 1 ) is long element && inputs.TryGetValue( (int)element, out var read ) && read.Semantic == "SV_ISFRONTFACE" )
					shader.ReadsFrontFace = true;
				if ( op == 4 && ConstArg( v, 1 ) is long vertex && ConstArg( v, 3 ) < 3 && inputs.TryGetValue( (int)vertex, out var color ) && color.Semantic == "TEXCOORD"
					&& color.Indices is [3, ..] )
					shader.ReadsVertexColor = true;
				// Sample, SampleBias, SampleLevel, SampleGrad, SampleCmp, SampleCmpLevelZero: (srv, sampler, coord0, coord1, ...).
				if ( op is >= 60 and <= 65 && v.Operands.Length > 4 && handles.TryGetValue( v.Operands[1], out var srv ) && srv.Class == 0 && srv.Space == 0
					&& srv.Register < MaterialRegisters )
					samples.Add( (srv.Register, v.Operands[3], v.Operands[4], i) );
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
						// The 3x3 of the instance's objectToCameraRelative (three float4 rows): its scale, which some UVs are multiplied by,
						// from the instances' buffer or, drawn alone, the instance's own
						var matrixRow = agg == null || v.Sub > 2 || !IsDxOp( agg ) || agg.Operands.Length < 2 || !IsInstance( agg.Operands[1] ) ? null
							: OpCode( agg ) == 68 ? ConstArg( agg, 3 ) / 16 : OpCode( agg ) == 59 ? ConstArg( agg, 2 ) : null;
						if ( matrixRow is >= 0 and < 3 )
						{
							shader.Kinds[i] = Kind.ObjectMatrix;
							shader.Immediates[i] = matrixRow.Value * 3 + v.Sub;
							continue;
						}
						// A channel of a material texture: known where the evaluator is told it (distortion)
						if ( agg != null && IsDxOp( agg ) && OpCode( agg ) is >= 60 and <= 65 && agg.Operands.Length > 1 && handles.TryGetValue( agg.Operands[1], out var texture )
							&& texture.Class == 0 && texture.Space == 0 && texture.Register < MaterialRegisters )
						{
							shader.Kinds[i] = Kind.TextureChannel;
							shader.Immediates[i] = texture.Register * 4 + v.Sub;
							continue;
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
					shader.Samples[s.Register] = list = new List<(int, int, int)>();
				list.Add( (Map( s.U ), Map( s.V ), channels.GetValueOrDefault( s.Value )) );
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
