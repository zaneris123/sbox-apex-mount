using System;

namespace ApexMount;

/// <summary>
/// An entity from an Apex map, as data: its classname, names, links and every keyvalue the map stores for it. The mount
/// places entities (doors, dynamic props, ...) as models but gives them no behaviour, which is game code; a game finds
/// them by tag ("door", or the classname) or by this component and adds its own. Like the idTech 3 mount's Id3Entity.
/// </summary>
[Title( "Apex Map Entity" ), Category( "Apex" ), Icon( "data_object" )]
public sealed class MapEntity : Component
{
	/// <summary>The entity's class, e.g. "prop_door", "prop_dynamic".</summary>
	[Property, ReadOnly] public string ClassName { get; set; }

	/// <summary>"targetname", the name scripts and other entities refer to it by. Often empty.</summary>
	[Property, ReadOnly] public string TargetName { get; set; }

	/// <summary>"script_name", the name Respawn's scripts look it up by. Often empty.</summary>
	[Property, ReadOnly] public string ScriptName { get; set; }

	/// <summary>The model as the map names it, e.g. "mdl/door/canyonlands_door_single_02.rmdl".</summary>
	[Property, ReadOnly] public string ModelName { get; set; }

	/// <summary>This entity's link GUID ("link_guid"/"le_guid"), which other entities' links point at. Empty if none.</summary>
	[Property, ReadOnly] public string LinkGuid { get; set; }

	/// <summary>
	/// The link GUIDs this entity points at ("link_to_guid_0", "link_to_guid_1", ...): for a door, the other half of a
	/// double door. Resolve one with <see cref="FindLinked"/>.
	/// </summary>
	[Property, ReadOnly] public List<string> LinkedGuids { get; set; } = [];

	/// <summary>Every keyvalue the map stores for the entity, as written (origin, angles, model, scale, ...).</summary>
	[Property, ReadOnly] public Dictionary<string, string> KeyValues { get; set; } = [];

	/// <summary>A keyvalue, or <paramref name="fallback"/> when the entity doesn't have it.</summary>
	public string Get( string key, string fallback = null ) =>
		KeyValues is not null && KeyValues.TryGetValue( key, out var value ) ? value : fallback;

	/// <summary>The entities in this scene that <see cref="LinkedGuids"/> point at.</summary>
	public IEnumerable<MapEntity> FindLinked()
	{
		if ( LinkedGuids is not { Count: > 0 } || Scene is null )
			return [];
		var wanted = LinkedGuids.ToHashSet( StringComparer.OrdinalIgnoreCase );
		return Scene.GetAllComponents<MapEntity>().Where( e => e != this && e.LinkGuid is { Length: > 0 } g && wanted.Contains( g ) );
	}

	/// <summary>The component for a map entity's keyvalues (copied, so the map's own data isn't shared).</summary>
	internal static void Attach( GameObject go, IReadOnlyDictionary<string, string> entity )
	{
		var classname = entity.GetValueOrDefault( "classname" ) ?? "";
		var data = go.AddComponent<MapEntity>();
		data.ClassName = classname;
		data.TargetName = entity.GetValueOrDefault( "targetname" );
		data.ScriptName = entity.GetValueOrDefault( "script_name" );
		data.ModelName = entity.GetValueOrDefault( "model" );
		data.LinkGuid = entity.GetValueOrDefault( "link_guid" ) ?? entity.GetValueOrDefault( "le_guid" );
		data.LinkedGuids = entity
			.Where( kv => kv.Key.StartsWith( "link_to_guid", StringComparison.OrdinalIgnoreCase ) && !string.IsNullOrEmpty( kv.Value ) )
			.OrderBy( kv => kv.Key, StringComparer.Ordinal )
			.Select( kv => kv.Value )
			.ToList();
		data.KeyValues = new Dictionary<string, string>( entity );

		// Tags so a game can find entities without knowing this component: "apex_entity", the classname, and plain
		// words for the common kinds.
		go.Tags.Add( "apex_entity" );
		if ( TagName( classname ) is { Length: > 0 } classTag )
			go.Tags.Add( classTag );
		if ( classname.Contains( "door", StringComparison.OrdinalIgnoreCase ) )
			go.Tags.Add( "door" );
	}

	/// <summary>A classname as a tag: lower case, letters, digits and underscores only.</summary>
	static string TagName( string classname ) =>
		new string( classname.ToLowerInvariant().Where( c => char.IsAsciiLetterOrDigit( c ) || c == '_' ).ToArray() );
}
