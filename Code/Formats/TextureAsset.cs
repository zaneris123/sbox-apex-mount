using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Formats;

/// <summary>
/// Texture formats used by txtr assets. The numeric value is the format index stored in the asset header, and the
/// order follows DXGI_FORMAT with the formats Respawn never uses left out.
/// </summary>
public enum TextureFormat : ushort
{
	BC1_UNORM = 0,
	BC1_UNORM_SRGB = 1,
	BC2_UNORM = 2,
	BC2_UNORM_SRGB = 3,
	BC3_UNORM = 4,
	BC3_UNORM_SRGB = 5,
	BC4_UNORM = 6,
	BC4_SNORM = 7,
	BC5_UNORM = 8,
	BC5_SNORM = 9,
	BC6H_UF16 = 10,
	BC6H_SF16 = 11,
	BC7_UNORM = 12,
	BC7_UNORM_SRGB = 13,
	R32G32B32A32_FLOAT = 14,
	R32G32B32A32_UINT = 15,
	R32G32B32A32_SINT = 16,
	R32G32B32_FLOAT = 17,
	R32G32B32_UINT = 18,
	R32G32B32_SINT = 19,
	R16G16B16A16_FLOAT = 20,
	R16G16B16A16_UNORM = 21,
	R16G16B16A16_UINT = 22,
	R16G16B16A16_SNORM = 23,
	R16G16B16A16_SINT = 24,
	R32G32_FLOAT = 25,
	R32G32_UINT = 26,
	R32G32_SINT = 27,
	R10G10B10A2_UNORM = 28,
	R10G10B10A2_UINT = 29,
	R11G11B10_FLOAT = 30,
	R8G8B8A8_UNORM = 31,
	R8G8B8A8_UNORM_SRGB = 32,
	R8G8B8A8_UINT = 33,
	R8G8B8A8_SNORM = 34,
	R8G8B8A8_SINT = 35,
	R16G16_FLOAT = 36,
	R16G16_UNORM = 37,
	R16G16_UINT = 38,
	R16G16_SNORM = 39,
	R16G16_SINT = 40,
	R32_FLOAT = 41,
	R32_UINT = 42,
	R32_SINT = 43,
	R8G8_UNORM = 44,
	R8G8_UINT = 45,
	R8G8_SNORM = 46,
	R8G8_SINT = 47,
	R16_FLOAT = 48,
	R16_UNORM = 49,
	R16_UINT = 50,
	R16_SNORM = 51,
	R16_SINT = 52,
	R8_UNORM = 53,
	R8_UINT = 54,
	R8_SNORM = 55,
	R8_SINT = 56,
	A8_UNORM = 57,
	R9G9B9E5_SHAREDEXP = 58,
	R10G10B10_XR_BIAS_A2_UNORM = 59,
	D32_FLOAT = 60,
	D16_UNORM = 61,
}

/// <summary>Where a mip level's pixels are stored.</summary>
public enum MipStorage
{
	/// <summary>In the asset's data page inside the rpak.</summary>
	Permanent,
	/// <summary>In a mandatory .starpak (the asset's StarpakOffset), usually Oodle compressed.</summary>
	Streamed,
	/// <summary>In an optional .opt.starpak (the asset's OptStarpakOffset), usually Oodle compressed.</summary>
	OptStreamed,
}

/// <summary>One mip level. <see cref="Size"/> is the tightly packed size of one layer, without padding.</summary>
public readonly record struct TextureMip( int Level, int Width, int Height, int Size, MipStorage Storage );

/// <summary>
/// A txtr asset (version 10, header size 0x38).
/// <para>
/// Header layout:
/// <code>
/// 0x00 u64     name pointer (zero in retail, names are stripped)
/// 0x08 u16     format index (<see cref="TextureFormat"/>)
/// 0x0A u16     width
/// 0x0C u16     height
/// 0x0E u16     always 0 (depth?)
/// 0x10 u8      array size (number of layers; 6 for the one cube map seen)
/// 0x11 u8      layer type? 0 normally, 2 on the one 6 layer texture seen (cube map)
/// 0x12 u16     always 0
/// 0x14 u32     total size of the streamed and opt-streamed mips, all layers, unpadded (uncompressed size)
/// 0x18 u8      permanent mip count
/// 0x19 u8      streamed mip count
/// 0x1A u8      opt-streamed mip count
/// 0x1B u8      1 if there are any streamed or opt-streamed mips, else 0
/// 0x1C u8      always 0
/// 0x1D u8      usage/type id (correlates with format; 45 for most array textures)
/// 0x1E u16     2 bits per streamed mip (opt-streamed + streamed): 3 = compressed, 0 = stored
/// 0x20 u16[8]  per streamed mip value (unknown, compression related)
/// 0x30 u8[8]   per streamed mip value (unknown, compression related)
/// </code>
/// Mip level 0 is the largest. Levels [0, opt) are opt-streamed, [opt, opt + streamed) are streamed, and the rest are
/// permanent. The permanent mips sit in the data page smallest mip first, and every layer of every mip is padded to a
/// 16 byte boundary. Layers of one mip are stored together.
/// </para>
/// <para>
/// Checked against 40,000+ textures in 135 paks: the permanent size computed this way equals the gap to the next
/// data pointer (of any asset) in the same page for every texture, and 0x14 equals the computed streamed size.
/// The opt-streamed mips being the largest ones follows the usual convention and is not yet checked against starpak data.
/// </para>
/// </summary>
public sealed class TextureAsset
{
	public const int SupportedVersion = 10;
	public const int SupportedHeaderSize = 0x38;
	public const int PermanentAlignment = 16;

	public ulong Guid { get; }
	public int Width { get; }
	public int Height { get; }
	public int ArraySize { get; }
	/// <summary>Raw byte at 0x11. 2 was seen once on a 6 layer texture, which is likely a cube map.</summary>
	public int LayerType { get; }
	public bool IsCubeMap => LayerType == 2 && ArraySize % 6 == 0;
	public int FormatIndex { get; }
	public TextureFormat Format => (TextureFormat)FormatIndex;
	public string FormatName => Enum.IsDefined( typeof( TextureFormat ), (TextureFormat)FormatIndex ) ? Format.ToString() : $"Unknown{FormatIndex}";
	public bool IsKnownFormat => FormatIndex >= 0 && FormatIndex < FormatInfo.Length && FormatInfo[FormatIndex].BytesPerBlock > 0;
	public int BytesPerBlock { get; }
	/// <summary>Block edge in pixels: 4 for BCn formats, 1 for uncompressed ones.</summary>
	public int BlockSize { get; }
	public bool IsBlockCompressed => BlockSize > 1;
	public bool IsSrgb => FormatName.EndsWith( "_SRGB", StringComparison.Ordinal );

	public int PermanentMipCount { get; }
	public int StreamedMipCount { get; }
	public int OptStreamedMipCount { get; }
	public int MipCount => PermanentMipCount + StreamedMipCount + OptStreamedMipCount;
	/// <summary>Header 0x14: uncompressed bytes of all streamed and opt-streamed mips (all layers).</summary>
	public long StreamedDataSize { get; }
	/// <summary>
	/// Header 0x1E: 2 bits per opt-streamed/streamed mip (3 = compressed, 0 = stored). Assumed lowest bits for mip 0;
	/// the bit order is not verified yet.
	/// </summary>
	public int StreamedCompressionBits { get; }
	public int UsageType { get; }

	/// <summary>All mips, largest (level 0) first.</summary>
	public IReadOnlyList<TextureMip> Mips => _mips;

	public RPak.Asset Asset { get; }

	private readonly RPak _pak;
	private readonly TextureMip[] _mips;

	private static readonly (int BytesPerBlock, int BlockSize)[] FormatInfo = BuildFormatInfo();

	private static (int, int)[] BuildFormatInfo()
	{
		var t = new (int, int)[62];
		for ( var i = 0; i <= 13; i++ ) t[i] = (16, 4);
		t[0] = t[1] = t[6] = t[7] = (8, 4); // BC1, BC4
		for ( var i = 14; i <= 16; i++ ) t[i] = (16, 1);
		for ( var i = 17; i <= 19; i++ ) t[i] = (12, 1);
		for ( var i = 20; i <= 27; i++ ) t[i] = (8, 1);
		for ( var i = 28; i <= 43; i++ ) t[i] = (4, 1);
		for ( var i = 44; i <= 52; i++ ) t[i] = (2, 1);
		for ( var i = 53; i <= 57; i++ ) t[i] = (1, 1);
		t[58] = t[59] = t[60] = (4, 1);
		t[61] = (2, 1);
		return t;
	}

	/// <summary>Bytes per block and block edge for a format index, or (0, 0) when unknown.</summary>
	public static (int BytesPerBlock, int BlockSize) GetFormatInfo( int formatIndex ) =>
		formatIndex >= 0 && formatIndex < FormatInfo.Length ? FormatInfo[formatIndex] : (0, 0);

	public static bool CanRead( RPak.Asset asset ) =>
		asset.TypeName == "txtr" && asset.Version == SupportedVersion && asset.HeaderSize >= SupportedHeaderSize;

	public static TextureAsset Read( RPak pak, RPak.Asset asset ) => new( pak, asset );

	private TextureAsset( RPak pak, RPak.Asset asset )
	{
		if ( !CanRead( asset ) )
			throw new InvalidDataException( $"{asset.Guid:X16}: not a txtr v{SupportedVersion} asset ({asset.TypeName} v{asset.Version}, header {asset.HeaderSize})." );

		_pak = pak;
		Asset = asset;
		Guid = asset.Guid;

		var h = pak.Read( asset.Header, SupportedHeaderSize ).AsSpan();
		FormatIndex = BinaryPrimitives.ReadUInt16LittleEndian( h[0x08..] );
		Width = BinaryPrimitives.ReadUInt16LittleEndian( h[0x0A..] );
		Height = BinaryPrimitives.ReadUInt16LittleEndian( h[0x0C..] );
		ArraySize = Math.Max( 1, (int)h[0x10] );
		LayerType = h[0x11];
		StreamedDataSize = BinaryPrimitives.ReadUInt32LittleEndian( h[0x14..] );
		PermanentMipCount = h[0x18];
		StreamedMipCount = h[0x19];
		OptStreamedMipCount = h[0x1A];
		UsageType = h[0x1D];
		StreamedCompressionBits = BinaryPrimitives.ReadUInt16LittleEndian( h[0x1E..] );

		(BytesPerBlock, BlockSize) = GetFormatInfo( FormatIndex );

		_mips = new TextureMip[MipCount];
		for ( var level = 0; level < _mips.Length; level++ )
		{
			var w = Math.Max( 1, Width >> level );
			var hgt = Math.Max( 1, Height >> level );
			var storage = level < OptStreamedMipCount ? MipStorage.OptStreamed
				: level < OptStreamedMipCount + StreamedMipCount ? MipStorage.Streamed
				: MipStorage.Permanent;
			_mips[level] = new TextureMip( level, w, hgt, GetMipSize( w, hgt ), storage );
		}
	}

	/// <summary>Tightly packed size of one layer of a mip with these dimensions, or 0 for an unknown format.</summary>
	public int GetMipSize( int width, int height )
	{
		if ( BlockSize == 0 ) return 0;
		var bw = (width + BlockSize - 1) / BlockSize;
		var bh = (height + BlockSize - 1) / BlockSize;
		return bw * bh * BytesPerBlock;
	}

	private static int Align( int value ) => (value + PermanentAlignment - 1) & ~(PermanentAlignment - 1);

	/// <summary>Level of the largest permanent mip, or -1 when there are none.</summary>
	public int FirstPermanentMip => PermanentMipCount > 0 ? StreamedMipCount + OptStreamedMipCount : -1;

	/// <summary>Bytes the permanent mips take in the data page, padding included.</summary>
	public int PermanentDataSize
	{
		get
		{
			var size = 0;
			foreach ( var mip in _mips )
				if ( mip.Storage == MipStorage.Permanent )
					size += Align( mip.Size ) * ArraySize;
			return size;
		}
	}

	/// <summary>
	/// Offset of a permanent mip layer inside the asset's data, relative to <see cref="RPak.Asset.Data"/>. The page
	/// holds the smallest mip first.
	/// </summary>
	public int GetPermanentMipOffset( int level, int layer = 0 )
	{
		if ( level < FirstPermanentMip || level >= MipCount )
			throw new ArgumentOutOfRangeException( nameof( level ), $"mip {level} is not permanent" );
		var offset = 0;
		for ( var i = MipCount - 1; i > level; i-- )
			offset += Align( _mips[i].Size ) * ArraySize;
		return offset + Align( _mips[level].Size ) * layer;
	}

	/// <summary>Reads one layer of one permanent mip, without padding.</summary>
	public byte[] ReadPermanentMip( int level, int layer = 0 )
	{
		var data = new byte[_mips[level].Size];
		ReadPermanentMip( level, layer, data );
		return data;
	}

	/// <summary>As above, filling <paramref name="destination"/> (the mip's size).</summary>
	public void ReadPermanentMip( int level, int layer, Span<byte> destination )
	{
		if ( !IsKnownFormat ) throw new NotSupportedException( $"Unknown texture format {FormatIndex}." );
		var offset = GetPermanentMipOffset( level, layer );
		_pak.Read( Asset.Data with { Offset = Asset.Data.Offset + offset }, destination );
	}

	/// <summary>
	/// Reads all permanent mips largest first. Each mip holds its layers one after another, tightly packed (no
	/// padding): mip N layer 0, mip N layer 1, ..., mip N+1 layer 0, ...
	/// </summary>
	public byte[] ReadPermanentMips()
	{
		if ( !IsKnownFormat ) throw new NotSupportedException( $"Unknown texture format {FormatIndex}." );
		if ( PermanentMipCount == 0 ) return Array.Empty<byte>();

		var raw = _pak.Read( Asset.Data, PermanentDataSize );
		var total = 0;
		for ( var level = FirstPermanentMip; level < MipCount; level++ )
			total += _mips[level].Size * ArraySize;

		var result = new byte[total];
		var dst = 0;
		for ( var level = FirstPermanentMip; level < MipCount; level++ )
		{
			var size = _mips[level].Size;
			for ( var layer = 0; layer < ArraySize; layer++ )
			{
				Buffer.BlockCopy( raw, GetPermanentMipOffset( level, layer ), result, dst, size );
				dst += size;
			}
		}
		return result;
	}

	public override string ToString() =>
		$"txtr {Guid:X16} {Width}x{Height}{(ArraySize > 1 ? $"x{ArraySize}" : "")} {FormatName} mips {OptStreamedMipCount}/{StreamedMipCount}/{PermanentMipCount} (opt/streamed/permanent)";
}
