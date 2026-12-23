using System;
using System.Buffers.Binary;
using ApexMount.Formats;
using Sandbox.Volumes;

namespace ApexMount;

/// <summary>
/// A map's baked lighting and environment, as Facepunch's RespawnMapLoader (RespawnMap.cs and
/// RespawnMapLoader.Environment.cs) builds Titanfall 2's: world materials lit by the sky lightmap, the sun set up for the
/// light probe volumes, native light probe volumes sampled from the map's light probes, realtime environment maps over
/// its envmap_volume brushes, its exposure and its fog. The lump layouts are in MapAsset.Lighting.cs.
/// </summary>
partial class MapLoader
{
	// ------------------------------------------------------------------------------------------------------------
	// Lightmaps
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>The map whose lightmap pages <see cref="_lightmapPages"/> hold; dropped once the scene is built.</summary>
	MapAsset _lightmapMap;

	/// <summary>The sky lightmap pages not yet uploaded (an entry is cleared once its textures exist).</summary>
	MapAsset.LightmapPage[] _lightmapPages;

	/// <summary>Each page's textures, made when a world mesh first uses the page.</summary>
	LightmapTextures[] _lightmapTextures;

	/// <summary>The sky's colour, scaled like the lightmaps by the shader's LightmapScale.</summary>
	Vector3 _skyLightColor;

	/// <summary>Each (material, page) pair's lit copy, so world batches sharing both share one material.</summary>
	readonly Dictionary<(Material Material, int Page), Material> _lightmapVariants = [];

	/// <summary>
	/// The light probe volumes' atlas textures. The built scene is saved to its scene file and its volumes find these again
	/// by name when it's opened, which only works while they're alive: nothing else holds them (the lightmaps are held by
	/// the world's materials), so the loader keeps them until it builds the map again.
	/// </summary>
	readonly List<Texture> _probeTextures = [];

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

	/// <summary>The sky's colour: the brightest sky-ambient world light (Titanfall 2 maps also have a dim one for their 3D skybox).</summary>
	static Vector3 SkyColor( MapAsset.WorldLight[] lights )
	{
		var best = Vector3.Zero;
		foreach ( var light in lights )
		{
			if ( light.Type == MapAsset.WorldLightSkyAmbient && light.Intensity.X + light.Intensity.Y + light.Intensity.Z > best.x + best.y + best.z )
				best = ToVector( light.Intensity );
		}
		return best;
	}

	static Vector3 ToVector( System.Numerics.Vector3 v ) => new( v.X, v.Y, v.Z );

	// ------------------------------------------------------------------------------------------------------------
	// Environment
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// The map's light probe volumes, environment maps and fog, under <paramref name="world"/>; called once the entities
	/// (the sun) are built. Drops the lightmap state afterwards, so the map's lumps aren't kept with the loader.
	/// </summary>
	void BuildEnvironment( IMapSource map, MapAsset bsp, GameObject world )
	{
		var entities = map?.Entities ?? [];
		try
		{
			if ( bsp is not null )
			{
				using ( LoadStats.Measure( "light probes" ) )
				{
					if ( BuildLightProbeVolumes( bsp, world ) )
						ConfigureSunForProbes( world );
				}
			}
			BuildEnvironmentMaps( entities, world );
			BuildExposure( bsp, entities, world );
			BuildFog( entities, world );
		}
		finally
		{
			ReleaseLightmapState();
		}
	}

	/// <summary>
	/// The sun as RespawnMapLoader sets it up: light probe volumes give what they light (static props, dynamic models) the
	/// sun as indexed light 0, and mixed shadows keep the cascades on it. Mixed shadows skip static casters by default; the
	/// lightmaps hold no sun, so static props must still cast into it.
	/// </summary>
	static void ConfigureSunForProbes( GameObject world )
	{
		foreach ( var child in world.Children )
		{
			if ( child.Name != "light_environment" || child.Components.Get<DirectionalLight>() is not { } light )
				continue;
			light.BakeLightIndex = 0;
			light.MixedShadows = true;
			light.IncludeStaticShadowCasters = true;
			return;
		}
	}

	// ------------------------------------------------------------------------------------------------------------
	// Light probes
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// Turns a light number in the baked lighting (a probe's slots, the lightmaps' light table) into the world light it
	/// means, or -1 for lights that aren't baked lighting's to light (the sun stays s&amp;box's shadowed directional light).
	/// They count world lights without the sky-ambient ones, so on maps whose sky light comes first (Skull Town's does),
	/// number n is world light n + 1: read so, 84% of the lights Skull Town's lightmaps list as visible reach the texel,
	/// against 13% unshifted (91% and 11% for its probes). As RespawnMapLoader.ProbeLightResolver.
	/// </summary>
	static Func<int, int> BakedLightResolver( MapAsset.WorldLight[] worldLights )
	{
		var listed = new List<int>( worldLights.Length );
		for ( var i = 0; i < worldLights.Length; i++ )
		{
			if ( worldLights[i].Type != MapAsset.WorldLightSkyAmbient )
				listed.Add( i );
		}
		return slot => (uint)slot < (uint)listed.Count && worldLights[listed[slot]].Type is MapAsset.WorldLightPoint or MapAsset.WorldLightSpot ? listed[slot] : -1;
	}

	// A brick is a grid of cells the size of the hash's, with a probe in the middle of each. A probe takes a sample point up
	// to ProbeSearch cells away, so a brick's window is its own cells and that many around them.
	const int ProbeCells = 8, ProbeHashCell = 256, ProbeBrick = ProbeCells * ProbeHashCell;
	const int ProbeSearch = 4, ProbeWindow = ProbeCells + 2 * ProbeSearch;

	// Source's ambient cube order, as ProbeTextureData takes it: +X, -X, +Y, -Y, +Z, -Z.
	static readonly Vector3[] CubeAxes = [new( 1, 0, 0 ), new( -1, 0, 0 ), new( 0, 1, 0 ), new( 0, -1, 0 ), new( 0, 0, 1 ), new( 0, 0, -1 )];

	/// <summary>
	/// Native light probe volumes for whatever has no lighting of its own (static and dynamic props, characters):
	/// 2048-unit bricks wherever the map has probes, each an 8x8x8 grid taking the probe of its nearest sample point (the
	/// game looks probes up by Voronoi cell), lit as the model shaders light a probe: bounce SH, the sky, and its static
	/// lights, all folded into an ambient cube, with the probe's sun visibility for the sun. Returns whether any were made.
	/// </summary>
	bool BuildLightProbeVolumes( MapAsset bsp, GameObject world )
	{
		var probes = bsp.ReadLightProbes();
		var all = bsp.ReadLightProbeReferences();
		var refs = new List<(Vector3 Position, int Probe)>( all.Length );
		foreach ( var (position, probe) in all )
		{
			if ( probe >= 0 && (long)probe * MapAsset.LightProbeSize + MapAsset.LightProbeSize <= probes.Length )
				refs.Add( (ToVector( position ), probe) );
		}
		if ( refs.Count == 0 )
			return false;
		var worldLights = bsp.WorldLights;
		var skyColor = SkyColor( worldLights );
		var resolve = BakedLightResolver( worldLights );
		var hash = new Dictionary<(int, int, int), List<int>>();
		var bricks = new HashSet<(int, int, int)>();
		static (int, int, int) Key( Vector3 p, float size ) => ((int)MathF.Floor( p.x / size ), (int)MathF.Floor( p.y / size ), (int)MathF.Floor( p.z / size ));
		for ( var i = 0; i < refs.Count; i++ )
		{
			var key = Key( refs[i].Position, ProbeHashCell );
			if ( !hash.TryGetValue( key, out var list ) )
				hash[key] = list = [];
			list.Add( i );
			bricks.Add( Key( refs[i].Position, ProbeBrick ) );
		}

		// The sample points in and around a brick, by hash cell: one lookup each, as the brick's probes search the same cells.
		List<int>[] Window( (int X, int Y, int Z) brick )
		{
			var window = new List<int>[ProbeWindow * ProbeWindow * ProbeWindow];
			for ( var z = 0; z < ProbeWindow; z++ )
				for ( var y = 0; y < ProbeWindow; y++ )
					for ( var x = 0; x < ProbeWindow; x++ )
						window[x + ProbeWindow * (y + ProbeWindow * z)] = hash.GetValueOrDefault(
							(brick.X * ProbeCells + x - ProbeSearch, brick.Y * ProbeCells + y - ProbeSearch, brick.Z * ProbeCells + z - ProbeSearch) );
			return window;
		}

		// The sample point nearest a probe, which is in this cell of the window.
		int Nearest( List<int>[] window, int cx, int cy, int cz, Vector3 p )
		{
			var best = -1;
			var bestDistance = float.MaxValue;
			// Widen ring by ring; once something is found, one more ring covers anything nearer across a cell edge.
			for ( var ring = 0; ring <= ProbeSearch; ring++ )
			{
				for ( var x = -ring; x <= ring; x++ )
					for ( var y = -ring; y <= ring; y++ )
					{
						// Inside the ring's faces only its two ends in z are new
						var step = ring == 0 || Math.Abs( x ) == ring || Math.Abs( y ) == ring ? 1 : 2 * ring;
						for ( var z = -ring; z <= ring; z += step )
						{
							if ( window[cx + x + ProbeWindow * (cy + y + ProbeWindow * (cz + z))] is not { } list )
								continue;
							foreach ( var i in list )
							{
								var distance = refs[i].Position.DistanceSquared( p );
								if ( distance < bestDistance )
									(best, bestDistance) = (i, distance);
							}
						}
					}
				if ( best >= 0 && MathF.Sqrt( bestDistance ) <= ring * ProbeHashCell )
					break;
			}
			return best;
		}

		var atlas = new ProbeAtlas( $"apex/maps/{MapName}" );
		var root = new GameObject( false, "light probe volumes" ) { Parent = world };
		var counts = new Vector3Int( ProbeCells, ProbeCells, ProbeCells );
		// The sun is indexed light 0 (ConfigureSunForProbes). The game's model shaders light a model with the sun whenever
		// its probe's sun visibility (skyDirSunVis.w) is above zero, shadowed by the cascades, and only use that visibility
		// past the last cascade. Probes store it as 8192 (lit) or small (shadowed, gate still open), so in cascade range
		// every probe gets the whole sun and the cascades decide.
		int[] sunLight = [0, -1, -1, -1];
		var brickList = bricks.ToArray();
		var bricksData = new ProbeTextureData[brickList.Length];
		Sandbox.Utility.Parallel.For( 0, brickList.Length, b =>
		{
			var mins = new Vector3( brickList[b].Item1, brickList[b].Item2, brickList[b].Item3 ) * ProbeBrick;
			var window = Window( brickList[b] );
			var data = new ProbeTextureData( counts );
			var cube = new Vector3[6];
			var sunStrength = new float[4];
			for ( var z = 0; z < ProbeCells; z++ )
				for ( var y = 0; y < ProbeCells; y++ )
					for ( var x = 0; x < ProbeCells; x++ )
					{
						var position = mins + new Vector3( x + 0.5f, y + 0.5f, z + 0.5f ) * ProbeHashCell;
						Array.Clear( cube );
						sunStrength[0] = 1;
						if ( Nearest( window, x + ProbeSearch, y + ProbeSearch, z + ProbeSearch, position ) is var nearest and >= 0 )
						{
							var probe = probes.AsSpan( refs[nearest].Probe * MapAsset.LightProbeSize, MapAsset.LightProbeSize );
							ProbeCube( probe, position, skyColor, worldLights, resolve, cube );
							sunStrength[0] = BitConverter.ToInt16( probe[30..] ) > 0 ? 1 : 0;
						}
						data.Write( x + ProbeCells * (y + ProbeCells * z), cube, sunLight, sunStrength );
					}
			bricksData[b] = data;
		} );
		for ( var b = 0; b < brickList.Length; b++ )
		{
			var (bx, by, bz) = brickList[b];
			var mins = new Vector3( bx, by, bz ) * ProbeBrick;
			var go = new GameObject( false, $"light probes {bx} {by} {bz}" ) { Parent = root, LocalPosition = mins + ProbeBrick / 2f };
			var volume = go.AddComponent<LightProbeVolume>();
			volume.Bounds = new BBox( new Vector3( -ProbeBrick / 2f ), new Vector3( ProbeBrick / 2f ) );
			atlas.Add( volume, counts, bricksData[b] );
			go.Enabled = true;
		}
		atlas.Finish();
		_probeTextures.Clear();
		_probeTextures.AddRange( atlas.Textures );
		root.Enabled = true;
		return true;
	}

	/// <summary>One probe seen from <paramref name="position"/> as an ambient cube, scaled like the lightmaps.</summary>
	static void ProbeCube( ReadOnlySpan<byte> probe, Vector3 position, Vector3 skyColor, MapAsset.WorldLight[] worldLights, Func<int, int> resolve, Vector3[] cube )
	{
		Span<float> v = stackalloc float[16];
		for ( var i = 0; i < v.Length; i++ )
			v[i] = BitConverter.ToInt16( probe[(i * 2)..] ) / 8192f;
		var skyDirection = new Vector3( v[12], v[13], v[14] );
		Span<float> sh = stackalloc float[3];
		for ( var face = 0; face < 6; face++ )
		{
			var n = CubeAxes[face];
			for ( var colour = 0; colour < 3; colour++ )
				sh[colour] = MathF.Max( 0, n.x * v[colour * 4] + n.y * v[colour * 4 + 1] + n.z * v[colour * 4 + 2] + v[colour * 4 + 3] );
			cube[face] = (new Vector3( sh[0], sh[1], sh[2] ) + skyColor * SkyVisibility( n, skyDirection )) * LightScale;
		}
		for ( var slot = 0; slot < 4; slot++ )
		{
			var index = BitConverter.ToInt16( probe[(36 + slot * 2)..] );
			var light = index >= 0 ? resolve( index ) : -1;
			if ( light < 0 || probe[32 + slot] == 0 )
				continue;
			var color = LightReaching( worldLights[light], position, out var direction ) * (probe[32 + slot] / 255f * LightScale);
			for ( var face = 0; face < 6; face++ )
				cube[face] += color * MathF.Max( 0, Vector3.Dot( CubeAxes[face], direction ) );
		}
	}

	/// <summary>The game's sky term (see apex_model.shader's SkyVisibility).</summary>
	static float SkyVisibility( Vector3 normal, Vector3 direction )
	{
		var strength2 = direction.LengthSquared;
		var facing = Vector3.Dot( normal, direction ) / MathF.Sqrt( MathF.Max( strength2, 1e-8f ) );
		var side = 0.5f - (0.5f - facing * facing * (1 - strength2) - strength2) * MathF.Max( strength2, 0.88992f );
		return Math.Clamp( (MathF.Max( strength2, MathF.Max( facing, side ) ) + facing) * strength2 * (1 - 0.5f * strength2), 0, 1 );
	}

	/// <summary>
	/// A point or spot light's colour arriving at a point, before the surface's facing: the falloff and cone the shaders'
	/// HardwareLight evaluation gives it (apex_model.shader's WorldLight), and the direction towards the light.
	/// </summary>
	static Vector3 LightReaching( MapAsset.WorldLight light, Vector3 position, out Vector3 direction )
	{
		var toLight = ToVector( light.Origin ) - position;
		var distance2 = toLight.LengthSquared;
		direction = toLight / MathF.Sqrt( MathF.Max( distance2, 1e-6f ) );
		var radius = light.Radius > 0 ? light.Radius : 0;
		var rcp = radius > 0 ? 1 / radius : 0;
		float falloff;
		if ( (light.Flags & 0x20) != 0 )
		{
			var window = MathF.Max( 1 - rcp * rcp * distance2 * (rcp * rcp * distance2), 0 );
			falloff = window * window / (distance2 + 1);
		}
		else
		{
			var x2 = Math.Clamp( MathF.Max( distance2 * rcp * rcp, rcp * rcp ), 0, 1 );
			falloff = 1 + light.Linear * radius * MathF.Sqrt( x2 ) + light.Quadratic * radius * radius * x2;
		}
		if ( light.Type == MapAsset.WorldLightSpot )
		{
			var k = 1 / MathF.Max( light.StopDot - light.StopDot2, 1e-4f );
			var cone = Math.Clamp( -light.StopDot2 * k + Vector3.Dot( -ToVector( light.Normal ) * k, direction ), 0, 1 );
			falloff *= float.Lerp( cone, cone * cone, Math.Clamp( light.Exponent - 1, 0, 1 ) );
		}
		return ToVector( light.Intensity ) * MathF.Max( falloff, 0 );
	}

	/// <summary>
	/// One light probe volume's samples in the layout <see cref="LightProbeVolume"/>'s textures take (Facepunch's
	/// BspProbeTextureData): six ambient cube layers of RGBA16F, four direct-light indices (255 none), and four half-float
	/// strengths (square roots).
	/// </summary>
	sealed class ProbeTextureData
	{
		static readonly int[] HammerSides = [0, 2, 4, 1, 3, 5];
		public byte[] Data { get; }
		readonly int _probes;

		public ProbeTextureData( Vector3Int counts )
		{
			_probes = counts.x * counts.y * counts.z;
			Data = new byte[_probes * 60];
			Data.AsSpan( _probes * 48, _probes * 4 ).Fill( 255 );
		}

		public void Write( int probe, Vector3[] cube, int[] indices, float[] strengths )
		{
			for ( var layer = 0; layer < 6; layer++ )
			{
				var color = cube[HammerSides[layer]];
				var offset = (layer * _probes + probe) * 8;
				WriteHalf( offset, color.x );
				WriteHalf( offset + 2, color.y );
				WriteHalf( offset + 4, color.z );
				WriteHalf( offset + 6, 1 );
			}
			for ( var channel = 0; channel < 4; channel++ )
			{
				var index = indices[channel];
				Data[_probes * 48 + probe * 4 + channel] = index is < 0 or > 254 ? (byte)255 : (byte)index;
				WriteHalf( _probes * 52 + probe * 8 + channel * 2, index < 0 ? 0 : MathF.Sqrt( MathF.Max( strengths[channel], 0 ) ) );
			}
		}

		void WriteHalf( int offset, float value ) =>
			BitConverter.TryWriteBytes( Data.AsSpan( offset, 2 ), (Half)(float.IsNaN( value ) ? 0 : Math.Clamp( value, 0, 65504 )) );
	}

	/// <summary>
	/// Packs probe volumes with matching XY dimensions into three volume textures (Facepunch's BspProbeTextures): all
	/// three share one normalized Z range per volume, with six ambient cube faces per direct-light slice.
	/// </summary>
	sealed class ProbeAtlas( string resourcePrefix )
	{
		const int MaxDepth = 2048;
		readonly record struct Entry( LightProbeVolume Volume, int Depth, byte[] Data );

		sealed class Page
		{
			public readonly List<Entry> Entries = [];
			public int Depth;
		}

		readonly Dictionary<(int Width, int Height), Page> _pages = [];

		/// <summary>The textures made so far.</summary>
		public List<Texture> Textures { get; } = [];

		public void Add( LightProbeVolume volume, Vector3Int counts, ProbeTextureData data )
		{
			var size = (counts.x, counts.y);
			if ( !_pages.TryGetValue( size, out var page ) )
				_pages.Add( size, page = new Page() );
			if ( (page.Depth + counts.z) * 6 > MaxDepth )
				Upload( counts.x, counts.y, page );
			page.Entries.Add( new Entry( volume, counts.z, data.Data ) );
			page.Depth += counts.z;
		}

		public void Finish()
		{
			foreach ( var ((width, height), page) in _pages )
				Upload( width, height, page );
			_pages.Clear();
		}

		void Upload( int width, int height, Page page )
		{
			if ( page.Entries.Count == 0 )
				return;
			var probes = width * height * page.Depth;
			var ambient = new byte[probes * 48];
			var indices = new byte[probes * 4];
			var scalars = new byte[probes * 8];
			var offset = 0;
			foreach ( var entry in page.Entries )
			{
				var count = width * height * entry.Depth;
				entry.Data.AsSpan( 0, count * 48 ).CopyTo( ambient.AsSpan( offset * 48 ) );
				entry.Data.AsSpan( count * 48, count * 4 ).CopyTo( indices.AsSpan( offset * 4 ) );
				entry.Data.AsSpan( count * 52 ).CopyTo( scalars.AsSpan( offset * 8 ) );
				offset += count;
			}
			var light = CreateTexture( width, height, page.Depth * 6, ImageFormat.RGBA16161616F, ambient );
			var lightIndices = CreateTexture( width, height, page.Depth, ImageFormat.RGBA8888, indices );
			var lightScalars = CreateTexture( width, height, page.Depth, ImageFormat.RGBA16161616F, scalars );
			var slice = 0;
			foreach ( var entry in page.Entries )
			{
				entry.Volume.Texture = light;
				entry.Volume.IndicesTexture = lightIndices;
				entry.Volume.ScalarsTexture = lightScalars;
				entry.Volume.AtlasZOffset = (float)slice / page.Depth;
				entry.Volume.AtlasZScale = (float)entry.Depth / page.Depth;
				slice += entry.Depth;
			}
			page.Entries.Clear();
			page.Depth = 0;
		}

		Texture CreateTexture( int width, int height, int depth, ImageFormat format, byte[] data )
		{
			var texture = Texture.CreateVolume( width, height, depth, format ).WithName( $"{resourcePrefix}/probes/atlas_{Textures.Count}" )
				.WithStaticUsage().WithData( data ).Finish();
			Textures.Add( texture );
			return texture;
		}
	}

	// ------------------------------------------------------------------------------------------------------------
	// Environment maps and fog
	// ------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// Realtime environment maps over the map's envmap_volume brushes, which say where they reach and which wins (as
	/// RespawnMapLoader, whose baked cubemaps came back black once the built scene was serialized and reloaded). Apex's
	/// volumes give their box as mins/maxs about their origin; Titanfall 2's *trigger_bounds_mins/maxs are in world space.
	/// </summary>
	static void BuildEnvironmentMaps( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		GameObject root = null;
		foreach ( var volume in entities )
		{
			if ( volume.GetValueOrDefault( "classname" ) != "envmap_volume" )
				continue;
			var origin = ParseVector( volume.GetValueOrDefault( "origin" ) );
			BBox bounds;
			if ( volume.GetValueOrDefault( "mins" ) is { } mins && volume.GetValueOrDefault( "maxs" ) is { } maxs )
				bounds = new BBox( ParseVector( mins ), ParseVector( maxs ) );
			else if ( volume.GetValueOrDefault( "*trigger_bounds_mins" ) is { } worldMins && volume.GetValueOrDefault( "*trigger_bounds_maxs" ) is { } worldMaxs )
				bounds = new BBox( ParseVector( worldMins ) - origin, ParseVector( worldMaxs ) - origin );
			else
				continue;
			root ??= new GameObject( false, "envmap volumes" ) { Parent = world };
			var go = new GameObject( false, volume.GetValueOrDefault( "target" ) is { Length: > 0 } target ? $"envmap {target}" : "envmap" )
			{
				Parent = root,
				WorldPosition = origin,
			};
			var probe = go.AddComponent<EnvmapProbe>();
			probe.Mode = EnvmapProbe.EnvmapProbeMode.Realtime;
			probe.UpdateStrategy = EnvmapProbe.CubemapDynamicUpdate.OnEnabled;
			probe.Bounds = bounds;
			probe.Priority = int.TryParse( volume.GetValueOrDefault( "priority" ), out var priority ) ? Math.Clamp( priority, 0, 100 ) : 0;
			go.Enabled = true;
		}
		if ( root is not null )
			root.Enabled = true;
	}

	/// <summary>
	/// The map's auto exposure and color grading as post process volumes (as the Source mounts build theirs): a scene-wide
	/// one, and one over each exposure_volume brush with the env_exposure it targets. Apex's interiors are lit dimly and
	/// brightened by the exposure, by up to auto_max. The scene-wide one is the last env_exposure no brush targets, master
	/// ones (spawnflag 1) first: Skull Town has two, both master; Thunderdome's isn't marked master.
	/// </summary>
	void BuildExposure( MapAsset bsp, IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		var named = new Dictionary<string, IReadOnlyDictionary<string, string>>( StringComparer.OrdinalIgnoreCase );
		var brushes = new List<IReadOnlyDictionary<string, string>>();
		foreach ( var e in entities )
		{
			var classname = e.GetValueOrDefault( "classname" );
			if ( classname == "exposure_volume" )
				brushes.Add( e );
			else if ( classname == "env_exposure" && e.GetValueOrDefault( "targetname" ) is { Length: > 0 } name )
				named[name] = e;
		}
		var targeted = brushes.Select( b => b.GetValueOrDefault( "target" ) ?? "" ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var exposure = entities.Where( e => e.GetValueOrDefault( "classname" ) == "env_exposure" && !targeted.Contains( e.GetValueOrDefault( "targetname" ) ?? "" )
				&& (IsMaster( e ) || string.IsNullOrEmpty( e.GetValueOrDefault( "targetname" ) )) )
			.OrderBy( IsMaster ).LastOrDefault();

		var grading = FindGrading( entities );
		if ( exposure is not null || grading is not null )
			CreateExposure( world, "exposure", exposure, grading, default, new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite }, 0 );

		var models = brushes.Count > 0 ? bsp?.Models ?? [] : [];
		foreach ( var brush in brushes )
		{
			if ( !named.TryGetValue( brush.GetValueOrDefault( "target" ) ?? "", out var local )
				|| brush.GetValueOrDefault( "model" ) is not { Length: > 1 } model || model[0] != '*'
				|| !int.TryParse( model.AsSpan( 1 ), out var index ) || (uint)index >= (uint)models.Length )
				continue;
			// The brush model's bounds are about the entity's origin. Its shape can be several brushes; this is their box.
			var bounds = new BBox( ToVector( models[index].Mins ), ToVector( models[index].Maxs ) );
			CreateExposure( world, $"exposure {brush["target"]}", local, grading, ParseVector( brush.GetValueOrDefault( "origin" ) ),
				new SceneVolume { Type = SceneVolume.VolumeTypes.Box, Box = bounds }, 1 + (int)EntityNumber( brush, "priority" ) );
		}
	}

	/// <summary>A post process volume with an env_exposure's auto exposure (none when null) and the map's color grading.</summary>
	static void CreateExposure( GameObject world, string name, IReadOnlyDictionary<string, string> exposure, Material grading, Vector3 position, SceneVolume shape, int priority )
	{
		var go = new GameObject( false, name ) { Parent = world, WorldPosition = position, IsStatic = true };
		var volume = go.AddComponent<PostProcessVolume>();
		volume.SceneVolume = shape;
		volume.Priority = priority;
		volume.BlendDistance = 0;
		var tonemapping = go.AddComponent<Tonemapping>();
		tonemapping.Mode = Tonemapping.TonemappingMode.Linear;
		tonemapping.CurveMaterial = grading;
		// The limits are for the game's light, which LightScale scales down: with it divided out, exposed colors are the game's.
		tonemapping.AutoExposureEnabled = true;
		// The game compensates, then limits; the engine limits, then compensates. So its limits have the compensation taken out.
		var compensation = exposure is null ? 0 : EntityStops( exposure, "auto_compensation" );
		var limitScale = MathF.Pow( 2, -compensation ) / LightScale;
		tonemapping.MinimumExposure = (exposure is null ? 1 : EntityNumber( exposure, "auto_min", 1 )) * limitScale;
		tonemapping.MaximumExposure = MathF.Max( tonemapping.MinimumExposure, (exposure is null ? 1 : EntityNumber( exposure, "auto_max", 1 )) * limitScale );
		if ( exposure is not null )
		{
			tonemapping.ExposureCompensation = compensation;
			tonemapping.Rate = EntityNumber( exposure, "auto_speed", 1 );
		}
		go.Enabled = true;
	}

	/// <summary>A number in stops, which some maps write with their unit ("-.5ev").</summary>
	static float EntityStops( IReadOnlyDictionary<string, string> entity, string key )
	{
		var text = (entity.GetValueOrDefault( key ) ?? "").Trim();
		if ( text.EndsWith( "ev", StringComparison.OrdinalIgnoreCase ) )
			text = text[..^2];
		return float.TryParse( text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value ) ? value : 0;
	}

	/// <summary>
	/// The map's color grading, from its map-wide color_correction entity (no falloff distances; the others
	/// are for spots like the victory podium). Null, for the engine's own curve, when it has none.
	/// </summary>
	Material FindGrading( IReadOnlyList<IReadOnlyDictionary<string, string>> entities )
	{
		foreach ( var e in entities )
		{
			if ( e.GetValueOrDefault( "classname" ) == "color_correction" && EntityNumber( e, "minfalloff" ) < 0
				&& EntityNumber( e, "maxfalloff" ) < 0 && e.GetValueOrDefault( "filename" ) is { } file )
				return GradingLoader.Find( Host, file );
		}
		return null;
	}

	/// <summary>
	/// The map's fog from its env_fog_controller. Apex maps carry several (Skull Town: the map's, and one for the victory
	/// podium); the master (spawnflags 1) is the map's, else the one reaching furthest, as RespawnMapLoader picks.
	/// </summary>
	static void BuildFog( IReadOnlyList<IReadOnlyDictionary<string, string>> entities, GameObject world )
	{
		IReadOnlyDictionary<string, string> controller = null;
		foreach ( var e in entities )
		{
			if ( e.GetValueOrDefault( "classname" ) != "env_fog_controller" || EntityNumber( e, "fogenable", 1 ) == 0 )
				continue;
			if ( controller is null || IsMaster( e ) && !IsMaster( controller )
				|| IsMaster( e ) == IsMaster( controller ) && EntityNumber( e, "foghalfdisttop" ) > EntityNumber( controller, "foghalfdisttop" ) )
				controller = e;
		}
		if ( controller is not null )
			CreateFog( controller, world );
	}

	static bool IsMaster( IReadOnlyDictionary<string, string> entity ) => ((int)EntityNumber( entity, "spawnflags" ) & 1) != 0;

	static float EntityNumber( IReadOnlyDictionary<string, string> entity, string key, float fallback = 0 ) =>
		float.TryParse( entity.GetValueOrDefault( key ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value ) ? value : fallback;

	/// <summary>
	/// Approximates Respawn's fog with s&amp;box's gradient fog, as RespawnMapLoader.CreateFog. Respawn's, as its uber
	/// shaders compute it, is exponential (from half distances, denser below fogzbottom than above fogztop), its opacity
	/// multiplied by fogdensity, coloured fogcolor and warming towards fogdircolor in a cone. Here: the density above
	/// fogztop as 1 - 2^(-d / half) approximated by sqrt over three e-folding lengths past fogdistoffset, capped at
	/// fogdensity; the gradient's height term held at full everywhere; and a quarter of the directional colour mixed in, as
	/// the cone covers part of the view. Colours are made linear and scaled like the map's lighting.
	/// </summary>
	static void CreateFog( IReadOnlyDictionary<string, string> entity, GameObject world )
	{
		var go = new GameObject( false, entity.GetValueOrDefault( "targetname" ) ?? "fog" ) { Parent = world, WorldPosition = new Vector3( 0, 0, 1e6f ) };
		var halfTop = EntityNumber( entity, "foghalfdisttop" );
		var color = ParseColor( entity.GetValueOrDefault( "fogcolor" ), EntityNumber( entity, "fogcolorstrength", 1 ) * LightScale );
		var directional = ParseColor( entity.GetValueOrDefault( "fogdircolor" ), EntityNumber( entity, "fogdircolorstrength" ) * LightScale * 0.25f );
#pragma warning disable CS0618 // The gradient fog is legacy, but caps opacity like Respawn's fogdensity.
		var fog = go.AddComponent<GradientFog>();
#pragma warning restore CS0618
		fog.Color = new Color( color.r + directional.r, color.g + directional.g, color.b + directional.b, Math.Clamp( EntityNumber( entity, "fogdensity", 1 ), 0, 1 ) );
		fog.StartDistance = MathF.Max( 0, EntityNumber( entity, "fogdistoffset" ) );
		fog.EndDistance = fog.StartDistance + (halfTop > 0 ? 3 * halfTop / MathF.Log( 2 ) : 1e7f);
		fog.FalloffExponent = 0.5f;
		fog.Height = 1;
		go.Enabled = true;
	}
}
