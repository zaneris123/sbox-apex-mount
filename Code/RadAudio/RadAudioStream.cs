using System;
using System.Numerics;

namespace ApexMount.RadAudio;

/// <summary>Where a frame's data is and how to read it.</summary>
internal readonly record struct RadAudioFrame
{
	public int Start { get; init; }
	public int Length { get; init; }

	/// <summary>The time its middle is at, in samples.</summary>
	public int Time { get; init; }

	/// <summary>128 coefficients instead of 1024.</summary>
	public bool IsShort { get; init; }

	/// <summary>Which of the header's modes a long frame uses, 0-3.</summary>
	public int Mode { get; init; }

	/// <summary>How many words of zero runs it has.</summary>
	public int Runs { get; init; }

	/// <summary>Where its third bit stream starts.</summary>
	public int ThirdStream { get; init; }

	/// <summary>Has two channels. Otherwise a stereo stream's channels are the same.</summary>
	public bool IsStereo { get; init; }

	/// <summary>The channels are their middle and side: in every band, or in the groups of three bands whose bit is set.</summary>
	public bool IsMidSide { get; init; }
	public int MidSideMask { get; init; }

	/// <summary>The second channel's levels, or splits, are sent as differences from the first's.</summary>
	public bool HasLevelDifferences { get; init; }
	public bool HasSplitDifferences { get; init; }

	public int Size => IsShort ? RadAudioTransform.Short : RadAudioTransform.Long;
}

/// <summary>One stream of one or two channels: what its header says, and finding its frames. A sound has one for each pair of channels.</summary>
internal sealed class RadAudioStream
{
	public const int HeaderSize = 0x80;

	static readonly byte[] Magic = [0x60, (byte)'R', (byte)'a', (byte)'d', (byte)'A', (byte)'u', (byte)'d', 0x1A];

	public RadAudioLayout Layout { get; }
	public int Channels { get; }

	/// <summary>The fine levels of a short frame's lowest bands (see <see cref="RadAudioLayout.LowShortFine"/>).</summary>
	public int[] LowShortFine { get; }

	/// <summary>By mode: how many blocks of 64 bins say of every coefficient whether it's zero.</summary>
	public int[] DenseBlocks { get; } = new int[4];

	/// <summary>By mode and block: the table of <see cref="RadAudioTables.Maps"/> that block uses.</summary>
	public int[,] MapTables { get; } = new int[4, 12];

	readonly int[] _codes = new int[4];
	readonly int _longExtra;

	public RadAudioCode PairCode( int mode ) => (_codes[mode] & 2) != 0 ? RadAudioTables.PairsCoarse : RadAudioTables.PairsFine;
	public RadAudioCode BigCode( int mode ) => (_codes[mode] & 4) != 0 ? RadAudioTables.BigCoarse : RadAudioTables.BigFine;

	/// <summary>Reads a stream's header.</summary>
	public RadAudioStream( ReadOnlySpan<byte> header )
	{
		if ( header.Length < HeaderSize || !header[..Magic.Length].SequenceEqual( Magic ) )
			throw new InvalidDataException( "Not RAD Audio: the stream header is missing." );

		header = header[12..];
		var rate = header[0] | header[1] << 8;
		_longExtra = header[2] | header[3] << 8;
		Channels = header[4];
		Layout = RadAudioTables.FindLayout( rate ) ?? throw new NotSupportedException( $"RAD Audio at {rate} Hz isn't supported." );
		if ( Channels is not (1 or 2) )
			throw new InvalidDataException( $"A RAD Audio stream has {Channels} channels." );
		if ( !Layout.LowShortFine.TryGetValue( header[66], out var fine ) )
			throw new NotSupportedException( $"RAD Audio setting 0x{header[66]:X2} isn't known." );
		LowShortFine = fine;

		for ( var mode = 0; mode < 4; mode++ )
		{
			DenseBlocks[mode] = Nibble( header[(5 + mode / 2)..], mode & 1 );
			_codes[mode] = header[7 + mode];
			if ( DenseBlocks[mode] > MapTables.GetLength( 1 ) || (_codes[mode] & ~6) != 0 )
				throw new NotSupportedException( "The RAD Audio frame modes aren't known." );
			for ( var block = 0; block < DenseBlocks[mode]; block++ )
			{
				MapTables[mode, block] = Nibble( header[(12 + 6 * mode)..], block );
				if ( MapTables[mode, block] >= RadAudioTables.Maps.Length )
					throw new NotSupportedException( "The RAD Audio frame modes aren't known." );
			}
		}
	}

	static int Nibble( ReadOnlySpan<byte> data, int index ) => data[index / 2] >> 4 * (index & 1) & 15;

	/// <summary>
	/// Finds the frames of a sound's streams. A table whose length isn't known stands before the first frame, so the frames are
	/// followed from each place that could be the first, to one from which they lead to the exact end of the data.
	/// </summary>
	public static List<RadAudioFrame>[] FindFrames( ReadOnlySpan<byte> data, int from, RadAudioStream[] streams )
	{
		const int maxTable = 1 << 18, maxTries = 200;
		var end = Math.Min( data.Length, from + maxTable );
		for ( int start = from, tries = 0; start < end && tries < maxTries; start += 8 )
		{
			if ( data[start] != FrameMarker )
				continue;
			if ( FollowFrames( data, start, streams, out var steps ) is { } frames )
				return frames;
			if ( steps > 16 )
				tries++;
		}
		throw new InvalidDataException( "The sound's data is damaged: its frames don't lead to its end." );
	}

	const byte FrameMarker = 0x55;

	static List<RadAudioFrame>[] FollowFrames( ReadOnlySpan<byte> data, int position, RadAudioStream[] streams, out int steps )
	{
		var frames = streams.Select( _ => new List<RadAudioFrame>() ).ToArray();
		steps = 0;
		while ( position < data.Length )
		{
			if ( data[position++] != FrameMarker )
				return null;

			// With more than one stream, the bytes after the first one's frame come first.
			var rest = 0;
			if ( streams.Length > 1 )
			{
				if ( position + 2 > data.Length )
					return null;
				rest = data[position] | data[position + 1] << 8;
				position += 2;
			}
			for ( var i = 0; i < streams.Length; i++ )
			{
				var start = position;
				if ( !streams[i].TryReadFrame( data, ref position, frames[i] ) )
					return null;
				if ( i > 0 )
					rest -= position - start;
			}
			if ( rest != 0 )
				return null;
			steps++;
		}
		return frames[0].Count > 0 ? frames : null;
	}

	/// <summary>Reads a frame's header, adds the frame and moves past it. False when there can't be a frame here.</summary>
	bool TryReadFrame( ReadOnlySpan<byte> data, ref int position, List<RadAudioFrame> frames )
	{
		int from = position, at = position;
		if ( at + 5 > data.Length )
			return false;

		int flags = data[at++], moreFlags = 0, extra = 0;
		if ( (BitOperations.PopCount( (uint)flags ) & 1) == 0 )
			return false;
		bool isShort = (flags & 0x02) != 0, isStereo = (flags & 0x08) != 0;
		if ( isStereo ? Channels != 2 : (flags & 0x70) != 0 )
			return false;
		if ( (flags & 0x80) != 0 )
		{
			moreFlags = data[at++];
			extra++;
		}
		if ( (moreFlags & 0x24) != 0 || at + 8 > data.Length )
			return false;

		int size = data[at++];
		if ( (moreFlags & 0x40) != 0 )
		{
			size = (short)(size | data[at++] << 8);
			extra++;
		}
		int runs = data[at++];
		if ( (moreFlags & 0x10) != 0 )
		{
			runs |= data[at++] << 8;
			extra++;
		}
		int thirdStream = data[at++];
		int mask = (flags & 0x10) != 0 ? data[at++] : 0;
		if ( (moreFlags & 0x80) != 0 )
		{
			// The samples to cut from the end, which the sound's own length says too.
			if ( at + 2 > data.Length )
				return false;
			at += 2;
			extra += 2;
		}

		var end = from + size + 4 + (isShort ? 0 : _longExtra / 2 * (isStereo ? 2 : 1)) + extra;
		if ( end < at || end > data.Length || at + thirdStream > end )
			return false;

		var frame = new RadAudioFrame
		{
			Start = at, Length = end - at, IsShort = isShort, Mode = moreFlags & 3, Runs = runs, ThirdStream = thirdStream,
			IsStereo = isStereo, IsMidSide = (moreFlags & 0x08) != 0, MidSideMask = mask,
			HasLevelDifferences = (flags & 0x40) != 0, HasSplitDifferences = (flags & 0x20) != 0,
		};
		if ( frames.Count > 0 )
			frame = frame with { Time = frames[^1].Time + (frames[^1].Size + frame.Size) / 2 };
		if ( frame.Time < 0 || frame.Time > int.MaxValue - 4 * RadAudioTransform.Long )
			return false;

		frames.Add( frame );
		position = end;
		return true;
	}
}
