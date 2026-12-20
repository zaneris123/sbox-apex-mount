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
/// <param name="ModelIndex">Index into <see cref="MapEntities.ModelNames"/>.</param>
/// <param name="ModelName">The model path, like <c>mdl/levels_terrain/mp_lobby/x.rmdl</c>.</param>
/// <param name="ModelGuid">The GUID of the model's <c>mdl_</c> asset (<see cref="MapEntities.GuidFromPath"/> of the name).</param>
/// <param name="Solid">Source solid type (6 = VPhysics, 0 = not solid).</param>
/// <param name="Flags">Static prop flags byte.</param>
/// <param name="Skin">Model skin index.</param>
/// <param name="CubemapIndex">Index of the cubemap (env_cubemap order) the prop uses.</param>
/// <param name="FadeScale">Forced fade scale; -1 for the default.</param>
/// <param name="LightingOrigin">Point used for lighting the prop.</param>
/// <param name="Raw">The whole 64 byte record, for fields not decoded yet.</param>
public sealed record StaticProp(
	Vector3 Origin, Vector3 Angles, float Scale, int ModelIndex, string ModelName, ulong ModelGuid,
	byte Solid, byte Flags, ushort Skin, ushort CubemapIndex, float FadeScale, Vector3 LightingOrigin, byte[] Raw );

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
/// The rmap asset in <c>&lt;map&gt;.rpak</c> does not hold or reference any of this, so <see cref="FromMap"/> finds the
/// companion paks by name.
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
/// u32 diffuse modulation or collision flags, 4 unknown bytes; then a trailing u32 (0).
/// </para>
/// </summary>
public sealed class MapEntities
{
	/// <summary>All entities: the BSP entity lump first (worldspawn first), then the .ent files.</summary>
	public List<IReadOnlyDictionary<string, string>> Entities { get; } = new();

	/// <summary>Where each entity in <see cref="Entities"/> came from ("bsp", "env", "fx", "script", "snd", "spawn").</summary>
	public List<string> EntitySources { get; } = new();

	public List<string> ModelNames { get; } = new();
	public List<StaticProp> StaticProps { get; } = new();
	public int StaticPropVersion { get; private set; }

	public MapEntities() { }

	/// <summary>
	/// Parses raw files: any number of entity texts (BSP lump 0 or <c>.ent</c> files) and an optional game lump (BSP lump 0x23).
	/// </summary>
	public MapEntities( IEnumerable<(string Source, byte[] Text)> entityTexts, byte[] gameLump )
	{
		foreach ( var (source, text) in entityTexts )
			AddEntities( text, source );
		if ( gameLump != null )
			ReadGameLump( gameLump );
	}

	/// <summary>Parses one entity text (lump 0 or a .ent file) and a game lump.</summary>
	public MapEntities( byte[] entityText, byte[] gameLump ) : this( new[] { ("bsp", entityText) }, gameLump ) { }

	// ------------------------------------------------------------------ entities

	/// <summary>Adds the entities of a KeyValues text (an optional <c>ENTITIES0x</c> header line, then <c>{ "k" "v" ... }</c> blocks).</summary>
	public void AddEntities( byte[] text, string source )
	{
		if ( text == null ) return;
		foreach ( var e in ParseEntities( text ) )
		{
			Entities.Add( e );
			EntitySources.Add( source );
		}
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

	/// <summary>Parses a Source "x y z" vector (origin, angles) from an entity key; null if missing or malformed.</summary>
	public static Vector3? ParseVector( IReadOnlyDictionary<string, string> entity, string key )
	{
		if ( !entity.TryGetValue( key, out var v ) ) return null;
		var p = v.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		if ( p.Length < 3 ) return null;
		var ci = System.Globalization.CultureInfo.InvariantCulture;
		if ( float.TryParse( p[0], System.Globalization.NumberStyles.Float, ci, out var x )
			&& float.TryParse( p[1], System.Globalization.NumberStyles.Float, ci, out var y )
			&& float.TryParse( p[2], System.Globalization.NumberStyles.Float, ci, out var z ) )
			return new Vector3( x, y, z );
		return null;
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
		StaticPropVersion = version;
		var nameCount = BinaryPrimitives.ReadInt32LittleEndian( d );
		var p = 4;
		for ( var i = 0; i < nameCount; i++, p += 128 )
		{
			var name = d.Slice( p, 128 );
			var z = name.IndexOf( (byte)0 );
			ModelNames.Add( Encoding.ASCII.GetString( z < 0 ? name : name[..z] ) );
		}
		var guids = ModelNames.Select( GuidFromPath ).ToArray();

		var propCount = BinaryPrimitives.ReadInt32LittleEndian( d[p..] );
		p += 12;
		const int Stride = 64;
		if ( propCount < 0 || p + (long)propCount * Stride > d.Length )
			throw new InvalidDataException( $"sprp v{version}: {propCount} props do not fit in {d.Length - p} bytes." );

		for ( var i = 0; i < propCount; i++, p += Stride )
		{
			var r = d.Slice( p, Stride ).ToArray();
			float F( int o ) => BinaryPrimitives.ReadSingleLittleEndian( r.AsSpan( o ) );
			var model = BinaryPrimitives.ReadUInt16LittleEndian( r.AsSpan( 28 ) );
			StaticProps.Add( new StaticProp(
				new Vector3( F( 0 ), F( 4 ), F( 8 ) ),
				new Vector3( F( 12 ), F( 16 ), F( 20 ) ),
				F( 24 ),
				model,
				model < ModelNames.Count ? ModelNames[model] : null,
				model < guids.Length ? guids[model] : 0,
				r[30], r[31],
				BinaryPrimitives.ReadUInt16LittleEndian( r.AsSpan( 32 ) ),
				BinaryPrimitives.ReadUInt16LittleEndian( r.AsSpan( 34 ) ),
				F( 36 ),
				new Vector3( F( 40 ), F( 44 ), F( 48 ) ),
				r ) );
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
		var memory = OodleDecoder.Decompress( raw, 0, 0, raw.Length, f.Size );
		if ( memory.Length == f.Size ) return memory;
		var result = new byte[f.Size];
		Array.Copy( memory, result, f.Size );
		return result;
	}

	// ------------------------------------------------------------------ loading a map

	/// <summary>The entity files that come with a map, in load order.</summary>
	public static readonly string[] EntFileSuffixes = { "env", "fx", "script", "snd", "spawn" };

	/// <summary>
	/// Loads a map's entities and static props.
	/// </summary>
	/// <param name="mapPak">The map pak (<c>mp_rr_x.rpak</c>); its name gives the map name.</param>
	/// <param name="rmap">The pak's rmap asset (only used to check that this is a map pak; may be default).</param>
	/// <param name="paks">Opens another pak by file name, e.g. <c>mp_lobby_client_temp.rpak</c>; may return null.</param>
	/// <param name="starPaks">Opens a starpak by its stored path, e.g. <c>paks/Win64/pc_all.starpak</c>; may return null.</param>
	public static MapEntities FromMap( RPak mapPak, RPak.Asset rmap, Func<string, RPak> paks, Func<string, StarPak> starPaks )
	{
		var map = System.IO.Path.GetFileNameWithoutExtension( mapPak.Name );
		var files = new Dictionary<string, WrapFile>( StringComparer.OrdinalIgnoreCase );
		foreach ( var pak in new[] { mapPak, paks?.Invoke( map + "_client_perm.rpak" ), paks?.Invoke( map + "_client_temp.rpak" ) } )
			if ( pak != null )
				foreach ( var f in ListWrapFiles( pak ) )
					if ( f.Path != null ) files.TryAdd( f.Path, f );
		return FromWrapFiles( map, files, starPaks );
	}

	/// <summary>Builds a map's entities and props from its wrapped files (keyed by path with forward slashes).</summary>
	public static MapEntities FromWrapFiles( string map, IReadOnlyDictionary<string, WrapFile> files, Func<string, StarPak> starPaks )
	{
		byte[] Get( string path ) => files.TryGetValue( path, out var f ) ? ReadWrapFile( f, starPaks ) : null;
		string Lump( int id ) => $"r2/maps/{map}.bsp.{id:X4}.bsp_lump.client";

		var result = new MapEntities();
		result.AddEntities( Get( Lump( 0 ) ), "bsp" );
		foreach ( var suffix in EntFileSuffixes )
			result.AddEntities( Get( $"r2/maps/{map}_{suffix}.ent" ), suffix );
		var gameLump = Get( Lump( 0x23 ) );
		if ( gameLump != null )
			result.ReadGameLump( gameLump );
		return result;
	}
}
