using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The materials of a map's terrain, one for each pair of layers that meet. A layer's own textures are in a format that isn't
/// known yet, but the map's ordinary materials use nearly all of the same grounds, so a layer takes its look from the one named
/// closest to it: the same name, one that lays it over something ("_b2t") or blends it with something ("_bm"), else a variant.
/// </summary>
internal sealed class TerrainMaterials
{
	/// <summary>Endings that make a variant of a ground rather than another ground.</summary>
	static readonly string[] VariantEndings = ["_wld", "_dn", "_decal", "_landscape", "_yellow"];

	readonly GameMount _mount;
	readonly string _path;
	readonly string[] _layers;
	readonly (ulong Guid, string Name)[] _candidates;
	readonly Dictionary<int, MaterialLayer> _looks = [];
	readonly Dictionary<(byte A, byte B), Material> _materials = [];

	public TerrainMaterials( GameMount mount, RPak pak, string path )
	{
		_mount = mount;
		_path = path;
		_layers = TerrainLayers.ReadNames( pak );
		_candidates = MaterialCatalog.Read( pak, ( count, body ) => Sandbox.Utility.Parallel.For( 0, count, body ) ).Materials
			.Where( m => m.Name is not null && m.Name.StartsWith( "world/", StringComparison.OrdinalIgnoreCase ) && !m.Name.EndsWith( "_colpass", StringComparison.OrdinalIgnoreCase ) )
			.Select( m => (m.Guid, m.Name[(m.Name.LastIndexOf( '/' ) + 1)..].ToLowerInvariant()) )
			.OrderBy( m => m.Item2.Length ).ThenBy( m => m.Item2, StringComparer.Ordinal ).ThenBy( m => m.Guid ).ToArray();
	}

	/// <summary>The material that blends from one layer to another by vertex alpha. Call on the loading thread.</summary>
	public Material Get( byte a, byte b )
	{
		if ( _materials.TryGetValue( (a, b), out var material ) )
			return material;
		var first = Look( a );
		var source = first is null ? null : new MaterialSource.Adapter( $"terrain {a} {b}", [], first.AlbedoGuid, first.NormalGuid, first.GlossGuid, true, first.SpecularGuid, first.AmbientOcclusionGuid )
		{
			AlbedoTint = first.AlbedoTint,
			UvTransform = first.Uv,
			Detail = first.Detail,
			SecondLayer = a == b ? null : Look( b ),
		};
		if ( source is null )
			return _materials[(a, b)] = Material.Load( MapLoader.FallbackMaterial );
		material = MaterialLoader.Create( _mount, source, $"{_path}/{a}_{b}.vmat" );
		// The engine lights a whole model from the one probe volume nearest it, which would make each piece of terrain a square
		// of its own colour. The scene's ambient light is even.
		MaterialLoader.SetProbeLit( material, false );
		return _materials[(a, b)] = material;
	}

	/// <summary>A layer's textures; those of the first layer that has any when it has none of its own.</summary>
	MaterialLayer Look( int layer )
	{
		if ( _looks.TryGetValue( layer, out var look ) )
			return look;
		look = layer < _layers.Length ? Find( _layers[layer][(_layers[layer].LastIndexOf( '/' ) + 1)..] ) : null;
		if ( look is null )
			Log.Info( $"{_path}: no material shows terrain layer {layer} ({(layer < _layers.Length ? _layers[layer] : "unnamed")}); using another ground." );
		_looks[layer] = look;
		for ( var i = 0; look is null && i < _layers.Length; i++ )
			look = i == layer ? null : Look( i );
		return _looks[layer] = look;
	}

	MaterialLayer Find( string name )
	{
		for ( var variant = name; ; )
		{
			foreach ( var (guid, candidate) in _candidates )
				if ( (candidate == variant || candidate.StartsWith( variant + "_" )) && Read( guid, false ) is { } first )
					return first;
			foreach ( var (guid, candidate) in _candidates )
				if ( candidate.Contains( "_" + variant + "_" ) && Read( guid, true ) is { } second )
					return second;
			// "icelandic_moss_01_yellow_wld" is "icelandic_moss_01_yellow", then "icelandic_moss_01"
			if ( Array.Find( VariantEndings, variant.EndsWith ) is not { } ending )
				return null;
			variant = variant[..^ending.Length];
		}
	}

	/// <summary>One of a material's layers, or null when it hasn't got it or can't be read.</summary>
	MaterialLayer Read( ulong guid, bool second )
	{
		if ( !_mount.TryFindAsset( guid, out var pakName, out var asset ) )
			return null;
		try
		{
			var source = MaterialSource.Open( _mount, _mount.GetPak( pakName ), asset );
			if ( second )
				return source.SecondLayer is { IsClear: false, AlbedoGuid: not 0 } layer ? Plain( layer ) : null;
			return source.AlbedoGuid == 0 ? null : Plain( new MaterialLayer( source.AlbedoGuid, source.NormalGuid, source.RoughnessOrGlossGuid, source.SpecularGuid, source.AmbientOcclusionGuid,
				0, LayerBlendMode.VertexAlpha, (1, 1, 0), 0, source.AlbedoTint, source.UvTransform, TextureUvMapping.Identity, Detail: source.Detail ) );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			return null;
		}
	}

	/// <summary>A layer blended by vertex alpha alone.</summary>
	static MaterialLayer Plain( MaterialLayer layer ) => layer with { BlendMaskGuid = 0, Mode = LayerBlendMode.VertexAlpha, Ramp = 0, BlendUv = TextureUvMapping.Identity };
}
