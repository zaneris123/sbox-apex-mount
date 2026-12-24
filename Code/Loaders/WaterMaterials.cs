using System;
using System.Buffers.Binary;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// The materials of a map's open water. One made for the game's ocean shader is drawn with apex_water.shader, which takes its
/// textures and constants by the names they have in the game's; any other is drawn as it would be on a wall.
/// </summary>
internal sealed class WaterMaterials
{
	const string ShaderPath = "shaders/apex/apex_water.shader";

	/// <summary>What only the ocean shader has: the map's wave texture.</summary>
	const string WaveTexture = "waveParamTexture";

	/// <param name="WaveHeight">How far waves can move the surface.</param>
	/// <param name="TileUnits">How many units a repeat of its textures covers.</param>
	public sealed record Result( Material Material, float WaveHeight, float TileUnits );

	/// <summary>The constants of the game's CBufWaterStatic that the shader reads, without their "c_", and how many numbers each has.</summary>
	static readonly (string Name, int Count)[] Constants =
	[
		("refractScale", 1), ("skylightScale", 1), ("displacementFoamMinMax", 2), ("worldUVScale", 1), ("waterDepthMinMax", 2),
		("uvDetailNrmTranslate", 2), ("uvDetailNrmRotScaleX", 2), ("uvDetailNrmRotScaleY", 2), ("uvFoamTranslate", 2),
		("uvFoamRotScaleX", 2), ("uvFoamRotScaleY", 2), ("foamSpecColMul", 1), ("edgeBlendDepth", 1), ("skyBlendOffset", 2),
		("skyBlendMinMaxSqr", 2), ("causticFadeMinMax", 2), ("causticDistortionScale", 1), ("causticUVScale", 1), ("waveModUVScale", 2),
		("uvDistortionIntensity", 2), ("uvDistortion2Intensity", 2), ("uvDistortionScale", 2), ("uvDistortion2Scale", 2),
		("uvDistortionPan", 2), ("uvDistortion2Pan", 2), ("waveModSpeed", 1), ("waveDisplaceScale", 1), ("foamWakeDistortScale", 1),
		("foamHeightMaskTranslate", 2), ("foamHeightMaskScale", 1), ("scatterStrength", 1), ("swellDisplacement", 1),
		("detailNormalFadeDist", 2), ("swellUVCentre", 1), ("waveSpec", 1), ("foamHeightBlendRamp", 1), ("foamOverlayDesaturate", 1),
		("foamHeightUVScale", 2), ("swellPullStrength", 1), ("waveWakeDragScale", 1),
	];

	/// <summary>The game's textures that the shader samples, without their "Texture".</summary>
	static readonly string[] Textures =
	[
		"waterScatter", "mask", "waterDetailCol", "waveDisplace", "waveAlbedo", "waveNormal", "waveGloss", "uvDistortion",
		"uvDistortion2", "foamAlbedo", "foamNormal", "foamHeight", "waterDetailNrm", "caustics",
	];

	readonly GameMount _mount;
	readonly RPak _pak;
	readonly string _path;
	readonly Vector3 _whole;
	readonly float _waveSpeed, _waveScale;
	readonly MapAsset.Water _water;
	readonly Dictionary<string, Result> _materials = new( StringComparer.OrdinalIgnoreCase );
	Dictionary<string, ulong> _names;
	Texture _waves;

	/// <summary>Call on the loading thread.</summary>
	/// <param name="settings">The map's "water_global_settings", or null when it has none.</param>
	public WaterMaterials( GameMount mount, RPak pak, string path, MapAsset.Water water, IReadOnlyDictionary<string, string> settings )
	{
		_mount = mount;
		_pak = pak;
		_path = path;
		_water = water;
		// The textures of the whole cover the square that all the map's water lies in
		System.Numerics.Vector3 low = new( float.MaxValue ), high = new( float.MinValue );
		foreach ( var corner in water.Bodies.SelectMany( b => b.Corners ) )
			(low, high) = (System.Numerics.Vector3.Min( low, corner.Position ), System.Numerics.Vector3.Max( high, corner.Position ));
		var extent = Math.Max( high.X - low.X, high.Y - low.Y );
		_whole = extent > 0 ? new Vector3( low.X, low.Y, 1 / extent ) : default;
		_waveSpeed = settings?.GetNumber( "wavespeed" ) ?? 0;
		_waveScale = settings?.GetNumber( "wavescale" ) is { } scale and > 0 ? 1 / scale : 0;
	}

	/// <summary>The material of this name. Call on the loading thread.</summary>
	public Result Get( string name )
	{
		if ( _materials.TryGetValue( name, out var result ) )
			return result;
		_names ??= MapAsset.ListMaterials( _pak, ( from, to, body ) => Sandbox.Utility.Parallel.For( from, to, body ) );
		var guid = _names.GetValueOrDefault( name.Replace( '\\', '/' ).ToLowerInvariant() );
		try
		{
			result = guid == 0 ? null : CreateOcean( guid );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{_path}: {name}: {e.Message}" );
		}
		return _materials[name] = result ?? new Result( MapLoader.ResolveMaterial( _mount, name, guid ) ?? Material.Load( MapLoader.FallbackMaterial ), 0, 1024 );
	}

	/// <summary>The material as apex_water.shader draws it, or null when it isn't made for the game's ocean shader.</summary>
	Result CreateOcean( ulong guid )
	{
		if ( Lookup( guid ) is not { } found || !MaterialAsset.CanRead( found.Asset ) )
			return null;
		var source = MaterialAsset.Read( found.Pak, found.Asset );
		var slots = ShaderSetReflection.GetTextureSlotNames( source.ShaderSetGuid, Lookup );
		if ( slots is null || !slots.ContainsValue( WaveTexture )
			|| ShaderSetReflection.GetConstantOffsets( source.ShaderSetGuid, source.ConstantBuffer.Length, Lookup ) is not { } offsets )
			return null;

		var name = $"{_path}/{guid:x16}.vmat";
		// The shader name only resolves once the shader is loaded; the Shader overload loads it.
		var material = Material.Create( name, ShaderPath, false ) ?? Material.Create( name, Shader.Load( ShaderPath ), false );
		if ( material is null || !material.IsValid )
			throw new InvalidOperationException( $"{name}: could not create a material with {ShaderPath}." );

		foreach ( var texture in Textures )
		{
			var slot = slots.FirstOrDefault( s => s.Value == texture + "Texture", new( -1, null ) ).Key;
			var bound = slot >= 0 && slot < source.TextureGuids.Length && source.TextureGuids[slot] is not 0 and var id ? _mount.GetTexture( id ) : null;
			// Without one: nothing there, or a flat normal
			material.Set( $"g_t{Capital( texture )}", bound ?? (texture.EndsWith( "Normal" ) || texture.EndsWith( "Nrm" ) || texture.StartsWith( "uv" ) ? Flat : Texture.Black) );
		}
		_waves ??= Texture.Create( _water.WavesSize, _water.WavesSize ).WithName( $"{_path}/waves.vtex" ).WithData( _water.Waves ).Finish();
		material.Set( "g_tWaveParam", _waves );

		float Read( string constant, int index = 0 ) =>
			offsets.TryGetValue( "c_" + constant, out var at ) && at + index * 4 + 4 <= source.ConstantBuffer.Length
				? BinaryPrimitives.ReadSingleLittleEndian( source.ConstantBuffer.AsSpan( at + index * 4 ) ) : 0;
		foreach ( var (constant, count) in Constants )
		{
			if ( !offsets.ContainsKey( "c_" + constant ) )
				continue;
			if ( count == 1 )
				material.Set( $"g_fl{Capital( constant )}", Read( constant ) );
			else
				material.Set( $"g_v{Capital( constant )}", new Vector2( Read( constant ), Read( constant, 1 ) ) );
		}
		material.Set( "g_flLightScale", MapLoader.LightScale );
		material.Set( "g_vWaterMaskWorld", _whole );
		material.Set( "g_flWaveSpeed", _waveSpeed );
		material.Set( "g_flWaveScale", _waveScale );
		if ( source.IsTwoSided )
			material.SetFeature( "F_DOUBLE_SIDED", 1 );
		return new Result( material, MathF.Abs( Read( "swellDisplacement" ) ) * 2 + MathF.Abs( Read( "waveDisplaceScale" ) ), _waveScale > 0 ? 1 / _waveScale : 1024 );
	}

	(RPak Pak, RPak.Asset Asset)? Lookup( ulong guid ) => _mount.TryFindAsset( guid, out var pak, out var asset ) ? (_mount.GetPak( pak ), asset) : null;

	static string Capital( string name ) => char.ToUpperInvariant( name[0] ) + name[1..];

	Texture _flat;

	/// <summary>Stands in for a missing normal map or distortion: no slope, no push.</summary>
	Texture Flat => _flat ??= Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, 255, 255 } ).Finish();
}
