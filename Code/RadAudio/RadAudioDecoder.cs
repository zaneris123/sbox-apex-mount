// A decoder for RAD Audio, the codec of Apex Legends' sounds. Written from an analysis of the game's data files: the frames of
// sounds were compared with other recordings of the same sounds until every bit of a frame was accounted for. It contains no
// code from Epic Games, RAD Game Tools or any game, and none of their programs were taken apart for it.
//
// What is approximate: how a wide band's energy is shared between its pieces (RadAudioTables.GetSplitRatio, measured), and the
// noise in place of the coefficients that weren't sent (the format says something about it that isn't understood).

using System;
using System.Buffers.Binary;
using ApexMount.Formats;

namespace ApexMount.RadAudio;

/// <summary>What a sound's header says of it.</summary>
public readonly record struct RadAudioInfo( int SampleRate, int Channels, int Samples );

/// <summary>
/// Decodes RAD Audio at 44.1 and 48 kHz with 1 to 16 channels. A decoder can be used again, but not by several threads at once.
/// </summary>
public sealed partial class RadAudioDecoder
{
	/// <summary>Where the first stream's header is in a sound's data (see <see cref="MilesStreamFile"/>).</summary>
	const int StreamHeaders = 0x68;

	/// <summary>How many frames the last sound had, and how many of them didn't end exactly where they should.</summary>
	public int Frames { get; private set; }
	public int BadFrames { get; private set; }

	/// <summary>Reads a sound's rate, channels and length from its header.</summary>
	public static RadAudioInfo ReadInfo( ReadOnlySpan<byte> data )
	{
		if ( data.Length < StreamHeaders + RadAudioStream.HeaderSize || !data.StartsWith( "ADAR"u8 ) )
			throw new InvalidDataException( "Not a sound of Apex Legends." );

		int samples = BinaryPrimitives.ReadInt32LittleEndian( data[0x10..] ), channels = data[9];
		if ( samples < 0 || channels is < 1 or > 16 )
			throw new InvalidDataException( "The sound's header is damaged." );
		return new RadAudioInfo( new RadAudioStream( data[StreamHeaders..] ).Layout.Rate, channels, samples );
	}

	/// <summary>
	/// Decodes a whole sound (its header and data, without the padding after them) to samples from -1 to 1, channels interleaved.
	/// Throws an <see cref="InvalidDataException"/> when it's damaged and a
	/// <see cref="NotSupportedException"/> when it's of a kind that isn't known.
	/// </summary>
	public float[] Decode( ReadOnlySpan<byte> data, out RadAudioInfo info )
	{
		info = ReadInfo( data );
		var streams = ReadStreams( data, info );
		var frames = RadAudioStream.FindFrames( data, StreamHeaders + streams.Length * RadAudioStream.HeaderSize, streams );
		var last = frames[0][^1];
		var available = last.Time + last.Size;
		if ( info.Samples > available + RadAudioTransform.Long )
			throw new InvalidDataException( $"The sound's data ends early, after {available} of {info.Samples} samples." );

		Frames = BadFrames = 0;
		_noise = 1;
		var output = new float[(long)info.Samples * info.Channels];
		for ( int i = 0, channel = 0; i < streams.Length; i++ )
		{
			DecodeStream( data, streams[i], frames[i], output, channel, info.Channels );
			channel += streams[i].Channels;
		}
		for ( var i = 0; i < output.Length; i++ )
			output[i] = Math.Clamp( output[i], -1, 1 );
		return output;
	}

	static RadAudioStream[] ReadStreams( ReadOnlySpan<byte> data, RadAudioInfo info )
	{
		var streams = new RadAudioStream[(info.Channels + 1) / 2];
		for ( var i = 0; i < streams.Length; i++ )
		{
			streams[i] = new RadAudioStream( data[Math.Min( StreamHeaders + i * RadAudioStream.HeaderSize, data.Length )..] );
			if ( streams[i].Layout.Rate != info.SampleRate )
				throw new InvalidDataException( "The sound's streams have different sample rates." );
		}
		if ( streams.Sum( x => x.Channels ) != info.Channels )
			throw new InvalidDataException( $"The sound's streams don't add up to its {info.Channels} channels." );
		return streams;
	}

	void DecodeStream( ReadOnlySpan<byte> data, RadAudioStream stream, List<RadAudioFrame> frames, float[] output, int channel, int channels )
	{
		for ( var i = 0; i < frames.Count; i++ )
		{
			var frame = frames[i];
			ReadFrame( data.Slice( frame.Start, frame.Length ), frame, stream );
			_transform.Transform( _spectrum[0], frame.Size );
			if ( frame.IsStereo )
				_transform.Transform( _spectrum[1], frame.Size );

			var fadeIn = i > 0 ? Math.Min( frame.Size, frames[i - 1].Size ) : frame.Size;
			var fadeOut = i + 1 < frames.Count ? Math.Min( frame.Size, frames[i + 1].Size ) : frame.Size;
			for ( var c = 0; c < stream.Channels; c++ )
				RadAudioTransform.Overlap( output, channel + c, channels, _spectrum[frame.IsStereo ? c : 0], frame.Time, frame.Size, fadeIn, fadeOut );
		}
	}
}
