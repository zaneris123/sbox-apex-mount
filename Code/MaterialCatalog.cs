using System;
using System.Buffers.Binary;
using System.Text;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// What <see cref="MaterialRegistration"/> lists, without any s&amp;box types (so it can be tested offline): each pak's material
/// ("matl") names and texture slots and its textures' ("txtr") format and usage, read straight from the asset headers; the
/// cache format they're kept in between mounts; and the mount paths made from them.
/// <para>
/// Materials are named in the paks ("models/props/x/x_colpass"), so they get <c>materials/&lt;name&gt;.vmat</c>. Texture names
/// are stripped from retail paks, so a texture is named after the first listed material that uses it and the usage byte in
/// its header: <c>textures/&lt;material name without _colpass&gt;_&lt;col|nml|gls|spc|ilm|ao|cav|...&gt;.vtex</c>. Textures no listed
/// material uses keep their GUID: <c>textures/&lt;pak&gt;/&lt;guid&gt;.vtex</c>.
/// </para>
/// </summary>
public static class MaterialCatalog
{
	public sealed record MaterialEntry( ulong Guid, string Name, bool IsUnlitEffect, ulong[] Textures );

	public readonly record struct TextureEntry( ulong Guid, int Format, int Usage, int PermanentMips );

	public sealed record PakEntries( MaterialEntry[] Materials, TextureEntry[] Textures );

	/// <summary>A listed resource: its mount path and where it is.</summary>
	public readonly record struct Listed( string Path, string Pak, ulong Guid );

	/// <summary>
	/// Material folders not listed, as name prefixes. "depth/" holds the depth-only passes (shadow, prepass, VSM and tight
	/// shadow) of every colour material: ~44,000 of the ~78,000, with no textures of their own to show.
	/// </summary>
	public static readonly string[] ExcludeFolders = ["depth/"];

	static readonly uint Matl = RPak.FourCC( "matl" );
	static readonly uint Txtr = RPak.FourCC( "txtr" );

	/// <summary>Whether TextureLoader can upload this Respawn format index (BC1-7, RGBA8, R8).</summary>
	public static bool IsLoadableFormat( int format ) => format is >= 0 and <= 13 or 31 or 32 or 53;

	public static bool IsExcluded( string name )
	{
		if ( string.IsNullOrEmpty( name ) )
			return false;
		foreach ( var folder in ExcludeFolders )
			if ( name.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) )
				return true;
		return false;
	}

	// ---- reading a pak --------------------------------------------------------------------------------------------

	/// <summary>
	/// The materials (not <see cref="ExcludeFolders"/>) and textures of a pak. Only headers, names and texture GUID arrays
	/// are read, grouped by the Oodle block they're in (see <see cref="ForBlocks"/>), the groups through
	/// <paramref name="parallelFor"/> (count, body) when given.
	/// </summary>
	public static PakEntries Read( RPak pak, Action<int, Action<int>> parallelFor )
	{
		var mats = pak.Assets.Where( MaterialAsset.CanRead ).ToArray();
		var texs = pak.Assets.Where( a => a.Type == Txtr && TextureAsset.CanRead( a ) ).ToArray();
		var pageStarts = PageStarts( pak );

		// Headers of both kinds together, as they share pages.
		var matHeaders = new byte[mats.Length][];
		var texHeaders = new byte[texs.Length][];
		ForBlocks( mats.Length + texs.Length, i => i < mats.Length ? mats[i].Header : texs[i - mats.Length].Header, pageStarts, parallelFor, i =>
		{
			try
			{
				if ( i < mats.Length )
					matHeaders[i] = pak.Read( mats[i].Header, MaterialAsset.SupportedHeaderSize );
				else
					texHeaders[i - mats.Length] = pak.Read( texs[i - mats.Length].Header, 0x20 );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException ) { }
		} );

		static RPak.PagePtr Ptr( byte[] h, int o ) => h is null ? new RPak.PagePtr( -1, -1 )
			: new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( h.AsSpan( o + 4 ) ) );

		var names = new string[mats.Length];
		ForBlocks( mats.Length, i => Ptr( matHeaders[i], 0x18 ) is { Index: 0, Offset: 0 } ? new RPak.PagePtr( -1, -1 ) : Ptr( matHeaders[i], 0x18 ),
			pageStarts, parallelFor, i =>
			{
				try
				{
					var name = pak.ReadString( Ptr( matHeaders[i], 0x18 ), 512 );
					names[i] = string.IsNullOrWhiteSpace( name ) ? null : name.Trim().Replace( '\\', '/' );
				}
				catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException ) { }
			} );

		// Texture GUID arrays: count = (ptr 0x68 - ptr 0x60) / 8, as MaterialAsset reads it.
		var slots = new ulong[mats.Length][];
		int SlotCount( int i )
		{
			var (t, s) = (Ptr( matHeaders[i], 0x60 ), Ptr( matHeaders[i], 0x68 ));
			return t.Index == s.Index && t.Index >= 0 && s.Offset > t.Offset ? Math.Min( (s.Offset - t.Offset) / 8, 64 ) : 0;
		}
		ForBlocks( mats.Length, i => matHeaders[i] is null || IsExcluded( names[i] ) || SlotCount( i ) == 0 ? new RPak.PagePtr( -1, -1 ) : Ptr( matHeaders[i], 0x60 ),
			pageStarts, parallelFor, i =>
			{
				try
				{
					var count = SlotCount( i );
					var bytes = pak.Read( Ptr( matHeaders[i], 0x60 ), count * 8 );
					var guids = new ulong[count];
					for ( var k = 0; k < count; k++ )
						guids[k] = BinaryPrimitives.ReadUInt64LittleEndian( bytes.AsSpan( k * 8 ) );
					slots[i] = guids;
				}
				catch ( Exception e ) when ( e is InvalidDataException or IOException or NotSupportedException ) { }
			} );

		var materials = new List<MaterialEntry>( mats.Length );
		for ( var i = 0; i < mats.Length; i++ )
		{
			if ( matHeaders[i] is null || IsExcluded( names[i] ) )
				continue;
			// MaterialAsset.IsUnlitEffect: bits 0x02 and 0x04 of the flags' top byte (header 0x84) clear.
			var flags = BinaryPrimitives.ReadUInt32LittleEndian( matHeaders[i].AsSpan( 0x84 ) );
			materials.Add( new MaterialEntry( mats[i].Guid, names[i], ((flags >> 24) & 0x06) == 0, slots[i] ?? [] ) );
		}

		var textures = new List<TextureEntry>( texs.Length );
		for ( var i = 0; i < texs.Length; i++ )
		{
			var h = texHeaders[i];
			if ( h is null )
				continue;
			textures.Add( new TextureEntry( texs[i].Guid, BinaryPrimitives.ReadUInt16LittleEndian( h.AsSpan( 0x08 ) ), h[0x1D], h[0x18] ) );
		}
		return new PakEntries( materials.ToArray(), textures.ToArray() );
	}

	/// <summary>Each page's absolute position in the decompressed pak: the pages fill it up to <see cref="RPak.DecompressedSize"/>.</summary>
	static long[] PageStarts( RPak pak )
	{
		var starts = new long[pak.PageCount];
		var end = pak.DecompressedSize;
		for ( var i = starts.Length - 1; i >= 0; i-- )
		{
			end -= pak.PageSize( i );
			starts[i] = end;
		}
		return starts;
	}

	/// <summary>Oodle paks decompress in 16 MiB blocks after the 0x80 byte header (see OodleBlockReader).</summary>
	const long BlockSize = 0x1000000;

	/// <summary>
	/// Runs <paramref name="body"/> for every index with a valid pointer, grouped by Oodle block so each block is decoded
	/// about once: the groups in parallel (when <paramref name="parallelFor"/> is given), each group's reads in page order.
	/// </summary>
	static void ForBlocks( int count, Func<int, RPak.PagePtr> pointer, long[] pageStarts, Action<int, Action<int>> parallelFor, Action<int> body )
	{
		var groups = Enumerable.Range( 0, count )
			.Select( i => (Index: i, Pointer: pointer( i )) )
			.Where( x => x.Pointer.IsValid && x.Pointer.Index < pageStarts.Length )
			.Select( x => (x.Index, Position: pageStarts[x.Pointer.Index] + x.Pointer.Offset) )
			.GroupBy( x => (x.Position - RPak.HeaderSize) / BlockSize )
			.Select( g => g.OrderBy( x => x.Position ).Select( x => x.Index ).ToArray() )
			.ToArray();
		if ( parallelFor is null || groups.Length < 2 )
		{
			foreach ( var group in groups )
				foreach ( var i in group )
					body( i );
			return;
		}
		parallelFor( groups.Length, g =>
		{
			foreach ( var i in groups[g] )
				body( i );
		} );
	}

	// ---- mount paths ----------------------------------------------------------------------------------------------

	/// <summary>
	/// The mount paths of the materials and textures of these paks, in order (the first pak with a GUID or path wins).
	/// Textures with a format TextureLoader can't upload are left out; materials whose name is taken by another GUID get
	/// the GUID appended.
	/// </summary>
	public static (List<Listed> Materials, List<Listed> Textures, int Effects, int Unloadable) MakePaths( IEnumerable<(string Pak, PakEntries Entries)> paks )
	{
		var materials = new List<Listed>();
		var textures = new List<Listed>();
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var materialGuids = new HashSet<ulong>();
		var textureInfo = new Dictionary<ulong, (string Pak, TextureEntry Entry)>();
		var effects = 0;
		var ordered = paks.ToArray();

		foreach ( var (pak, entries) in ordered )
			foreach ( var t in entries.Textures )
				textureInfo.TryAdd( t.Guid, (pak, t) );

		var named = new HashSet<ulong>();
		var unloadable = 0;
		foreach ( var (pak, entries) in ordered )
		{
			foreach ( var m in entries.Materials )
			{
				if ( !materialGuids.Add( m.Guid ) )
					continue;
				var key = m.Name is null ? null : Key( m.Name );
				var path = key is null ? $"materials/{m.Guid:x16}.vmat" : $"materials/{key}.vmat";
				if ( !paths.Add( path ) )
				{
					path = $"materials/{key}_{m.Guid:x16}.vmat";
					paths.Add( path );
				}
				materials.Add( new Listed( path, pak, m.Guid ) );
				if ( m.IsUnlitEffect )
					effects++;

				if ( key is null )
					continue;
				var stem = key.EndsWith( "_colpass" ) ? key[..^"_colpass".Length] : key;
				foreach ( var guid in m.Textures )
				{
					if ( guid == 0 || named.Contains( guid ) || !textureInfo.TryGetValue( guid, out var info ) || !IsLoadableFormat( info.Entry.Format ) )
						continue;
					var texturePath = $"textures/{stem}_{UsageSuffix( info.Entry.Usage )}.vtex";
					if ( !paths.Add( texturePath ) )
					{
						texturePath = $"textures/{stem}_{UsageSuffix( info.Entry.Usage )}_{guid:x16}.vtex";
						paths.Add( texturePath );
					}
					named.Add( guid );
					textures.Add( new Listed( texturePath, info.Pak, guid ) );
				}
			}
		}

		// Textures no listed material uses: by GUID, under their pak.
		foreach ( var (guid, (pak, entry)) in textureInfo )
		{
			if ( named.Contains( guid ) )
				continue;
			if ( !IsLoadableFormat( entry.Format ) )
			{
				unloadable++;
				continue;
			}
			textures.Add( new Listed( $"textures/{Path.GetFileNameWithoutExtension( pak ).ToLowerInvariant()}/{guid:x16}.vtex", pak, guid ) );
		}
		return (materials, textures, effects, unloadable);
	}

	/// <summary>A name as a path key: lower case, forward slashes, no leading slash or extension-like ".rpak".</summary>
	static string Key( string name )
	{
		name = name.Trim().Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
		if ( name.EndsWith( ".rpak" ) )
			name = name[..^5];
		if ( name.StartsWith( "material/" ) )
			name = name["material/".Length..];
		return name.Length == 0 ? null : name;
	}

	/// <summary>Respawn's file name suffix for a txtr usage byte (see <see cref="MaterialAsset.RoleFromUsageType"/>).</summary>
	public static string UsageSuffix( int usage ) => MaterialAsset.RoleFromUsageType( usage ) switch
	{
		TextureRole.Albedo => "col",
		TextureRole.Normal => "nml",
		TextureRole.Gloss => "gls",
		TextureRole.Specular => "spc",
		TextureRole.Emissive => "ilm",
		TextureRole.AmbientOcclusion => "ao",
		TextureRole.Cavity => "cav",
		TextureRole.OpacityMultiply => "opa",
		TextureRole.EmissiveMultiply => "ilmmul",
		TextureRole.Detail => "dtl",
		TextureRole.AnisoSpecDir => "aniso",
		TextureRole.TransmittanceTint => "trans",
		TextureRole.ScatterThickness => "sss",
		TextureRole.AlbedoMultiply => "colmul",
		TextureRole.LayerBlend => "blend",
		_ => $"u{usage}",
	};

	// ---- cache ----------------------------------------------------------------------------------------------------

	/// <summary>Changes whenever what <see cref="Read"/> keeps changes, so older caches are read again.</summary>
	public static string CacheVersion => "apex-material-catalog v1 exclude=" + string.Join( ",", ExcludeFolders );

	public static byte[] Serialize( IReadOnlyDictionary<string, (long Size, PakEntries Entries)> paks )
	{
		var w = new Writer();
		w.String( CacheVersion );
		w.I32( paks.Count );
		foreach ( var (pak, (size, entries)) in paks )
		{
			w.String( pak );
			w.I64( size );
			w.I32( entries.Materials.Length );
			foreach ( var m in entries.Materials )
			{
				w.U64( m.Guid );
				w.String( m.Name );
				w.Byte( (byte)(m.IsUnlitEffect ? 1 : 0) );
				w.Byte( (byte)m.Textures.Length );
				foreach ( var t in m.Textures )
					w.U64( t );
			}
			w.I32( entries.Textures.Length );
			foreach ( var t in entries.Textures )
			{
				w.U64( t.Guid );
				w.I32( t.Format | (t.Usage << 16) | (t.PermanentMips << 24) );
			}
		}
		return w.ToArray();
	}

	/// <summary>The cached paks, or an empty dictionary when the data is from another version or damaged.</summary>
	public static Dictionary<string, (long Size, PakEntries Entries)> Deserialize( byte[] data )
	{
		var result = new Dictionary<string, (long, PakEntries)>( StringComparer.OrdinalIgnoreCase );
		if ( data is null || data.Length == 0 )
			return result;
		try
		{
			var r = new Reader( data );
			if ( r.String() != CacheVersion )
				return result;
			var pakCount = r.I32();
			for ( var p = 0; p < pakCount; p++ )
			{
				var pak = r.String();
				var size = r.I64();
				var materials = new MaterialEntry[r.I32()];
				for ( var i = 0; i < materials.Length; i++ )
				{
					var guid = r.U64();
					var name = r.String();
					var effect = r.Byte() != 0;
					var slots = new ulong[r.Byte()];
					for ( var k = 0; k < slots.Length; k++ )
						slots[k] = r.U64();
					materials[i] = new MaterialEntry( guid, name, effect, slots );
				}
				var textures = new TextureEntry[r.I32()];
				for ( var i = 0; i < textures.Length; i++ )
				{
					var guid = r.U64();
					var packed = r.I32();
					textures[i] = new TextureEntry( guid, packed & 0xFFFF, (packed >> 16) & 0xFF, (packed >> 24) & 0xFF );
				}
				result[pak] = (size, new PakEntries( materials, textures ));
			}
		}
		catch ( Exception e ) when ( e is ArgumentException or InvalidDataException )
		{
			result.Clear();
		}
		return result;
	}

	sealed class Writer
	{
		byte[] _buffer = new byte[1 << 20];
		int _length;

		Span<byte> Take( int count )
		{
			if ( _length + count > _buffer.Length )
			{
				var bigger = new byte[Math.Max( _buffer.Length * 2, _length + count )];
				_buffer.AsSpan( 0, _length ).CopyTo( bigger );
				_buffer = bigger;
			}
			var span = _buffer.AsSpan( _length, count );
			_length += count;
			return span;
		}

		public void Byte( byte value ) => Take( 1 )[0] = value;
		public void I32( int value ) => BinaryPrimitives.WriteInt32LittleEndian( Take( 4 ), value );
		public void I64( long value ) => BinaryPrimitives.WriteInt64LittleEndian( Take( 8 ), value );
		public void U64( ulong value ) => BinaryPrimitives.WriteUInt64LittleEndian( Take( 8 ), value );

		/// <summary>Length (-1 for null) then UTF-8 bytes.</summary>
		public void String( string value )
		{
			if ( value is null )
			{
				I32( -1 );
				return;
			}
			var bytes = Encoding.UTF8.GetBytes( value );
			I32( bytes.Length );
			bytes.CopyTo( Take( bytes.Length ) );
		}

		public byte[] ToArray() => _buffer.AsSpan( 0, _length ).ToArray();
	}

	sealed class Reader( byte[] data )
	{
		int _position;

		ReadOnlySpan<byte> Take( int count )
		{
			if ( count < 0 || _position + count > data.Length )
				throw new InvalidDataException( "The material catalog cache is truncated." );
			var span = data.AsSpan( _position, count );
			_position += count;
			return span;
		}

		public byte Byte() => Take( 1 )[0];
		public int I32() => BinaryPrimitives.ReadInt32LittleEndian( Take( 4 ) );
		public long I64() => BinaryPrimitives.ReadInt64LittleEndian( Take( 8 ) );
		public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian( Take( 8 ) );

		public string String()
		{
			var length = I32();
			return length < 0 ? null : Encoding.UTF8.GetString( Take( length ) );
		}
	}
}
