using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ApexMount.Formats;

/// <summary>
/// Finds the names of interface images, which their assets don't have. An image's GUID is the hash of
/// <c>ui_image/&lt;name&gt;.rpak</c>, so a name is known to be right when something in the game's paks says it: settings, data tables,
/// interface layouts and scripts name the images they show.
/// </summary>
internal static class UiImageNames
{
	const string Folder = "ui_image/", Extension = ".rpak", ScriptFolder = "r2/scripts/";
	const int MinLength = 5, MaxLength = 200;

	static readonly uint Wrap = RPak.FourCC( "wrap" );
	/// <summary>Settings, data tables and interface layouts: assets whose headers point at pages with text.</summary>
	static readonly uint[] TextTypes = [RPak.FourCC( "stgs" ), RPak.FourCC( "dtbl" ), RPak.FourCC( "ui\0\0" )];

	/// <summary>The GUID of an image by its name, such as "rui/menu/store/coin".</summary>
	public static ulong GuidFromName( string name ) => MapEntities.GuidFromPath( Folder + name + Extension );

	/// <summary>Whether a pak has assets that may name images.</summary>
	public static bool MayHaveNames( RPak pak ) => pak.Assets.Any( a => a.Type == Wrap || TextTypes.Contains( a.Type ) );

	/// <summary>The names, in lower case, that a pak has for any of these images.</summary>
	/// <param name="parallel">Runs a loop's body for each number below a count.</param>
	public static Dictionary<ulong, string> Find( RPak pak, HashSet<ulong> images, Action<int, Action<int>> parallel )
	{
		var pages = FindPages( pak );
		var scripts = pak.Assets.Any( a => a.Type == Wrap )
			? MapEntities.ListWrapFiles( pak ).Where( f => f.Path?.StartsWith( ScriptFolder, StringComparison.OrdinalIgnoreCase ) == true && f.Data.IsValid ).ToArray() : [];
		var found = new List<(ulong Guid, string Name)>[pages.Length + scripts.Length];
		pak.ForEachByBlock( found.Length, i => i < pages.Length ? pages[i] : scripts[i - pages.Length].Data, parallel, i =>
		{
			try
			{
				found[i] = FindIn( i < pages.Length ? pak.Read( pages[i], pak.PageSize( pages[i].Index ) ) : MapEntities.ReadWrapFile( scripts[i - pages.Length], null ), images );
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or NotSupportedException ) { }
		} );
		var names = new Dictionary<ulong, string>();
		foreach ( var (guid, name) in found.Where( f => f is not null ).SelectMany( f => f ) )
			names.TryAdd( guid, name );
		return names;
	}

	/// <summary>The pages that the headers of assets with text point at.</summary>
	static RPak.PagePtr[] FindPages( RPak pak )
	{
		var pages = new SortedSet<int>();
		foreach ( var asset in pak.Assets.Where( a => TextTypes.Contains( a.Type ) && a.Header.IsValid ) )
		{
			var header = pak.Read( asset.Header, asset.HeaderSize );
			for ( var at = 0; at + 8 <= header.Length; at += 8 )
			{
				// Not all of it is pointers, but a page too many does no harm.
				int page = BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( at ) ), offset = BinaryPrimitives.ReadInt32LittleEndian( header.AsSpan( at + 4 ) );
				if ( page > 0 && page < pak.PageCount && offset >= 0 && offset < pak.PageSize( page ) )
					pages.Add( page );
			}
		}
		return pages.Select( p => new RPak.PagePtr( p, 0 ) ).ToArray();
	}

	/// <summary>Tries everything in a piece of data that looks like a path.</summary>
	static List<(ulong, string)> FindIn( byte[] data, HashSet<ulong> images )
	{
		var found = new List<(ulong, string)>();
		int start = 0;
		var hasFolder = false;
		for ( var at = 0; at <= data.Length; at++ )
		{
			var c = at < data.Length ? (char)data[at] : '\0';
			if ( char.IsAsciiLetterOrDigit( c ) || c is '_' or '-' or '.' or '/' or '\\' )
			{
				hasFolder |= c is '/' or '\\';
				continue;
			}
			if ( hasFolder && at - start is >= MinLength and <= MaxLength )
			{
				var name = Encoding.ASCII.GetString( data, start, at - start ).Replace( '\\', '/' ).ToLowerInvariant();
				if ( name.StartsWith( Folder, StringComparison.Ordinal ) )
					name = name[Folder.Length..];
				if ( name.EndsWith( Extension, StringComparison.Ordinal ) )
					name = name[..^Extension.Length];
				var guid = GuidFromName( name );
				if ( images.Contains( guid ) )
					found.Add( (guid, name) );
			}
			start = at + 1;
			hasFolder = false;
		}
		return found;
	}
}
