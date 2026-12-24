using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>Up to four grounds of a terrain in rising order, a byte each from the lowest; 255 is none.</summary>
internal readonly record struct GroundSet( uint Packed )
{
	public const int Most = 4;
	public const byte None = 255;
	public static readonly GroundSet Empty = new( uint.MaxValue );

	public byte this[int index] => (byte)(Packed >> index * 8);

	public int Count => Most - System.Numerics.BitOperations.LeadingZeroCount( ~Packed ) / 8;

	/// <summary>The grounds of both, or false when they're more than four.</summary>
	public bool TryJoin( GroundSet other, out GroundSet joined )
	{
		joined = Empty;
		int a = 0, b = 0, count = 0;
		while ( true )
		{
			byte first = a < Most ? this[a] : None, second = b < Most ? other[b] : None;
			var next = Math.Min( first, second );
			if ( next == None )
				return true;
			if ( count == Most )
				return false;
			joined = joined.With( count++, next );
			if ( first == next ) a++;
			if ( second == next ) b++;
		}
	}

	/// <summary>This with another ground at an index; the caller keeps the order.</summary>
	public GroundSet With( int index, byte ground ) => new( Packed & ~(0xFFu << index * 8) | (uint)ground << index * 8 );
}

/// <summary>
/// The materials of a map's terrain, one for each set of grounds that a piece of it has. They share the grounds' own textures
/// (<see cref="TerrainLayerAsset"/>), which stream like any other, and the textures that say where and how much of each there
/// is; apex_terrain.shader mixes them.
/// </summary>
internal sealed class TerrainMaterials
{
	const string ShaderPath = "shaders/apex/apex_terrain.shader";

	/// <summary>World units that a layer's textures cover: 8 texels a unit.</summary>
	public const float TileUnits = 256;

	static readonly string[] TextureNames = ["Color", "Gloss", "Height"];

	readonly GameMount _mount;
	readonly RPak _pak;
	readonly string _path;
	readonly TerrainCover _cover;
	readonly Vector4 _cells;
	readonly Texture _layers, _weights, _colors;
	readonly TerrainLayerAsset[] _assets;
	readonly Dictionary<ulong, Texture[]> _textures = [];
	readonly Dictionary<GroundSet, Material> _materials = [];

	/// <summary>Call on the loading thread.</summary>
	public TerrainMaterials( GameMount mount, RPak pak, string path, TerrainCover cover, TerrainLayers layers )
	{
		_mount = mount;
		_pak = pak;
		_path = path;
		_cover = cover;
		if ( cover is null || layers is null )
			return;
		_cells = new Vector4( cover.Corner.X, cover.Corner.Y, layers.Cells / cover.Size.X, layers.Cells / cover.Size.Y );
		_assets = Array.ConvertAll( cover.Grounds, g => ReadLayer( g.LayerGuid ) );
		_weights = mount.GetTexture( cover.WeightsGuid );
		_layers = Texture.Create( layers.Rgba8Size, layers.Rgba8Size ).WithName( $"{path}/cells.vtex" ).WithData( layers.ToRgba8() ).Finish();
		var colors = new byte[cover.Grounds.Length * 256 * 4];
		for ( var i = 0; i < cover.Grounds.Length; i++ )
			WriteColors( cover.Grounds[i], _assets[i], colors.AsSpan( i * 256 * 4, 256 * 4 ) );
		_colors = Texture.Create( 256, cover.Grounds.Length ).WithName( $"{path}/colors.vtex" ).WithData( colors ).Finish();
	}

	TerrainLayerAsset ReadLayer( ulong guid )
	{
		var asset = Array.Find( _pak.Assets, a => a.Guid == guid && a.Type == RPak.FourCC( "llyr" ) );
		try
		{
			if ( asset.HeaderSize != 0 )
				return new TerrainLayerAsset( _pak, asset );
			Log.Warning( $"{_path}: the pak has no layer {guid:X16}; its ground is plain." );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{_path}: {e.Message}; its ground is plain." );
		}
		return null;
	}

	/// <summary>
	/// The albedo a ground has for each value of its layer's texture, by the game's formula: spread back to the layer's own
	/// distribution, coloured by its detail, tinted. Stored as its square root, which keeps dark grounds from banding.
	/// </summary>
	internal static void WriteColors( TerrainGroundUse ground, TerrainLayerAsset layer, Span<byte> row )
	{
		var detail = ground.HasDetail && layer is not null ? layer.Detail : (R: 0.5f, G: 0.5f, B: 0.5f);
		ReadOnlySpan<float> details = [detail.R, detail.G, detail.B], tints = [ground.Tint.R, ground.Tint.G, ground.Tint.B];
		var multiplies = details[0] < 0.5f || details[1] < 0.5f || details[2] < 0.5f;
		for ( var i = 0; i < 256; i++ )
		{
			for ( var c = 0; c < 3; c++ )
			{
				var albedo = (layer?.Gaussian is { } gaussian ? gaussian[i * 4 + c] : i) / 255f;
				if ( ground.IsOverlay )
				{
					var root = MathF.Sqrt( albedo );
					root = multiplies ? root * details[c] * 2 : 1 - 2 * (1 - details[c]) * (1 - root);
					albedo = root * root;
				}
				else
					albedo *= details[c] * 2;
				row[i * 4 + c] = (byte)MathF.Round( MathF.Sqrt( Math.Clamp( albedo * tints[c], 0, 1 ) ) * 255 );
			}
			row[i * 4 + 3] = 255;
		}
	}

	/// <summary>The material that shows these grounds. Call on the loading thread.</summary>
	public Material Get( GroundSet grounds )
	{
		if ( _materials.TryGetValue( grounds, out var material ) )
			return material;
		if ( _colors is null || _weights is null )
			return _materials[grounds] = Material.Load( MapLoader.FallbackMaterial );

		var name = $"{_path}/{grounds.Packed:x8}.vmat";
		// The shader name only resolves once the shader is loaded; the Shader overload loads it.
		material = Material.Create( name, ShaderPath, false ) ?? Material.Create( name, Shader.Load( ShaderPath ), false );
		if ( material is null || !material.IsValid )
			throw new InvalidOperationException( $"{name}: could not create a material with {ShaderPath}." );
		material.Set( "g_tLayerColors", _colors );
		material.Set( "g_tCellLayers", _layers );
		material.Set( "g_tCellWeights", _weights );
		material.Set( "g_vR2TerrainCells", _cells );
		Vector4 layers = new( GroundSet.None ), ramps = default, midpoints = default;
		for ( var i = 0; i < GroundSet.Most; i++ )
		{
			// A slot that's never sampled still needs a texture
			var used = grounds[i] < _cover.Grounds.Length ? i : 0;
			var textures = grounds[used] < _cover.Grounds.Length ? Textures( grounds[used] ) : [Texture.White, Texture.White, Texture.White];
			for ( var t = 0; t < TextureNames.Length; t++ )
				material.Set( $"g_t{TextureNames[t]}{i}", textures[t] );
			if ( used != i )
				continue;
			layers[i] = grounds[i];
			ramps[i] = _cover.Grounds[grounds[i]].Ramp;
			midpoints[i] = _cover.Grounds[grounds[i]].Midpoint;
		}
		material.Set( "g_vR2TerrainLayers", layers );
		material.Set( "g_vR2TerrainRamp", ramps );
		material.Set( "g_vR2TerrainMidpoint", midpoints );
		// The engine would light a whole model from the one probe volume nearest it, which would make each piece of terrain a
		// square of its own colour. The scene's ambient light is even.
		MaterialLoader.SetProbeLit( material, false );
		return _materials[grounds] = material;
	}

	Texture[] Textures( byte ground )
	{
		var guid = _cover.Grounds[ground].LayerGuid;
		if ( _textures.TryGetValue( guid, out var textures ) )
			return textures;
		if ( _assets[ground] is not { } layer || layer.StarPakIndex >= _pak.StarPaks.Length || _mount.GetStarPak( _pak.StarPaks[layer.StarPakIndex] ) is null )
			return _textures[guid] = [Plain, Plain, Plain];
		textures = new Texture[TextureNames.Length];
		for ( var t = 0; t < textures.Length; t++ )
			textures[t] = TextureLoader.Create( new LayerTexture( _mount, _pak.StarPaks[layer.StarPakIndex], layer, t ), $"{_path}/{guid:x16}_{TextureNames[t].ToLowerInvariant()}.vtex" );
		return _textures[guid] = textures;
	}

	Texture _plain;

	/// <summary>Stands in for a layer that can't be read: a dull, flat ground.</summary>
	Texture Plain => _plain ??= Texture.Create( 1, 1 ).WithData( new byte[] { 40, 40, 40, 128 } ).Finish();

	/// <summary>One of a layer's textures, read from the starpak as the engine asks for its mips.</summary>
	sealed class LayerTexture( GameMount mount, string starPakPath, TerrainLayerAsset layer, int texture ) : ITextureSource
	{
		public int Width => TerrainLayerAsset.Size;
		public int Height => TerrainLayerAsset.Size;
		public int Format => (int)TextureFormat.BC7_UNORM;
		public int StreamedMipCount => 0;
		public int MipCount => TerrainLayerAsset.MipCount;

		public void ReadMip( int mip, Span<byte> destination )
		{
			// Null once the mount is gone: tells the engine to stop asking.
			var starPak = mount.GetStarPak( starPakPath ) ?? throw new ObjectDisposedException( starPakPath );
			try
			{
				layer.ReadMip( starPak, texture, mip, destination );
			}
			catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException )
			{
				// Damaged data stays damaged, so it's left blank rather than read again and again.
				destination.Clear();
				Log.Warning( $"{layer.Name}: mip {mip} could not be decoded: {e.Message}" );
			}
		}
	}
}
