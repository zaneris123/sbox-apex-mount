using System;
using System.Buffers.Binary;
using System.IO;

namespace ApexMount.Formats;

/// <summary>What the bank and a .mstr file both say of the file, to tell which it is.</summary>
public readonly record struct MilesStreamId( uint HeadersSize, uint Hash )
{
	internal static MilesStreamId Read( ReadOnlySpan<byte> data ) =>
		new( BinaryPrimitives.ReadUInt32LittleEndian( data ), BinaryPrimitives.ReadUInt32LittleEndian( data[4..] ) );
}

/// <summary>
/// A file with the data of sounds (general_stream.mstr, general_english.mstr and their patches), which the bank says where to find
/// (<see cref="MilesBank"/>):
/// <code>
/// 0x00 "RTSC"  u16 version (2)  u16 (0xFFFF without a language)
/// 0x08 u32 headers size   0x0C u32 generation   0x10 u32 project   0x14 u32 hash
/// 0x18 u64 end of the data
/// </code>
/// The headers of all sounds come first, then the rest of their data. A sound's header has:
/// <code>
/// 0x00 "ADAR"  0x09 u8 channels  0x10 u64 samples  0x18 u64 size
/// 0x68 RAD Audio stream headers, 0x80 bytes for each pair of channels:
///      0x60 "RadAud" 0x1A  u32 0  u16 sample rate  u16  u8 channels, then settings of the codec
/// </code>
/// then a table that isn't needed, and the first of its frames.
/// </summary>
public sealed class MilesStreamFile : IDisposable
{
	const int FileHeaderSize = 0x20;

	readonly Stream _stream;
	readonly object _gate = new();
	readonly long _end;

	public MilesStreamId Id { get; }

	/// <summary>Opens a file. It's read as needed and closed with this.</summary>
	public MilesStreamFile( Stream stream )
	{
		_stream = stream;
		var header = new byte[FileHeaderSize];
		stream.ReadExactly( header );
		if ( !header.AsSpan().StartsWith( "RTSC"u8 ) )
			throw new InvalidDataException( "Not a Miles stream file." );
		Id = new MilesStreamId( BinaryPrimitives.ReadUInt32LittleEndian( header.AsSpan( 0x08 ) ), BinaryPrimitives.ReadUInt32LittleEndian( header.AsSpan( 0x14 ) ) );
		_end = Math.Min( BinaryPrimitives.ReadInt64LittleEndian( header.AsSpan( 0x18 ) ), stream.Length );
	}

	/// <summary>Reads a sound's header and data, as one.</summary>
	public byte[] ReadSound( MilesSound sound )
	{
		if ( sound.Size <= 0 || sound.HeaderSize <= 0 || sound.HeaderOffset < 0 || sound.DataOffset < 0 )
			throw new InvalidDataException( "The sound's place in its file is damaged." );
		var data = new byte[sound.Size];
		var inHeader = Math.Min( sound.HeaderSize, sound.Size );
		Read( sound.HeaderOffset, data.AsSpan( 0, inHeader ) );
		Read( Id.HeadersSize + sound.DataOffset, data.AsSpan( inHeader ) );
		return data;
	}

	void Read( long position, Span<byte> destination )
	{
		if ( destination.IsEmpty )
			return;
		if ( position + destination.Length > _end )
			throw new InvalidDataException( "The sound's data runs past the end of its file." );
		lock ( _gate )
		{
			_stream.Position = position;
			_stream.ReadExactly( destination );
		}
	}

	public void Dispose()
	{
		lock ( _gate )
			_stream.Dispose();
	}
}
