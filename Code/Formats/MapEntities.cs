using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using ApexMount.Oodle;

namespace ApexMount.Formats;

/// <summary>
/// One static prop instance from the <c>sprp</c> game lump.
/// <para>
/// <see cref="Origin"/> is in Source units with Z up. <see cref="Angles"/> is a Source QAngle in degrees:
/// X = pitch (rotation about +Y, positive looks down), Y = yaw (rotation about +Z), Z = roll (rotation about +X),
/// applied in the order yaw, then pitch, then roll (the usual <c>AngleMatrix</c> convention).
/// </para>
/// </summary>
/// <param name="ModelName">The model path, like <c>mdl/levels_terrain/mp_lobby/x.rmdl</c>.</param>
/// <param name="ModelGuid">The GUID of the model's <c>mdl_</c> asset (<see cref="MapEntities.GuidFromPath"/> of the name).</param>
/// <param name="Solid">Source solid type (6 = VPhysics, 0 = not solid).</param>
/// <param name="Skin">Model skin index.</param>
public readonly record struct StaticProp( Vector3 Origin, Vector3 Angles, float Scale, string ModelName, ulong ModelGuid, byte Solid, ushort Skin );

/// <summary>
/// Entities and static props of an Apex Legends map.
/// <para>
/// Current builds do not ship BSP files; the BSP is stored as <c>wrap</c> assets (wrapped files) in the map's
/// <c>&lt;map&gt;_client_perm.rpak</c> and <c>&lt;map&gt;_client_temp.rpak</c>:
/// <list type="bullet">
/// <item><c>r2\maps\&lt;map&gt;.bsp</c> (rBSP header and lump table, version 52, 128 lumps) in client_perm.</item>
/// <item><c>r2\maps\&lt;map&gt;.bsp.XXXX.bsp_lump.client</c>, one per lump (XXXX = lump index in hex). Lump 0x0000
/// (entity KeyValues text) and lump 0x0023 (game lump, holding <c>sprp</c>) are in client_temp, streamed from its
/// starpaks.</item>
/// <item><c>r2\maps\&lt;map&gt;_{env,fx,script,snd,spawn}.ent</c> (<c>ENTITIES02</c> KeyValues text) in client_temp.</item>
/// </list>
/// The rmap asset in <c>&lt;map&gt;.rpak</c> does not hold or reference any of this, so <see cref="MapAsset"/> finds
/// the companion paks by name.
/// </para>
/// <para>
/// <c>wrap</c> header (0x28 bytes): name pointer, data pointer, u32 low GUID bits, u32 compressed size (0 = stored),
/// u32 decompressed size, u16 name length (without the ".client" suffix), u16 flags (3), u16 directory length,
/// u16 storage flags (0x10 = streamed from the asset's starpak, 0x01 = compressed), u16 alignment. Compressed data is
/// an Oodle stream.
/// </para>
/// <para>
/// <c>sprp</c> version 54 (game lump entry: fourcc, u16 flags, u16 version, i32 file offset, i32 length):
/// u32 name count, names (128 byte, zero padded); u32 prop count, u32 (same as prop count), u32 (unknown);
/// props (64 bytes each): float3 origin, float3 angles (pitch yaw roll), float scale, u16 model index, u8 solid,
/// u8 flags, u16 skin, u16 cubemap index, float fade scale, float3 lighting origin, 4 x i8 cpu/gpu min/max levels,
/// u32 baked wind, 4 unknown bytes (0 on nearly all); then a trailing u32 (0).
/// </para>
/// <para>
/// The baked wind moves plants and says nothing of their colour. It is the <c>wind_volume</c> around the prop: windDir,
/// normalized, as its largest axis (bits 14-15, bit 13 when negative) and the other two, the later axis first, as 6 bits each
/// (v * sqrt(2) * 31.5 + 32, from bit 0), windSpeed * 2.55 (bits 16-23), and probably 32 over windGustScale
/// (bits 24-31). 0x820 is no wind. On five maps 72 to 98 % of the props with wind have exactly a volume's direction and speed; the
/// rest are where volumes fade into each other. The instance's diffuseModulation is no tint of a prop either: lit shaders read
/// only its alpha, to fade it out.
/// </para>
/// </summary>
public sealed class MapEntities
{
	/// <summary>All entities: the BSP entity lump first (worldspawn first), then the .ent files.</summary>
	public List<IReadOnlyDictionary<string, string>> Entities { get; } = new();

	public List<string> ModelNames { get; } = new();
	public List<StaticProp> StaticProps { get; } = new();

	// ------------------------------------------------------------------ entities

	/// <summary>Adds the entities of a KeyValues text (an optional <c>ENTITIES0x</c> header line, then <c>{ "k" "v" ... }</c> blocks).</summary>
	public void AddEntities( byte[] text )
	{
		if ( text == null ) return;
		Entities.AddRange( ParseEntities( text ) );
	}

	public static List<IReadOnlyDictionary<string, string>> ParseEntities( byte[] data )
	{
		var list = new List<IReadOnlyDictionary<string, string>>();
		var n = Array.IndexOf( data, (byte)0 );
		var s = Encoding.UTF8.GetString( data, 0, n < 0 ? data.Length : n );
		var i = 0;
		Dictionary<string, string> current = null;
		string key = null;
		while ( i < s.Length )
		{
			var c = s[i];
			if ( c == '{' ) { current = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase ); key = null; i++; }
			else if ( c == '}' ) { if ( current != null ) list.Add( current ); current = null; i++; }
			else if ( c == '"' )
			{
				var end = s.IndexOf( '"', i + 1 );
				if ( end < 0 ) break;
				var token = s.Substring( i + 1, end - i - 1 );
				i = end + 1;
				if ( current == null ) continue;
				if ( key == null ) key = token;
				else { current.TryAdd( key, token ); key = null; }
			}
			else if ( c == '/' && i + 1 < s.Length && s[i + 1] == '/' ) { var nl = s.IndexOf( '\n', i ); i = nl < 0 ? s.Length : nl + 1; }
			else if ( current == null && !char.IsWhiteSpace( c ) ) { var nl = s.IndexOf( '\n', i ); i = nl < 0 ? s.Length : nl + 1; } // header line
			else i++;
		}
		return list;
	}

	// ------------------------------------------------------------------ static props

	/// <summary>Reads a game lump (BSP lump 0x23) and its <c>sprp</c> entry. Entry offsets are file absolute, so the
	/// entries are assumed to follow the directory back to back.</summary>
	public void ReadGameLump( byte[] lump )
	{
		var count = BinaryPrimitives.ReadInt32LittleEndian( lump );
		var pos = 4 + count * 16;
		for ( var i = 0; i < count; i++ )
		{
			var e = lump.AsSpan( 4 + i * 16 );
			var id = BinaryPrimitives.ReadUInt32LittleEndian( e );
			var version = BinaryPrimitives.ReadUInt16LittleEndian( e[6..] );
			var length = BinaryPrimitives.ReadInt32LittleEndian( e[12..] );
			if ( id == 0x73707270 ) // 'sprp'
				ReadStaticProps( lump.AsSpan( pos, Math.Min( length, lump.Length - pos ) ), version );
			pos += length;
		}
	}

	public void ReadStaticProps( ReadOnlySpan<byte> d, int version )
	{
		var nameCount = BinaryPrimitives.ReadInt32LittleEndian( d );
		var p = 4;
		for ( var i = 0; i < nameCount; i++, p += 128 )
		{
			var name = d.Slice( p, 128 );
			var z = name.IndexOf( (byte)0 );
			ModelNames.Add( Encoding.ASCII.GetString( z < 0 ? name : name[..z] ) );
		}
		var guids = ModelNames.Select( GuidFromPath ).ToArray();
		static Vector3 Vector( ReadOnlySpan<byte> b ) => new( BinaryPrimitives.ReadSingleLittleEndian( b ),
			BinaryPrimitives.ReadSingleLittleEndian( b[4..] ), BinaryPrimitives.ReadSingleLittleEndian( b[8..] ) );

		var propCount = BinaryPrimitives.ReadInt32LittleEndian( d[p..] );
		p += 12;
		const int Stride = 64;
		if ( propCount < 0 || p + (long)propCount * Stride > d.Length )
			throw new InvalidDataException( $"sprp v{version}: {propCount} props do not fit in {d.Length - p} bytes." );

		for ( var i = 0; i < propCount; i++, p += Stride )
		{
			var r = d.Slice( p, Stride );
			var model = BinaryPrimitives.ReadUInt16LittleEndian( r[28..] );
			StaticProps.Add( new StaticProp( Vector( r ), Vector( r[12..] ), BinaryPrimitives.ReadSingleLittleEndian( r[24..] ),
				model < ModelNames.Count ? ModelNames[model] : null, model < guids.Length ? guids[model] : 0,
				r[30], BinaryPrimitives.ReadUInt16LittleEndian( r[32..] ) ) );
		}
	}

	// ------------------------------------------------------------------ GUIDs

	/// <summary>
	/// Respawn's asset GUID of a path (the hash RTech uses for asset names). Case and slash direction are ignored, so
	/// <c>GuidFromPath("mdl/foo/bar.rmdl")</c> is the GUID of that <c>mdl_</c> asset.
	/// </summary>
	public static ulong GuidFromPath( string path )
	{
		if ( path == null ) return 0;
		var bytes = Encoding.ASCII.GetBytes( path );
		var buf = new byte[(bytes.Length + 4) & ~3]; // room for the terminator, whole words
		Array.Copy( bytes, buf, bytes.Length );
		uint Word( int i ) => BinaryPrimitives.ReadUInt32LittleEndian( buf.AsSpan( i ) );
		// Maps '\\' to '/' and folds case, four characters at a time.
		static uint Fold( uint w ) => (w - 45 * ((~(w ^ 0x5C5C5C5Cu) >> 7) & (((w ^ 0x5C5C5C5Cu) - 0x01010101u) >> 7) & 0x01010101u)) & 0xDFDFDFDFu;
		static uint ZeroBytes( uint w ) => ~w & (w - 0x01010101u) & 0x80808080u;

		ulong hash = 0;
		var length = 0;
		var w = Word( 0 );
		var folded = Fold( w );
		var zero = ZeroBytes( w );
		while ( zero == 0 )
		{
			var x = ((0xFB8C4D96501UL * folded) >> 24) + 0x633D5F1UL * hash;
			hash = (x >> 61) ^ x;
			length += 4;
			w = Word( length );
			zero = ZeroBytes( w );
			folded = Fold( w );
		}
		var mask = (zero & (uint)-(int)zero) - 1;
		var bit = mask == 0 ? -1 : 31 - BitOperations.LeadingZeroCount( mask );
		return 0x633D5F1UL * hash + ((0xFB8C4D96501UL * (folded & mask)) >> 24)
			- 0xAE502812AA7333UL * (uint)(length + bit / 8);
	}

	// ------------------------------------------------------------------ wrap assets

	/// <summary>A wrapped file in an rpak.</summary>
	public readonly record struct WrapFile( string Path, RPak Pak, RPak.Asset Asset, RPak.PagePtr Data, int CompressedSize, int Size );

	/// <summary>Lists the <c>wrap</c> assets (wrapped files) of a pak.</summary>
	public static IEnumerable<WrapFile> ListWrapFiles( RPak pak )
	{
		var type = RPak.FourCC( "wrap" );
		foreach ( var a in pak.Assets )
		{
			if ( a.Type != type || a.HeaderSize < 0x1C ) continue;
			var h = pak.Read( a.Header, 0x1C );
			var name = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( h ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 4 ) ) );
			var data = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 8 ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 12 ) ) );
			yield return new WrapFile( pak.ReadString( name )?.Replace( '\\', '/' ), pak, a, data,
				BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x14 ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( 0x18 ) ) );
		}
	}

	/// <summary>Reads a wrapped file's contents from its pak pages or its (optional) starpak.</summary>
	/// <param name="starPaks">Opens a starpak by the path stored in the pak, e.g. <c>paks/Win64/pc_all.starpak</c>.</param>
	public static byte[] ReadWrapFile( WrapFile f, Func<string, StarPak> starPaks )
	{
		var a = f.Asset;
		if ( a.StarpakOffset != -1 || a.OptStarpakOffset != -1 )
		{
			var opt = a.StarpakOffset == -1;
			var path = opt ? f.Pak.OptStarPaks[a.OptStarpakIndex] : f.Pak.StarPaks[a.StarpakIndex];
			var sp = starPaks?.Invoke( path ) ?? throw new FileNotFoundException( $"Starpak {path} is not available.", path );
			var offset = StarPak.DataOffset( opt ? a.OptStarpakOffset : a.StarpakOffset );
			return sp.ReadSegment( offset, f.Size, -1, out _ );
		}
		if ( !f.Data.IsValid )
			throw new InvalidDataException( $"{f.Path}: wrap asset has no data." );
		if ( f.CompressedSize == 0 )
			return f.Pak.Read( f.Data, f.Size );
		var raw = f.Pak.Read( f.Data, f.CompressedSize );
		var result = new byte[f.Size];
		OodleDecoder.Decompress( ( position, destination ) => raw.AsSpan( (int)position, destination.Length ).CopyTo( destination ), 0, raw.Length, result );
		return result;
	}

	// ------------------------------------------------------------------ loading a map

	/// <summary>The entity files that come with a map, in load order.</summary>
	public static readonly string[] EntFileSuffixes = { "env", "fx", "script", "snd", "spawn" };

	/// <summary>Builds a map's entities and props from its wrapped files (keyed by path with forward slashes).</summary>
	public static MapEntities FromWrapFiles( string map, IReadOnlyDictionary<string, WrapFile> files, Func<string, StarPak> starPaks )
	{
		byte[] Get( string path ) => files.TryGetValue( path, out var f ) ? ReadWrapFile( f, starPaks ) : null;
		string Lump( int id ) => $"r2/maps/{map}.bsp.{id:X4}.bsp_lump.client";

		var result = new MapEntities();
		result.AddEntities( Get( Lump( 0 ) ) );
		foreach ( var suffix in EntFileSuffixes )
			result.AddEntities( Get( $"r2/maps/{map}_{suffix}.ent" ) );
		var gameLump = Get( Lump( 0x23 ) );
		if ( gameLump != null )
			result.ReadGameLump( gameLump );
		return result;
	}
}
