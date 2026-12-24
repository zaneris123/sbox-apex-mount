using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ApexMount.Oodle;

namespace ApexMount.Formats;

/// <summary>
/// The index of Apex's sounds (audio/ship/general.mbnk, a bank of the Miles Sound System): their names and where the data of each
/// is in the .mstr files (<see cref="MilesStreamFile"/>). Offsets are from the start of the file, little-endian:
/// <code>
/// 0x00 "KNBC"  u32 version (50)  u32 size (the file ends with "SZ &lt;size&gt; HASH &lt;hex&gt; END")
/// 0x0C "KNAB"  u32 project  u32 hash
/// 0x1A u8 generations (the .mstr files and their patches: 2)  u8 languages (10)
/// 0x1C u32 events            0x38 u32 sounds without a language   0x3C u32 sounds in each language
/// 0x48 u64 string table      0x68 u64 event table                 0x90 u64 stream table
/// </code>
/// The stream table has a header size and hash for each .mstr file, the same as in the file itself: for each generation, the one
/// without a language and then one per language. The sounds' records (<see cref="MilesSound"/>) end 4 bytes before
/// <c>size</c>: first those without a language, then those of each language, all languages in the same order.
/// <para>
/// The events, which the game plays and which choose among sounds, are packed in a way that isn't understood. Whether a sound
/// loops is in there too, not in its record.
/// </para>
/// </summary>
public sealed class MilesBank
{
	readonly ReadBytes _read;
	readonly long _length, _strings, _records;

	/// <summary>How many sounds there are without a language, such as effects and music. They come first.</summary>
	public int CommonCount { get; }

	/// <summary>How many sounds there are in each language: the voices.</summary>
	public int LocalizedCount { get; }

	public int Count => CommonCount + LocalizedCount;

	public int Languages { get; }

	/// <summary>The .mstr files sounds are in (see <see cref="MilesSound.Stream"/>).</summary>
	public IReadOnlyList<MilesStreamId> Streams { get; }

	public MilesBank( ReadBytes read, long length )
	{
		_read = read;
		_length = length;
		var header = Read( 0, 0x98 );
		if ( !header.AsSpan().StartsWith( "KNBC"u8 ) || !header.AsSpan( 0x0C ).StartsWith( "KNAB"u8 ) )
			throw new InvalidDataException( "Not a Miles sound bank." );

		var size = BinaryPrimitives.ReadUInt32LittleEndian( header.AsSpan( 0x08 ) );
		var generations = header[0x1A];
		Languages = header[0x1B];
		CommonCount = BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( 0x38 ) );
		LocalizedCount = BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( 0x3C ) );
		_strings = BinaryPrimitives.ReadInt64LittleEndian( header.AsSpan( 0x48 ) );
		var streams = BinaryPrimitives.ReadInt64LittleEndian( header.AsSpan( 0x90 ) );
		if ( CommonCount < 0 || LocalizedCount < 0 || size > length )
			throw new InvalidDataException( "The sound bank's header is damaged." );
		_records = size - 4 - (CommonCount + (long)LocalizedCount * Languages) * MilesSound.RecordSize;
		if ( _records <= 0 )
			throw new InvalidDataException( "The sound bank's header is damaged." );

		var table = Read( streams, generations * (1 + Languages) * 8 );
		var ids = new MilesStreamId[table.Length / 8];
		for ( var i = 0; i < ids.Length; i++ )
			ids[i] = MilesStreamId.Read( table.AsSpan( i * 8 ) );
		Streams = ids;
	}

	/// <summary>Reads the record of a sound. <paramref name="language"/> only matters to sounds in languages.</summary>
	public MilesSound ReadSound( int sound, int language )
	{
		if ( sound < 0 || sound >= Count || language < 0 || language >= Languages )
			throw new ArgumentOutOfRangeException( nameof( sound ) );
		var record = sound < CommonCount ? sound : sound + (long)language * LocalizedCount;
		return MilesSound.Read( Read( _records + record * MilesSound.RecordSize, MilesSound.RecordSize ), Languages );
	}

	/// <summary>Reads the names of a range of sounds.</summary>
	public string[] ReadNames( int first, int count )
	{
		if ( count == 0 )
			return [];

		var records = Read( _records + (long)first * MilesSound.RecordSize, count * MilesSound.RecordSize );
		var offsets = new uint[count];
		uint min = uint.MaxValue, max = 0;
		for ( var i = 0; i < count; i++ )
		{
			offsets[i] = MilesSound.ReadNameOffset( records.AsSpan( i * MilesSound.RecordSize ) );
			min = Math.Min( min, offsets[i] );
			max = Math.Max( max, offsets[i] );
		}

		const int maxName = 512;
		var strings = Read( _strings + min, (int)Math.Min( max - min + maxName, _length - _strings - min ) );
		var names = new string[count];
		for ( var i = 0; i < count; i++ )
		{
			var name = strings.AsSpan( (int)(offsets[i] - min) );
			var end = name.IndexOf( (byte)0 );
			names[i] = Encoding.UTF8.GetString( end < 0 ? name : name[..end] );
		}
		return names;
	}

	byte[] Read( long position, int count )
	{
		if ( position < 0 || count < 0 || position + count > _length )
			throw new InvalidDataException( "The sound bank is damaged: it points outside itself." );
		var data = new byte[count];
		_read( position, data );
		return data;
	}
}

/// <summary>
/// Where a sound's data is. From its record in the bank:
/// <code>
/// +4  u32 name (in the string table)   +12 u16 language (0xFFFF for none)  u16 generation
/// +16 u32 size                         +20 u16 sample rate
/// +40 u32 header size                  +52 u64 header offset   +60 u64 data offset
/// </code>
/// </summary>
/// <param name="Stream">The .mstr file it's in, one of <see cref="MilesBank.Streams"/>.</param>
/// <param name="Size">The size of its header and data together.</param>
/// <param name="HeaderSize">The size of its header, which small sounds are wholly in.</param>
/// <param name="HeaderOffset">Where its header is, from the start of the file.</param>
/// <param name="DataOffset">Where the rest is, from the end of all headers.</param>
public readonly record struct MilesSound( int Stream, int Size, int HeaderSize, long HeaderOffset, long DataOffset )
{
	public const int RecordSize = 80;

	internal static uint ReadNameOffset( ReadOnlySpan<byte> record ) => BinaryPrimitives.ReadUInt32LittleEndian( record[4..] );

	internal static MilesSound Read( ReadOnlySpan<byte> record, int languages )
	{
		var language = BinaryPrimitives.ReadUInt16LittleEndian( record[12..] );
		var generation = BinaryPrimitives.ReadUInt16LittleEndian( record[14..] );
		return new MilesSound(
			generation * (1 + languages) + (language == 0xFFFF ? 0 : 1 + language),
			BinaryPrimitives.ReadInt32LittleEndian( record[16..] ),
			BinaryPrimitives.ReadInt32LittleEndian( record[40..] ),
			BinaryPrimitives.ReadInt64LittleEndian( record[52..] ),
			BinaryPrimitives.ReadInt64LittleEndian( record[60..] ) );
	}
}
