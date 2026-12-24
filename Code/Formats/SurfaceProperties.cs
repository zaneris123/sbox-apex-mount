using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ApexMount.Formats;

/// <summary>What something can be made of: one of the game's surfaces.</summary>
/// <param name="Id">Its number, which collision data refers to it by.</param>
/// <param name="Name">Lower case, like "metalgrate".</param>
/// <param name="Base">The surface it's a kind of, or null.</param>
/// <param name="GameMaterial">The character the game's impact tables know it by, or null.</param>
public sealed record SurfaceProperty( int Id, string Name, string Base, string GameMaterial );

/// <summary>
/// The game's list of surfaces, <c>scripts/surfaceproperties.rson</c>: a parsed text file, an "rson" asset in common_early.rpak.
/// <para>An object is an i32 type (8), an i32 count and a pointer to its first field. A field is 0x28 bytes: name pointer, i32
/// type, i32 count, 8 bytes of value (a pointer for strings, objects and arrays), then a pointer to the next field, null in the last.
/// The file is an object with an object for each surface.</para>
/// </summary>
public static class SurfaceProperties
{
	public const string PakName = "common_early.rpak";

	const string AssetPath = "scripts/surfaceproperties.rson";
	const int FieldSize = 0x28, ObjectType = 8, StringType = 2, IntegerType = 0x20, MostFields = 4096;

	/// <summary>The surfaces by number; null where there's no such number. Empty when the pak doesn't have the list.</summary>
	public static SurfaceProperty[] Read( RPak pak )
	{
		var guid = MapEntities.GuidFromPath( AssetPath );
		var asset = Array.Find( pak.Assets, a => a.Guid == guid );
		if ( asset.Guid == 0 )
			return [];
		var found = new Dictionary<int, SurfaceProperty>();
		var names = new Dictionary<string, SurfaceProperty>( StringComparer.OrdinalIgnoreCase );
		foreach ( var surface in Fields( pak, pak.ReadPointer( asset.Header, 8 ) ) )
		{
			if ( surface.Type != ObjectType )
				continue;
			var id = -1;
			string parent = null, material = null;
			foreach ( var field in Fields( pak, surface.Pointer ) )
			{
				if ( field.Name == "id" && field.Type == IntegerType )
					id = field.Pointer.Index;
				else if ( field.Name == "base" && field.Type == StringType )
					parent = pak.ReadString( field.Pointer )?.ToLowerInvariant();
				else if ( field.Name == "gamematerial" && field.Type == StringType )
					material = pak.ReadString( field.Pointer );
			}
			if ( id is < 0 or > byte.MaxValue )
				continue;
			// Bases come before what's based on them.
			material ??= parent is not null && names.TryGetValue( parent, out var basis ) ? basis.GameMaterial : null;
			found[id] = names[surface.Name] = new SurfaceProperty( id, surface.Name.ToLowerInvariant(), parent, material );
		}

		var surfaces = new SurfaceProperty[found.Count == 0 ? 0 : found.Keys.Max() + 1];
		foreach ( var (id, surface) in found )
			surfaces[id] = surface;
		return surfaces;
	}

	/// <summary>An object's fields. The value is given as a pointer; a number is its first half.</summary>
	static IEnumerable<(string Name, int Type, RPak.PagePtr Pointer)> Fields( RPak pak, RPak.PagePtr at )
	{
		for ( var count = 0; at is not { Index: 0, Offset: 0 }; count++ )
		{
			if ( count == MostFields )
				throw new InvalidDataException( $"{pak.Name}: {AssetPath} doesn't end." );
			var field = pak.Read( at, FieldSize );
			RPak.PagePtr Pointer( int o ) => new( BinaryPrimitives.ReadInt32LittleEndian( field.AsSpan( o ) ), BinaryPrimitives.ReadInt32LittleEndian( field.AsSpan( o + 4 ) ) );
			yield return (pak.ReadString( Pointer( 0 ) ) ?? "", BinaryPrimitives.ReadInt32LittleEndian( field.AsSpan( 8 ) ), Pointer( 0x10 ));
			at = Pointer( 0x18 );
		}
	}
}
