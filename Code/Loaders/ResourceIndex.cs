using System;
using System.Globalization;

namespace ApexMount;

/// <summary>
/// The mount's registered models and materials by GUID and by name, rebuilt when the mount's resource
/// count changes. Names are matched without extension and case, with and without their top folder (so
/// "mdl/x/y.rmdl" finds "models/mdl/x/y.vmdl" and "mdl/x/y.vmdl").
/// </summary>
internal static class ResourceIndex
{
	static readonly object Gate = new();
	static readonly Dictionary<ResourceType, (GameMount Mount, int Count, Dictionary<ulong, string> ByGuid, Dictionary<string, string> ByName)> Indexes = [];

	public static void Clear()
	{
		lock ( Gate )
			Indexes.Clear();
	}

	public static string Find( GameMount mount, ResourceType type, string name, ulong guid )
	{
		var index = Get( mount, type );
		if ( guid != 0 && index.ByGuid.TryGetValue( guid, out var byGuid ) )
			return byGuid;
		if ( name is null )
			return null;
		var key = Normalize( name );
		if ( index.ByName.TryGetValue( key, out var byName ) )
			return byName;
		var slash = key.IndexOf( '/' );
		return slash > 0 && index.ByName.TryGetValue( key[(slash + 1)..], out byName ) ? byName : null;
	}

	static (GameMount Mount, int Count, Dictionary<ulong, string> ByGuid, Dictionary<string, string> ByName) Get( GameMount mount, ResourceType type )
	{
		var resources = mount.GetAll( type );
		lock ( Gate )
		{
			if ( Indexes.TryGetValue( type, out var index ) && ReferenceEquals( index.Mount, mount ) && index.Count == resources.Count )
				return index;
			var byGuid = new Dictionary<ulong, string>();
			var byName = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var resource in resources )
			{
				var relative = Normalize( resource.RelativePath );
				byName.TryAdd( relative, resource.Path );
				var slash = relative.IndexOf( '/' );
				if ( slash > 0 )
					byName.TryAdd( relative[(slash + 1)..], resource.Path );
				var file = System.IO.Path.GetFileNameWithoutExtension( resource.RelativePath );
				if ( file.Length == 16 && ulong.TryParse( file, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g ) )
					byGuid.TryAdd( g, resource.Path );
			}
			index = (mount, resources.Count, byGuid, byName);
			Indexes[type] = index;
			return index;
		}
	}

	static string Normalize( string name )
	{
		name = name.Replace( '\\', '/' ).TrimStart( '/' ).ToLowerInvariant();
		var dot = name.LastIndexOf( '.' );
		return dot > name.LastIndexOf( '/' ) ? name[..dot] : name;
	}
}
