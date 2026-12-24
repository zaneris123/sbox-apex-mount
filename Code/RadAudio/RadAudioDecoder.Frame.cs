using System;
using static ApexMount.RadAudio.RadAudioTables;

namespace ApexMount.RadAudio;

/// <summary>
/// Reading a frame to the coefficients of its one or two channels. In order, a frame has:
/// <list type="number">
/// <item>the level of each frequency band, then its fine part,</item>
/// <item>long frames: how the energy of wide bands is split over their pieces, and a number per wide band that isn't understood,</item>
/// <item>long frames: which of the low coefficients aren't zero, 8 to a word,</item>
/// <item>the runs of zeros between the coefficients above those,</item>
/// <item>the sizes of all coefficients that aren't zero, two to a word, and at the end those too big for that.</item>
/// </list>
/// The words of each are dealt out in turn to three bit streams.
/// </summary>
partial class RadAudioDecoder
{
	const int Long = RadAudioTransform.Long;

	/// <summary>A damaged frame with a level above this one would be a loud burst, so it's left silent.</summary>
	const int LoudestDamagedLevel = 19;

	/// <summary>The most coefficients of a frame, in both channels.</summary>
	const int MaxCoefficients = 2 * Long;

	readonly RadAudioTransform _transform = new();

	/// <summary>By channel: the quantized coefficients, and those scaled to their band's level.</summary>
	readonly int[][] _quantized = [new int[Long], new int[Long]];
	readonly float[][] _spectrum = [new float[Long], new float[Long]];

	/// <summary>By channel and band (or split): what the frame says.</summary>
	readonly int[,] _levels = new int[2, MaxBands], _splits = new int[2, MaxSplits];
	readonly double[,] _fineLevels = new double[2, MaxBands];

	/// <summary>
	/// The coefficients that aren't zero: where each is (the second channel's from <see cref="Long"/> on), its size, and the
	/// place that each size belongs to, as sizes are sent in another order.
	/// </summary>
	readonly int[] _places = new int[MaxCoefficients + 2], _sizes = new int[MaxCoefficients + 2], _order = new int[MaxCoefficients + 2];

	/// <summary>The coefficients whose run of zeros has more bits to come, or -1 - n where the second channel starts with the n-th.</summary>
	readonly int[] _wideRuns = new int[MaxCoefficients + 2];

	uint _noise = 1;

	void ReadFrame( ReadOnlySpan<byte> data, in RadAudioFrame frame, RadAudioStream stream )
	{
		Frames++;
		var channels = frame.IsStereo ? 2 : 1;
		var edges = frame.IsShort ? ShortEdges : stream.Layout.LongEdges;
		var bits = new BitStreams( data, frame.ThirdStream );
		for ( var c = 0; c < 2; c++ )
		{
			Array.Clear( _quantized[c] );
			Array.Clear( _spectrum[c] );
		}

		ReadLevels( ref bits, frame, stream, channels, edges.Length - 1 );
		if ( !frame.IsShort )
			ReadAllSplits( ref bits, frame, edges );
		var isGood = ReadCoefficients( ref bits, frame, stream, channels, edges[^1] );
		if ( !isGood || !bits.IsAtEnd( frame.ThirdStream ) )
		{
			BadFrames++;
			var loudest = 0;
			for ( var c = 0; c < channels; c++ )
				for ( var b = 0; b < edges.Length - 1; b++ )
					loudest = Math.Max( loudest, _levels[c, b] );
			if ( loudest > LoudestDamagedLevel )
				return;
		}

		for ( var c = 0; c < channels; c++ )
			ScaleBands( c, edges, frame.IsShort );
		if ( frame.IsStereo )
			JoinMidSide( frame, edges );
	}

	void ReadLevels( ref BitStreams bits, in RadAudioFrame frame, RadAudioStream stream, int channels, int bands )
	{
		const int firstLevel = 15;
		for ( int c = 0, word = 0; c < channels; c++ )
		{
			var differs = c == 1 && frame.HasLevelDifferences;
			var level = firstLevel;
			for ( var b = 0; b < bands; b++, word++ )
			{
				if ( differs )
					_levels[c, b] = _levels[0, b] + bits.Read( b % 3, LevelDifference );
				else
					_levels[c, b] = level += bits.Read( word % 3, LevelStep );
			}
		}

		var fine = frame.IsShort ? stream.Layout.ShortFine : stream.Layout.LongFine;
		for ( var c = 0; c < channels; c++ )
		{
			for ( var b = 0; b < bands; b++ )
			{
				var level = _levels[c, b];
				var count = level < LowestLevel ? 0 : CountReached( fine[b] ?? stream.LowShortFine, level );
				_fineLevels[c, b] = level + (bits.Read( 2, count ) + 0.5) / (1 << count) - 0.5;
			}
		}
	}

	static int CountReached( int[] levels, int level )
	{
		var count = 0;
		foreach ( var x in levels )
			if ( level >= x )
				count++;
		return count;
	}

	void ReadAllSplits( ref BitStreams bits, in RadAudioFrame frame, int[] edges )
	{
		var word = 0;
		ReadSplits( ref bits, 0, edges, false, ref word );
		if ( frame.IsStereo && frame.HasSplitDifferences )
		{
			word = 0;
			SkipBandNumbers( ref bits, 0, edges, false, ref word );
			word = 0;
			ReadSplits( ref bits, 1, edges, true, ref word );
			SkipBandNumbers( ref bits, 1, edges, true, ref word );
			return;
		}

		if ( frame.IsStereo )
			ReadSplits( ref bits, 1, edges, false, ref word );
		word = 0;
		SkipBandNumbers( ref bits, 0, edges, false, ref word );
		if ( frame.IsStereo )
			SkipBandNumbers( ref bits, 1, edges, false, ref word );
	}

	void ReadSplits( ref BitStreams bits, int channel, int[] edges, bool differs, ref int word )
	{
		for ( int b = FirstWideBand, split = 0; b < edges.Length - 1; b++ )
		{
			for ( var i = PieceCount( edges, b ) - 1; i > 0; i--, split++ )
			{
				if ( _levels[channel, b] < LowestLevel )
					_splits[channel, split] = 0;
				else if ( differs )
					_splits[channel, split] = _splits[0, split] + bits.Read( word++ % 3, SplitDifference );
				else
					_splits[channel, split] = bits.Read( word++ % 3, Split );
			}
		}
	}

	static int PieceCount( int[] edges, int band ) => (edges[band + 1] - edges[band]) / PieceWidth;

	/// <summary>One number per wide band. What they say isn't known; perhaps where the encoder took its noise from.</summary>
	void SkipBandNumbers( ref BitStreams bits, int channel, int[] edges, bool differs, ref int word )
	{
		for ( var b = FirstWideBand; b < edges.Length - 1; b++ )
		{
			if ( _levels[channel, b] < LowestLevel )
				continue;
			var stream = word++ % 3;
			if ( differs )
				bits.Read( stream, SplitDifference );
			else if ( bits.ReadUnary( stream ) == 6 )
				bits.Read( stream, 1 );
		}
	}

	/// <summary>Reads where the coefficients that aren't zero are, and their sizes. False when that can't be right.</summary>
	bool ReadCoefficients( ref BitStreams bits, in RadAudioFrame frame, RadAudioStream stream, int channels, int top )
	{
		var isGood = true;
		var denseBlocks = frame.IsShort ? 0 : stream.DenseBlocks[frame.Mode];
		var denseCount = ReadDensePlaces( ref bits, stream, frame.Mode, denseBlocks, channels );
		var denseSecond = 0;
		while ( denseSecond < denseCount && _places[denseSecond] < Long )
			denseSecond++;

		// Runs of zeros above the dense part, through both channels.
		int first = 64 * denseBlocks, position = first, channel = 0, count = denseCount, runsSecond = -1, wideRuns = 0;
		for ( var i = 0; i < frame.Runs; i++ )
		{
			var run = bits.Read( i % 3, Run );
			if ( run == EndOfChannel )
			{
				if ( ++channel >= channels )
				{
					isGood = false;
					break;
				}
				_wideRuns[wideRuns++] = -1 - count;
				runsSecond = count;
				position = first;
				continue;
			}
			position += run;
			if ( run == LastRun )
				continue;
			if ( position >= Long || count >= MaxCoefficients || wideRuns >= MaxCoefficients )
			{
				isGood = false;
				break;
			}
			if ( run >= FirstWideRun )
				_wideRuns[wideRuns++] = count;
			_places[count++] = channel * Long + position++;
		}
		if ( runsSecond < 0 )
			runsSecond = count;

		// Sizes come channel by channel: those of its dense part, then the rest.
		var ordered = 0;
		AddOrder( 0, denseSecond );
		AddOrder( denseCount, runsSecond );
		AddOrder( denseSecond, denseCount );
		AddOrder( runsSecond, count );

		ReadSizes( ref bits, frame, stream, count, wideRuns );

		for ( var c = 0; c < channels; c++ )
			Array.Clear( _quantized[c] );
		for ( var i = 0; i < count; i++ )
		{
			var place = _places[_order[i]];
			var c = place >= Long ? 1 : 0;
			place -= c * Long;
			if ( place < top )
				_quantized[c][place] = _sizes[i];
			else
				isGood = false;
		}
		return isGood;

		void AddOrder( int from, int to )
		{
			for ( var i = from; i < to; i++ )
				_order[ordered++] = i;
		}
	}

	/// <summary>
	/// The low coefficients of a long frame, for which words of 8 bits say whether each is zero: one table of words after the
	/// other, both channels together. Returns how many aren't zero.
	/// </summary>
	int ReadDensePlaces( ref BitStreams bits, RadAudioStream stream, int mode, int blocks, int channels )
	{
		if ( blocks == 0 )
			return 0;

		for ( var table = 0; table < Maps.Length; table++ )
		{
			var word = 0;
			for ( var c = 0; c < channels; c++ )
			{
				for ( var block = 0; block < blocks; block++ )
				{
					if ( stream.MapTables[mode, block] != table )
						continue;
					for ( var i = 64 * block; i < 64 * block + 64; i += 8 )
					{
						var map = bits.Read( word++ % 3, Maps[table] );
						for ( var bit = 0; bit < 8; bit++ )
							_quantized[c][i + bit] = map >> bit & 1;
					}
				}
			}
		}

		var count = 0;
		for ( var c = 0; c < channels; c++ )
			for ( var i = 0; i < 64 * blocks; i++ )
				if ( _quantized[c][i] != 0 )
					_places[count++] = c * Long + i;
		return count;
	}

	/// <summary>Reads the sizes in pairs, then the last two bits of wide runs, then the sizes too big for a pair.</summary>
	void ReadSizes( ref BitStreams bits, in RadAudioFrame frame, RadAudioStream stream, int count, int wideRuns )
	{
		var pairs = frame.IsShort ? PairsFine : stream.PairCode( frame.Mode );
		for ( var i = 0; i < count; i += 2 )
		{
			var pair = bits.Read( i / 2 % 3, pairs );
			_sizes[i] = (pair >> 4) - 8;
			_sizes[i + 1] = (pair & 15) - 8;
		}

		for ( var i = 0; i < wideRuns; i++ )
		{
			if ( _wideRuns[i] < 0 )
				continue;
			var more = bits.Read( 2, 2 );
			var end = count;
			for ( var j = i + 1; j < wideRuns; j++ )
			{
				if ( _wideRuns[j] >= 0 )
					continue;
				end = -1 - _wideRuns[j];
				break;
			}
			for ( var j = _wideRuns[i]; j < end; j++ )
				_places[j] += more;
		}

		// An odd last coefficient has a pair too, whose second size says nothing.
		var big = frame.IsShort ? BigFine : stream.BigCode( frame.Mode );
		for ( int i = 0, word = 0; i < count + (count & 1); i++ )
			if ( _sizes[i] == BigSize )
				_sizes[i] = bits.Read( word++ % 3, big );
	}

	/// <summary>Scales each band, or each piece of a wide band, to its energy.</summary>
	void ScaleBands( int channel, int[] edges, bool isShort )
	{
		for ( int b = 0, split = 0; b < edges.Length - 1; b++ )
		{
			int from = edges[b], to = edges[b + 1];
			var level = _fineLevels[channel, b];
			var isSilent = _levels[channel, b] < LowestLevel;
			if ( isShort || b < FirstWideBand || isSilent )
			{
				Scale( channel, from, to, level, isSilent, isShort );
				if ( !isShort && b >= FirstWideBand )
					split += PieceCount( edges, b ) - 1;
				continue;
			}

			var energy = Math.Pow( 4, level ) * (to - from);
			for ( ; from + PieceWidth < to; from += PieceWidth )
			{
				var pieces = (to - from) / PieceWidth;
				var ratio = Math.Pow( 4, GetSplitRatio( pieces, _splits[channel, split++] ) );
				var pieceEnergy = ratio / (ratio + pieces - 1) * energy;
				Scale( channel, from, from + PieceWidth, EnergyLevel( pieceEnergy / PieceWidth ), false, false );
				energy -= pieceEnergy;
			}
			Scale( channel, from, to, EnergyLevel( Math.Max( energy, 0 ) / (to - from) ), false, false );
		}
	}

	static double EnergyLevel( double energy ) => 0.5 * Math.Log2( energy + 1e-9 );

	/// <summary>Scales coefficients to a level, and fills in noise for those that weren't sent.</summary>
	void Scale( int channel, int from, int to, double level, bool isSilent, bool isShort )
	{
		var quantized = _quantized[channel];
		var spectrum = _spectrum[channel];
		int width = to - from, count = 0;
		double sum = 0;
		for ( var i = from; i < to; i++ )
		{
			if ( quantized[i] == 0 )
				continue;
			count++;
			sum += quantized[i] * (double)quantized[i];
		}

		var filled = count == 0 ? 0 : Math.Clamp( count * 16 / width, 1, 16 );
		var amplitude = Math.Pow( 2, Math.Min( level, 24 ) );
		var noise = isSilent ? 0 : amplitude * UnsentLevel[filled] * 1.732;
		var gain = count == 0 ? 0 : (float)(amplitude * Math.Sqrt( width / sum ) * (isShort || width < 16 ? 1 : SentGain[filled]));
		for ( var i = from; i < to; i++ )
		{
			if ( quantized[i] != 0 )
			{
				spectrum[i] = quantized[i] * gain;
			}
			else if ( noise > 0 )
			{
				_noise = _noise * 1664525 + 1013904223;
				spectrum[i] = (float)(((_noise >> 8) / 8388608.0 - 1) * noise);
			}
		}
	}

	/// <summary>Turns the bands sent as middle and side back into left and right.</summary>
	void JoinMidSide( in RadAudioFrame frame, int[] edges )
	{
		float[] left = _spectrum[0], right = _spectrum[1];
		for ( var b = 0; b < edges.Length - 1; b++ )
		{
			if ( !frame.IsMidSide && (frame.IsShort || (frame.MidSideMask >> b / 3 & 1) == 0) )
				continue;
			for ( var i = edges[b]; i < edges[b + 1]; i++ )
				(left[i], right[i]) = (left[i] + right[i], left[i] - right[i]);
		}
	}

	/// <summary>
	/// The three bit streams of a frame, each with the lowest bit first: one from the start, one backwards from the end, and one
	/// from a place in between. Past the frame's data they read as zeros.
	/// </summary>
	ref struct BitStreams( ReadOnlySpan<byte> data, int thirdStream )
	{
		readonly ReadOnlySpan<byte> _data = data;
		int _first, _second, _third = thirdStream * 8;

		public int Read( int stream, RadAudioCode code )
		{
			var next = Peek( stream );
			Skip( stream, code.Lengths[next] );
			return code.Values[next];
		}

		public int Read( int stream, int count )
		{
			var next = Peek( stream );
			Skip( stream, count );
			return next & (1 << count) - 1;
		}

		/// <summary>Counts the ones before the next zero.</summary>
		public int ReadUnary( int stream )
		{
			var count = 0;
			while ( count < 32 && Read( stream, 1 ) == 1 )
				count++;
			return count;
		}

		/// <summary>Whether the streams have used exactly the bytes they have.</summary>
		public readonly bool IsAtEnd( int thirdStream ) =>
			Math.Max( 3, (_first + 7) / 8 ) == thirdStream && (_second + 7) / 8 + (_third + 7) / 8 == _data.Length;

		readonly int Peek( int stream )
		{
			var position = stream == 0 ? _first : stream == 1 ? _second : _third;
			var at = position >> 3;
			var value = 0;
			for ( var i = 0; i < 3; i++ )
			{
				var index = stream == 1 ? _data.Length - 1 - at - i : at + i;
				if ( index >= 0 && index < _data.Length )
					value |= _data[index] << 8 * i;
			}
			return value >> (position & 7) & (1 << RadAudioCode.MaxLength) - 1;
		}

		void Skip( int stream, int count )
		{
			if ( stream == 0 )
				_first += count;
			else if ( stream == 1 )
				_second += count;
			else
				_third += count;
		}
	}
}
