using System;
using System.Buffers.Binary;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A map's baked lightmaps, as Facepunch's RespawnMapLoader builds Titanfall 2's: world materials lit by the sky lightmap, and
/// by the real-time lights each texel lists. The lump layouts are in MapAsset.Lighting.cs.
/// </summary>
partial class MapLoader
{
	/// <summary>The map whose lightmap pages <see cref="_lightmapPages"/> hold; dropped once the scene is built.</summary>
	MapAsset _lightmapMap;

	/// <summary>The sky lightmap pages not yet uploaded (an entry is cleared once its textures exist).</summary>
	MapAsset.LightmapPage[] _lightmapPages;

	/// <summary>Each page's textures, made when a world mesh first uses the page.</summary>
	LightmapTextures[] _lightmapTextures;

	/// <summary>How much of its sky light the game uses in its current lighting (mat_new_sky_ambient_adjustment).</summary>
	const float SkyAmbientAdjustment = 0.65f;

	/// <summary>The sky's colour, scaled like the lightmaps by the shader's LightmapScale.</summary>
	Vector3 _skyLightColor;

	/// <summary>Each (material, page) pair's lit copy, so world batches sharing both share one material.</summary>
	readonly Dictionary<(Material Material, int Page), Material> _lightmapVariants = [];

	/// <summary>The real-time light lightmap pages not yet uploaded, and the table their light IDs index.</summary>
	MapAsset.RealTimeLightPage[] _realTimePages;
	ushort[] _realTimeTable;

	/// <summary>The map's world lights, and their texture for the real-time light loop (made with the first page that uses it).</summary>
	MapAsset.WorldLight[] _worldLights;
	Texture _worldLightTexture;

	/// <summary>
	/// One lightmap page's textures: the sky lightmap, and the real-time light IDs and visibilities with the world lights
	/// they index (null when the page has none).
	/// </summary>
	sealed record LightmapTextures( Texture Color, Texture Direction, Texture LightIds = null, Texture Visibility01 = null,
		Texture Visibility23 = null, Texture Lights = null );

	/// <summary>
	/// The world material <paramref name="material"/> lit by lightmap page <paramref name="page"/> (the mesh's material
	/// sort's, <see cref="MapAsset.LightmapPageOf"/>), the mesh's lightmap UV being in TexCoord1. Returns the material
	/// itself when there's nothing to light it with: no page, a material not on apex_model.shader (the fallback), or
	/// a page the lump doesn't hold. Call on the loading thread: the page's textures are uploaded the first time it's used,
	/// once per page, and kept by the materials (so for as long as the scene's models are).
	/// </summary>
	internal Material LightmapMaterial( MapAsset bsp, Material material, int page )
	{
		if ( bsp is null || material is null || page < 0 )
			return material;
		if ( !ReferenceEquals( bsp, _lightmapMap ) )
			PrepareLightmaps( bsp );
		if ( page >= _lightmapTextures.Length )
			return material;
		if ( _lightmapVariants.TryGetValue( (material, page), out var variant ) )
			return variant;
		variant = material;
		if ( material.Shader?.ResourcePath?.Replace( '\\', '/' ).EndsWith( MaterialLoader.ShaderPath, StringComparison.OrdinalIgnoreCase ) == true
			&& LightmapPageTextures( page ) is { } textures )
		{
			var name = (material.ResourcePath ?? material.Name ?? "material").Replace( ':', '_' ).Replace( '/', '_' ).Replace( '\\', '_' );
			variant = material.CreateCopy( $"apex/maps/{MapName}/lightmap{page}/{name}" );
			variant.SetFeature( "F_LIGHTMAP", 1 );
			MaterialLoader.SetProbeLit( variant, false );
			variant.Set( "g_tLightmapColor", textures.Color );
			variant.Set( "g_tLightmapDirection", textures.Direction );
			variant.Set( "g_vSkyLightColor", _skyLightColor );
			variant.Set( "g_flLightmapScale", LightScale );
			if ( textures.LightIds is not null )
			{
				variant.Set( "R2RealTimeLightIds", textures.LightIds );
				variant.Set( "R2RealTimeLightVisibility", textures.Visibility01 );
				variant.Set( "R2RealTimeLightVisibility23", textures.Visibility23 );
				variant.Set( "R2WorldLights", textures.Lights );
			}
		}
		_lightmapVariants[(material, page)] = variant;
		return variant;
	}

	/// <summary>Reads the map's lightmap pages (not yet uploaded) and its sky colour.</summary>
	void PrepareLightmaps( MapAsset bsp )
	{
		ReleaseLightmapState();
		_lightmapMap = bsp;
		_lightmapPages = bsp.ReadSkyLightmapPages();
		_lightmapTextures = new LightmapTextures[_lightmapPages.Length];
		_skyLightColor = SkyColor( bsp.WorldLights );
		_worldLights = bsp.WorldLights;
		_realTimeTable = bsp.ReadRealTimeLightTable();
		_realTimePages = _realTimeTable.Length > 0 && _worldLights.Length > 0 ? bsp.ReadRealTimeLightPages() : [];
	}

	/// <summary>Drops the map and the pages' CPU data; the materials made keep their textures.</summary>
	void ReleaseLightmapState()
	{
		_lightmapMap = null;
		_lightmapPages = [];
		_lightmapTextures = [];
		_lightmapVariants.Clear();
		_realTimePages = [];
		_realTimeTable = [];
		_worldLights = [];
		_worldLightTexture = null;
	}

	/// <summary>A page's textures, uploaded on first use; null when it can't be made.</summary>
	LightmapTextures LightmapPageTextures( int page )
	{
		if ( _lightmapTextures[page] is { } made )
			return made;
		if ( _lightmapPages[page] is not { } data )
			return null;
		_lightmapPages[page] = null;
		using var _ = LoadStats.Measure( "lightmaps" );
		var color = CreateLightmapColorTexture( data, $"apex/maps/{MapName}/lightmap{page}_color" );
		var direction = Texture.Create( data.Width, data.Height, ImageFormat.RGBA8888 ).WithName( $"apex/maps/{MapName}/lightmap{page}_direction" )
			.WithData( data.Direction ).WithStaticUsage().Finish();
		if ( page >= _realTimePages.Length || _realTimePages[page] is not { } realTime || realTime.Width != data.Width || realTime.Height != data.Height )
			return _lightmapTextures[page] = new LightmapTextures( color, direction );

		// The visibilities stay BC5, as stored: the GPU decodes them when it samples
		_realTimePages[page] = null;
		_worldLightTexture ??= CreateWorldLightTexture( _worldLights, $"apex/maps/{MapName}/world_lights" );
		return _lightmapTextures[page] = new LightmapTextures( color, direction,
			CreateLightIdTexture( realTime, _realTimeTable, _worldLights, $"apex/maps/{MapName}/lightmap{page}_light_ids" ),
			CreateVisibilityTexture( realTime, realTime.Visibility01, $"apex/maps/{MapName}/lightmap{page}_visibility01" ),
			CreateVisibilityTexture( realTime, realTime.Visibility23, $"apex/maps/{MapName}/lightmap{page}_visibility23" ),
			_worldLightTexture );
	}

	static Texture CreateVisibilityTexture( MapAsset.RealTimeLightPage page, byte[] bc5, string name ) =>
		Texture.Create( page.Width, page.Height, ImageFormat.ATI2N ).WithName( name ).WithData( bc5 ).WithStaticUsage().Finish();

	/// <summary>
	/// The map's world lights as the world shader's HardwareLight records, four RGBA32F texels per light (a row each), as
	/// RespawnMap.CreateWorldLightTexture: (pos, rcpMaxRadius), (color, kind: 1 inverse-square falloff, 2 spot, 4 not a
	/// real-time light), (spotDir, spotBias), (spotExpSel, attenLinear, attenQuadratic, rcpMaxRadiusSq). Respawn's lights
	/// carry their falloff as a window reaching zero at their radius (1 + linear d + quadratic d²); flag 0x20 marks the
	/// inverse-square ones instead. Spots fade linearly from stopdot2 to stopdot, squared as their exponent nears 2.
	/// </summary>
	static Texture CreateWorldLightTexture( MapAsset.WorldLight[] lights, string name )
	{
		var data = new float[lights.Length * 16];
		for ( var i = 0; i < lights.Length; i++ )
		{
			var light = lights[i];
			var radius = MathF.Max( light.Radius, 0 );
			var rcp = radius > 0 ? 1 / radius : 0;
			var kind = (light.Flags & 0x20) != 0 ? 1 : 0;
			var spotDir = Vector3.Zero;
			var spotBias = 0f;
			if ( light.Type == MapAsset.WorldLightSpot )
			{
				kind |= 2;
				var k = 1 / MathF.Max( light.StopDot - light.StopDot2, 1e-4f );
				spotDir = -ToVector( light.Normal ) * k;
				spotBias = -light.StopDot2 * k;
			}
			if ( light.Type is not (MapAsset.WorldLightPoint or MapAsset.WorldLightSpot) )
				kind |= 4; // the sun stays s&box's shadowed directional light; sky ambient is the lightmaps' sky term
			ReadOnlySpan<float> texels =
			[
				light.Origin.X, light.Origin.Y, light.Origin.Z, rcp,
				light.Intensity.X, light.Intensity.Y, light.Intensity.Z, kind,
				spotDir.x, spotDir.y, spotDir.z, spotBias,
				Math.Clamp( light.Exponent - 1, 0, 1 ), light.Linear * radius, light.Quadratic * radius * radius, rcp * rcp,
			];
			texels.CopyTo( data.AsSpan( i * 16 ) );
		}
		var bytes = new byte[data.Length * 4];
		Buffer.BlockCopy( data, 0, bytes, 0, bytes.Length );
		return Texture.Create( 4, Math.Max( lights.Length, 1 ), ImageFormat.RGBA32323232F ).WithName( name ).WithData( bytes ).WithStaticUsage().Finish();
	}

	/// <summary>
	/// A real-time light page's light IDs resolved to world light indices, as the world shader resolves them (and
	/// RespawnMap.CreateLightIdTexture): each texel's uint packs a page in its top byte and four 6-bit slots (63 empty) below;
	/// page * 63 + slot indexes the light table, whose entries count lights as the probes do (<see cref="BakedLightResolver"/>).
	/// Stored as 16-bit channels (65535 none) so the shader reads them exactly;
	/// lights that aren't point or spot lights are left out, as the game's loop skips them.
	/// </summary>
	static Texture CreateLightIdTexture( MapAsset.RealTimeLightPage page, ushort[] table, MapAsset.WorldLight[] lights, string name )
	{
		var resolve = BakedLightResolver( lights );
		var texels = page.Width * page.Height;
		var data = new byte[texels * 8];
		for ( var texel = 0; texel < texels; texel++ )
		{
			var packed = BinaryPrimitives.ReadUInt32LittleEndian( page.Ids.AsSpan( texel * 4 ) );
			var tablePage = (int)(packed >> 24);
			for ( var slot = 0; slot < 4; slot++ )
			{
				var field = (int)(packed >> (slot * 6)) & 63;
				var light = field == 63 || tablePage * 63 + field >= table.Length ? -1 : resolve( table[tablePage * 63 + field] );
				BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( texel * 8 + slot * 2 ), light < 0 ? ushort.MaxValue : (ushort)light );
			}
		}
		return Texture.Create( page.Width, page.Height, ImageFormat.RGBA16161616 ).WithName( name ).WithData( data ).WithStaticUsage().Finish();
	}

	/// <summary>
	/// The colour plane decoded from RGB9E5 to half floats. Alpha is the shader's RGBM scale, 0.2470588 making its
	/// multiplier (a * 3.984375 + 0.015625) one, so the shader's Titanfall 2 decode reads the colour as it is: RGBM8 would
	/// clip Apex's brightest texels (up to about 10 on Skull Town; the RGBM range ends at 4).
	/// </summary>
	static Texture CreateLightmapColorTexture( MapAsset.LightmapPage page, string name )
	{
		var texels = page.Width * page.Height;
		var data = new byte[texels * 8];
		var alpha = (Half)(63f / 255f);
		for ( var t = 0; t < texels; t++ )
		{
			var color = MapAsset.DecodeRgb9e5( BitConverter.ToUInt32( page.Color, t * 4 ) );
			var o = t * 8;
			BitConverter.TryWriteBytes( data.AsSpan( o, 2 ), (Half)Math.Min( color.X, 65504f ) );
			BitConverter.TryWriteBytes( data.AsSpan( o + 2, 2 ), (Half)Math.Min( color.Y, 65504f ) );
			BitConverter.TryWriteBytes( data.AsSpan( o + 4, 2 ), (Half)Math.Min( color.Z, 65504f ) );
			BitConverter.TryWriteBytes( data.AsSpan( o + 6, 2 ), alpha );
		}
		return Texture.Create( page.Width, page.Height, ImageFormat.RGBA16161616F ).WithName( name ).WithData( data ).WithStaticUsage().Finish();
	}

	/// <summary>The sky's colour: the brightest sky-ambient world light (Titanfall 2 maps also have a dim one for their 3D skybox), scaled as the game does.</summary>
	static Vector3 SkyColor( MapAsset.WorldLight[] lights )
	{
		var best = Vector3.Zero;
		foreach ( var light in lights )
		{
			if ( light.Type == MapAsset.WorldLightSkyAmbient && light.Intensity.X + light.Intensity.Y + light.Intensity.Z > best.x + best.y + best.z )
				best = ToVector( light.Intensity );
		}
		return best * SkyAmbientAdjustment;
	}

	static Vector3 ToVector( System.Numerics.Vector3 v ) => new( v.X, v.Y, v.Z );
}
