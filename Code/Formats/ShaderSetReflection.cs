using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// Texture binding names of a shader set (shds v15), read from the DXIL reflection (STAT part) of its shaders.
/// <para>
/// shds header: 0x10 u16 texture input count, 0x12 u16 (same in practice), 0x40 vertex shader GUID, 0x48 pixel shader
/// GUID. shdr CPU data starts with a pointer to the shader bytecode and its size; the bytecode is a DXBC container
/// (SFI0, ISG1, OSG1, PSV0, STAT, HASH, DXIL). The DXIL part is stripped, but STAT is a full LLVM bitcode module whose
/// <c>!dx.resources</c> metadata lists every SRV with its name, register space and register.
/// </para>
/// </summary>
public static class ShaderSetReflection
{
	static readonly Dictionary<ulong, Dictionary<int, string>> Cache = new();

	/// <summary>Forgets every shader read, when the mount shuts down.</summary>
	public static void ReleaseCaches()
	{
		lock ( Cache )
			Cache.Clear();
		lock ( Names )
			Names.Clear();
		lock ( Shaders )
			Shaders.Clear();
	}

	/// <summary>Texture register (space 0) to binding name for both shaders of a set, or null.</summary>
	public static Dictionary<int, string> GetTextureSlotNames( ulong shaderSetGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		lock ( Cache )
		{
			if ( Cache.TryGetValue( shaderSetGuid, out var cached ) )
				return cached;
		}

		Dictionary<int, string> result = null;
		try
		{
			var set = lookup( shaderSetGuid );
			if ( set is { } s && s.Asset.TypeName == "shds" && s.Asset.HeaderSize >= 0x50 )
			{
				var h = s.Pak.Read( s.Asset.Header, s.Asset.HeaderSize );
				foreach ( var offset in new[] { 0x48, 0x40 } )
				{
					var names = ReadTextureNames( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( offset ) ), lookup );
					if ( names == null )
						continue;
					result ??= new Dictionary<int, string>();
					foreach ( var (slot, name) in names )
						result.TryAdd( slot, name );
				}
			}
		}
		catch ( InvalidDataException )
		{
			result = null;
		}

		// Nothing found may only mean that its pak isn't open yet, so that isn't remembered.
		if ( result is not null )
			lock ( Cache )
				Cache[shaderSetGuid] = result;
		return result;
	}

	/// <summary>
	/// Where the constants of a set's materials are in their constant buffer, which is this large: name to byte offset. Null when
	/// that can't be read.
	/// </summary>
	public static Dictionary<string, int> GetConstantOffsets( ulong shaderSetGuid, int size, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( lookup( shaderSetGuid ) is not { } s || s.Asset.TypeName != "shds" || s.Asset.HeaderSize < 0x50 )
			return null;
		var h = s.Pak.Read( s.Asset.Header, 0x50 );
		foreach ( var offset in new[] { 0x48, 0x40 } )
			if ( ReadShaderBytecode( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( offset ) ), lookup ) is { } bytecode
				&& DxilShader.ReadConstantOffsets( bytecode, size ) is { } constants )
				return constants;
		return null;
	}

	/// <summary>A shdr asset's bytecode (a DXBC container), or null if it can't be found or read.</summary>
	public static byte[] ReadShaderBytecode( ulong shaderGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( shaderGuid == 0 || lookup( shaderGuid ) is not { } r || r.Asset.TypeName != "shdr" || !r.Asset.Data.IsValid )
			return null;
		var pak = r.Pak;
		if ( r.Asset.Data.Index >= pak.PageCount || r.Asset.Data.Offset + 12 > pak.PageSize( r.Asset.Data.Index ) )
			return null;
		var d = pak.Read( r.Asset.Data, 12 );
		var code = new RPak.PagePtr( BinaryPrimitives.ReadInt32LittleEndian( d ), BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( 4 ) ) );
		var size = BinaryPrimitives.ReadInt32LittleEndian( d.AsSpan( 8 ) );
		if ( !code.IsValid || code.Index >= pak.PageCount || size < 32 || code.Offset + (long)size > pak.PageSize( code.Index ) )
			return null;
		return pak.Read( code, size );
	}

	/// <summary>
	/// Reads the shaders of these sets ahead, each once, those near each other in their pak together. What can't be read is
	/// left for whoever needs it.
	/// </summary>
	public static void ReadAhead( IEnumerable<ulong> shaderSets, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup, Action<int, Action<int>> parallelFor )
	{
		var shaders = new HashSet<ulong>();
		foreach ( var guid in shaderSets )
		{
			try
			{
				if ( lookup( guid ) is not { } set || set.Asset.TypeName != "shds" || set.Asset.HeaderSize < 0x50 )
					continue;
				var h = set.Pak.Read( set.Asset.Header, 0x50 );
				shaders.Add( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x40 ) ) );
				shaders.Add( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x48 ) ) );
			}
			catch ( Exception e ) when ( IsUnreadable( e ) ) { }
		}
		var ordered = shaders.Select( g => (Guid: g, Found: lookup( g )) ).Where( s => s.Found is not null )
			.Select( s => (s.Guid, s.Found.Value.Pak, s.Found.Value.Asset.Data) )
			.OrderBy( s => s.Pak.Name, StringComparer.Ordinal ).ThenBy( s => s.Pak.BlockOf( s.Data ) ).ThenBy( s => s.Data.Index ).ThenBy( s => s.Data.Offset )
			.Select( s => s.Guid ).ToArray();
		parallelFor( ordered.Length, i =>
		{
			try
			{
				if ( ReadShaderBytecode( ordered[i], lookup ) is not { } bytecode )
					return;
				Keep( Names, ordered[i], DxilShader.ReadTextureNames( bytecode ) );
				Keep( Shaders, ordered[i], DxilShader.Read( bytecode ) );
			}
			catch ( Exception e ) when ( IsUnreadable( e ) ) { }
		} );
	}

	static bool IsUnreadable( Exception e ) => e is IOException or InvalidDataException or NotSupportedException;

	static void Keep<T>( Dictionary<ulong, T> cache, ulong guid, T value )
	{
		lock ( cache )
			cache[guid] = value;
	}

	/// <summary>The texture names of single shaders that were read ahead; null for one that has none.</summary>
	static readonly Dictionary<ulong, Dictionary<int, string>> Names = new();

	static Dictionary<int, string> ReadTextureNames( ulong shader, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		lock ( Names )
			if ( Names.TryGetValue( shader, out var names ) )
				return names;
		return ReadShaderBytecode( shader, lookup ) is { } bytecode ? DxilShader.ReadTextureNames( bytecode ) : null;
	}

	static readonly Dictionary<ulong, DxilShader> Shaders = new();

	/// <summary>
	/// A shader set's vertex and pixel shader read for their code (<see cref="DxilShader"/>); either is null when it can't
	/// be found or read. Cached per shader once found.
	/// </summary>
	public static (DxilShader Vertex, DxilShader Pixel) GetShaders( ulong shaderSetGuid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		if ( lookup( shaderSetGuid ) is not { } s || s.Asset.TypeName != "shds" || s.Asset.HeaderSize < 0x50 )
			return (null, null);
		var h = s.Pak.Read( s.Asset.Header, 0x50 );
		return (GetShader( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x40 ) ), lookup ),
			GetShader( BinaryPrimitives.ReadUInt64LittleEndian( h.AsSpan( 0x48 ) ), lookup ));
	}

	static DxilShader GetShader( ulong guid, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		lock ( Shaders )
		{
			if ( Shaders.TryGetValue( guid, out var cached ) )
				return cached;
		}
		// A shader that isn't found yet (its pak not opened) isn't cached, so it's found once its pak is.
		var bytecode = ReadShaderBytecode( guid, lookup );
		if ( bytecode == null )
			return null;
		var shader = DxilShader.Read( bytecode );
		lock ( Shaders )
			Shaders[guid] = shader;
		return shader;
	}

	/// <summary>Finds a part of a DXBC container and returns its payload, or null.</summary>
	public static byte[] FindDxbcPart( byte[] container, string fourCC )
	{
		var start = container.AsSpan().IndexOf( "DXBC"u8 );
		if ( start < 0 || start + 32 > container.Length )
			return null;
		var count = BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( start + 28 ) );
		for ( var i = 0; i < count && start + 32 + i * 4 + 4 <= container.Length; i++ )
		{
			var at = start + BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( start + 32 + i * 4 ) );
			if ( at < 0 || at + 8 > container.Length )
				return null;
			var length = BinaryPrimitives.ReadInt32LittleEndian( container.AsSpan( at + 4 ) );
			if ( Encoding.ASCII.GetString( container, at, 4 ) == fourCC && at + 8 + (long)length <= container.Length )
				return container.AsSpan( at + 8, length ).ToArray();
		}
		return null;
	}
}
