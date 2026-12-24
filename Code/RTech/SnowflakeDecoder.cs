using System;
using System.Buffers.Binary;
using System.IO;

namespace ApexMount.RTech;

/// <summary>
/// Respawn's second own compression, which the modding community calls Snowflake: most large interface images use it. An
/// LZ77 variant whose symbols are range coded (rANS) with two states that take turns, by models that adapt after every symbol.
/// Written anew from the decompiled decoder in LegionPlus (GPL-3.0, see THIRD_PARTY_NOTICES.md).
/// <para>
/// The stream is read in 32-bit words, bits lowest first. It starts with the output size, the input size, the block size (a
/// power of two) and, when wanted, how often each byte occurs. Each block has a count of commands and the two states, then
/// the commands (a run of literals, then a match) and the rest of the block as literals but for its last 8 bytes, which are
/// what the states end up as.
/// </para>
/// </summary>
internal ref struct SnowflakeDecoder
{
	/// <summary>The probabilities of a kind of symbol: how many symbols, the bits they add up to, and how slowly they adapt.</summary>
	readonly record struct Model( int At, int Symbols, int Bits, int Rate )
	{
		/// <summary>Cumulative, so one more than the symbols.</summary>
		public int End => At + Symbols + 1;
	}

	const int DistanceContexts = 4, RecentContexts = 5, HighDistances = 6;

	static readonly Model LiteralRun = new( 0, 17, 15, 6 );
	static readonly Model LongRunBits = new( LiteralRun.End, 9, 14, 6 );
	static readonly Model LongRunLow = new( LongRunBits.End, 8, 15, 5 );
	static readonly Model MatchLength = new( LongRunLow.End, 17, 15, 6 );
	static readonly Model MiddleLength = new( MatchLength.End, 17, 14, 5 );
	static readonly Model LongLengthBits = new( MiddleLength.End, 17, 15, 6 );
	static readonly Model LongLengthLow = new( LongLengthBits.End, 16, 14, 6 );

	// These once for each distance context.
	static readonly Model DistanceKind = new( LongLengthLow.End, 8, 12, 5 );
	static readonly Model Recent = new( DistanceKind.End, 4, 14, 6 );
	static readonly Model NearHigh = new( Recent.At + RecentContexts * 5, 8, 15, 7 );
	static readonly Model NearLow = new( NearHigh.End, 8, 15, 5 );
	static readonly Model FarLow = new( NearLow.End, 8, 15, 6 );
	static readonly Model FarHigh = new( FarLow.End, 7, 13, 6 );
	static readonly int ContextSize = FarHigh.At + HighDistances * 8 - DistanceKind.At;

	// A byte's two halves. Each by where in a group of bytes it is, and the byte before.
	const int NibbleModel = 17;
	static readonly Model HighNibble = new( DistanceKind.At + DistanceContexts * ContextSize, 16, 15, 7 );

	/// <summary>The masks of the output position that tell bytes of a group apart.</summary>
	static readonly int[] PositionMasks = [0, 3, 7, 15];

	/// <summary>A run of this many literals has no match after it: another run follows.</summary>
	const int UnfinishedRun = 511;
	const int BlockTail = 8;

	readonly ReadOnlySpan<byte> _input;
	int _cursor;
	ulong _bits;
	int _bitCount;

	readonly ushort[] _models;
	readonly Model _lowNibble;
	readonly int _positionMask;
	/// <summary>How likely it is that literals are stored as they are, of 4096.</summary>
	int _storedLiterals = 2048;

	/// <summary>The state the next symbol is read from, and the one after.</summary>
	ulong _state, _next;

	readonly byte[] _output;
	int _position;
	readonly int _blockSize, _countBits;

	/// <summary>The size of what a stream decompresses to.</summary>
	public static long OutputSize( ReadOnlySpan<byte> input )
	{
		var start = BinaryPrimitives.ReadUInt64LittleEndian( input );
		var bits = (int)(start & 63);
		return bits > 57 ? long.MaxValue : (long)(1UL << bits | (start >> 6 & (1UL << bits) - 1)) - 1;
	}

	/// <summary>Decompresses a stream. Bytes after its end don't matter.</summary>
	/// <param name="maxSize">The most it may decompress to.</param>
	public static byte[] Decompress( ReadOnlySpan<byte> input, int maxSize )
	{
		if ( input.Length < 16 || OutputSize( input ) is var size && (size < 64 || size > maxSize) )
			throw new InvalidDataException( "Not a Snowflake stream of a sensible size." );
		try
		{
			var decoder = new SnowflakeDecoder( input, (int)size );
			decoder.Run();
			return decoder._output;
		}
		catch ( Exception e ) when ( e is IndexOutOfRangeException or ArgumentException )
		{
			throw new InvalidDataException( "Damaged Snowflake stream.", e );
		}
	}

	SnowflakeDecoder( ReadOnlySpan<byte> input, int size )
	{
		_input = input;
		ReadBits( (int)ReadBits( 6 ) );
		_output = new byte[size];
		// The input's size, in as many bits as the largest one possible has.
		ReadBits( 64 - System.Numerics.BitOperations.LeadingZeroCount( (ulong)(size + (size >> 6) + 100) ) );
		var block = (int)ReadBits( 4 );
		_blockSize = 1 << (block + 9);
		_countBits = block + 8;
		ReadBits( 4 );
		_positionMask = PositionMasks[(int)ReadBits( 2 )];
		var longestCode = (int)ReadBits( 3 ) | 8;

		var groups = _positionMask + 1;
		_lowNibble = new Model( HighNibble.At + groups * 16 * NibbleModel, 16, 15, 6 );
		_models = new ushort[_lowNibble.At + groups * 256 * NibbleModel];
		foreach ( var model in new[] { LiteralRun, LongRunBits, LongRunLow, MatchLength, MiddleLength, LongLengthBits, LongLengthLow } )
			Reset( model );
		for ( var context = 0; context < DistanceContexts; context++ )
		{
			var at = context * ContextSize;
			foreach ( var model in new[] { DistanceKind, NearHigh, NearLow, FarLow } )
				Reset( model with { At = model.At + at } );
			for ( var i = 0; i < RecentContexts; i++ )
				Reset( Recent with { At = Recent.At + at + i * 5 } );
			for ( var i = 0; i < HighDistances; i++ )
				Reset( FarHigh with { At = FarHigh.At + at + i * 8 } );
		}
		if ( longestCode > 8 )
			ReadByteCounts( longestCode, groups );
		else
			for ( var at = HighNibble.At; at < _models.Length; at += NibbleModel )
				Reset( HighNibble with { At = at } );
	}

	/// <summary>Makes all symbols of a model equally likely.</summary>
	readonly void Reset( Model model )
	{
		for ( var i = 0; i <= model.Symbols; i++ )
			_models[model.At + i] = (ushort)(((i << model.Bits) + model.Symbols / 2) / model.Symbols);
	}

	readonly uint Word( int position )
	{
		if ( position + 4 <= _input.Length )
			return BinaryPrimitives.ReadUInt32LittleEndian( _input[position..] );
		// The states are read a little ahead, past the end.
		if ( position > _input.Length + 64 )
			throw new InvalidDataException( "Snowflake stream is truncated." );
		var word = 0u;
		for ( var i = position; i < _input.Length; i++ )
			word |= (uint)_input[i] << ((i - position) * 8);
		return word;
	}

	uint ReadWord()
	{
		var word = Word( _cursor );
		_cursor += 4;
		return word;
	}

	/// <summary>Reads up to 63 bits.</summary>
	ulong ReadBits( int count )
	{
		var value = 0UL;
		for ( var done = 0; done < count; )
		{
			if ( _bitCount == 0 )
				(_bits, _bitCount) = (ReadWord(), 32);
			var take = Math.Min( count - done, _bitCount );
			value |= (_bits & (1UL << take) - 1) << done;
			_bits >>= take;
			_bitCount -= take;
			done += take;
		}
		return value;
	}

	/// <summary>
	/// Starts the models of literals from how often each byte occurs: 256 lengths of prefix codes, themselves in a prefix code
	/// whose own lengths come first, 3 bits each.
	/// </summary>
	void ReadByteCounts( int longestCode, int groups )
	{
		const int TableBits = 7, NoCode = -1;
		Span<int> free = stackalloc int[TableBits + 1];
		free.Fill( NoCode );
		free[0] = 0;
		Span<(byte Symbol, byte Length)> table = stackalloc (byte, byte)[1 << TableBits];
		for ( var symbol = 0; symbol <= longestCode; symbol++ )
		{
			var length = (int)ReadBits( 3 );
			if ( length == 0 )
				continue;
			// The free code of this length, else what is left of splitting a shorter one.
			var from = length;
			while ( free[from] == NoCode )
				from--;
			var code = free[from];
			free[from] = NoCode;
			for ( ; from < length; from++ )
				free[from + 1] = code + (1 << from);
			for ( ; code < table.Length; code += 1 << length )
				table[code] = ((byte)symbol, (byte)length);
		}

		Span<int> counts = stackalloc int[256];
		var isEven = free[0] != NoCode;
		for ( var i = 0; i < counts.Length; i++ )
		{
			var length = 8;
			if ( !isEven )
			{
				var code = 0;
				var bits = 0;
				do
				{
					code |= (int)ReadBits( 1 ) << bits++;
				} while ( bits < TableBits && table[code].Length != bits );
				if ( table[code].Length != bits )
					throw new InvalidDataException( "Snowflake stream has an invalid code." );
				length = table[code].Symbol;
			}
			counts[i] = 1 << (15 - length);
		}

		var before = 0;
		for ( var high = 0; high < 16; high++ )
		{
			var sum = 0;
			for ( var low = 0; low < 16; low++ )
				sum += counts[high * 16 + low];
			var part = 0;
			for ( var low = 0; low <= 16; low++ )
			{
				var value = (ushort)((((long)part << 15) + sum / 2) / sum);
				for ( var i = 0; i < groups * 16; i++ )
					_models[_lowNibble.At + ((i >> 4) * 256 + high * 16 + (i & 15)) * NibbleModel + low] = value;
				if ( low < 16 )
					part += counts[high * 16 + low];
			}
			for ( var i = 0; i < groups * 16; i++ )
				_models[HighNibble.At + i * NibbleModel + high] = (ushort)before;
			before += sum;
		}
		for ( var i = 0; i < groups * 16; i++ )
			_models[HighNibble.At + i * NibbleModel + 16] = 1 << 15;
	}

	/// <summary>Puts a state back after a symbol was taken from it, topped up, behind the other one.</summary>
	void PutBack( ulong state )
	{
		if ( state <= uint.MaxValue )
			state = state << 32 | ReadWord();
		_state = _next;
		_next = state;
	}

	int Decode( Model model, int offset = 0 )
	{
		var values = _models.AsSpan( model.At + offset, model.Symbols + 1 );
		var within = _state & (1UL << model.Bits) - 1;
		var symbol = 0;
		while ( symbol < model.Symbols - 1 && values[symbol + 1] <= within )
			symbol++;
		ulong low = values[symbol], high = values[symbol + 1];
		PutBack( within + (_state >> model.Bits) * (high - low) - low );
		Learn( values, model, symbol );
		return symbol;
	}

	/// <summary>Makes a symbol likelier. None ever gets impossible.</summary>
	static void Learn( Span<ushort> values, Model model, int symbol )
	{
		var least = (1 << model.Rate) - 1;
		var rest = (1 << model.Bits) - least * (model.Symbols - 1);
		for ( var i = 1; i < model.Symbols; i++ )
		{
			var target = least * i + (i > symbol ? rest : 0);
			values[i] = (ushort)(values[i] + (target - values[i] >> model.Rate));
		}
	}

	/// <summary>Bits as they are, from the state.</summary>
	int DecodeBits( int count )
	{
		var value = (int)(_state & (1UL << count) - 1);
		PutBack( _state >> count );
		return value;
	}

	void CopyLiterals( int count )
	{
		if ( count == 0 )
			return;
		int previous = _position > 0 ? _output[_position - 1] : 0;
		if ( count > 15 )
		{
			ulong within = _state & 0xFFF, rest = _state >> 12;
			var limit = (ulong)_storedLiterals;
			if ( within >= limit )
			{
				_storedLiterals -= _storedLiterals >> 4;
				PutBack( within + rest * (4096 - limit) - limit );
				for ( ; count > 0; count-- )
				{
					var value = DecodeBits( 8 );
					var group = (_position & _positionMask) * 16;
					Learn( _models.AsSpan( HighNibble.At + (group + (previous >> 4)) * NibbleModel, NibbleModel ), HighNibble, value >> 4 );
					Learn( _models.AsSpan( _lowNibble.At + ((group + (value >> 4)) * 16 + (previous & 15)) * NibbleModel, NibbleModel ), _lowNibble, value & 15 );
					_output[_position++] = (byte)value;
					previous = value;
				}
				return;
			}
			_storedLiterals += 4096 - _storedLiterals >> 4;
			PutBack( within + rest * limit );
		}
		for ( ; count > 0; count-- )
		{
			var group = (_position & _positionMask) * 16;
			var high = Decode( HighNibble, (group + (previous >> 4)) * NibbleModel );
			var low = Decode( _lowNibble, ((group + high) * 16 + (previous & 15)) * NibbleModel );
			previous = high << 4 | low;
			_output[_position++] = (byte)previous;
		}
	}

	int ReadLiteralRun()
	{
		var run = Decode( LiteralRun );
		if ( run < 16 )
			return run;
		var low = Decode( LongRunLow );
		var bits = Decode( LongRunBits );
		return bits <= 5 ? low + 8 * (bits + 2) : low + (DecodeBits( bits - 3 ) << 3 | 1 << bits);
	}

	int ReadMatchLength()
	{
		var length = Decode( MatchLength );
		if ( length < 15 )
			return length + 3;
		if ( length == 15 )
			return Decode( MiddleLength ) + 18;
		var bits = Decode( LongLengthBits );
		var low = Decode( LongLengthLow );
		return low | DecodeBits( bits + 1 ) << 4 | 32 << bits;
	}

	int ReadDistance( int length, int[] recent, ref int sinceRecent )
	{
		var context = Math.Min( length - 3, 3 ) * ContextSize;
		var kind = Decode( DistanceKind, context );
		if ( kind == 0 )
		{
			// One of the last four, which moves to the front.
			var which = Decode( Recent, context + sinceRecent * 5 );
			sinceRecent = 0;
			var again = recent[which];
			Array.Copy( recent, 0, recent, 1, which );
			return recent[0] = again;
		}
		if ( kind == 1 )
			return (Decode( NearHigh, context ) << 3 | Decode( NearLow, context )) + 1;

		var high = Decode( FarHigh, context + (kind - 2) * 8 );
		var low = Decode( FarLow, context );
		var distance = (low | DecodeBits( 3 * kind - 3 ) << 3 | high + 1 << (3 * kind)) + 1;
		sinceRecent = Math.Min( sinceRecent + 1, RecentContexts - 1 );
		Array.Copy( recent, 0, recent, 1, 3 );
		return recent[0] = distance;
	}

	void Run()
	{
		int[] recent = [96, 128, 80, 112];
		var sinceRecent = RecentContexts - 1;
		while ( _position < _output.Length )
		{
			var end = (int)Math.Min( (long)_position + _blockSize, _output.Length );
			if ( end - _position <= BlockTail )
			{
				while ( _position < end )
					_output[_position++] = _input[_cursor++];
				return;
			}

			var commands = (int)ReadBits( _countBits );
			_state = ReadState();
			_next = ReadState();
			while ( commands > 0 )
			{
				var run = ReadLiteralRun();
				CopyLiterals( run );
				if ( run == UnfinishedRun )
					continue;
				var length = ReadMatchLength();
				var distance = ReadDistance( length, recent, ref sinceRecent );
				if ( distance > _position || length > end - _position )
					throw new InvalidDataException( "Snowflake stream has an invalid match." );
				// Byte by byte, as a match may repeat what it has just written.
				for ( var i = 0; i < length; i++, _position++ )
					_output[_position] = _output[_position - distance];
				commands--;
			}

			if ( end - _position < BlockTail )
				throw new InvalidDataException( "Snowflake stream has an invalid block." );
			CopyLiterals( end - _position - BlockTail );
			BinaryPrimitives.WriteUInt32LittleEndian( _output.AsSpan( _position ), (uint)_next );
			BinaryPrimitives.WriteUInt32LittleEndian( _output.AsSpan( _position + 4 ), (uint)_state );
			_position = end;
		}
	}

	ulong ReadState()
	{
		var bits = (int)ReadBits( 5 ) | 32;
		return ReadBits( bits ) | 1UL << bits;
	}
}
