using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A map's light probes as native light probe volumes, and the sun set up for them.
/// </summary>
partial class MapLoader
{
	/// <summary>
	/// The light probe volumes' atlas textures. The built scene is saved to its scene file and its volumes find these again
	/// by name when it's opened, which only works while they're alive: nothing else holds them (the lightmaps are held by
	/// the world's materials), so the loader keeps them until it builds the map again.
	/// </summary>
	readonly List<Texture> _probeTextures = [];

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
	/// 2048-unit bricks wherever the map has probes, joined into larger boxes where they adjoin, each an 8x8x8 grid taking
	/// the probe of its nearest sample point (the game looks probes up by Voronoi cell), lit as the model shaders light a probe: bounce SH, the sky, and its static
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
		var points = new ProbePoints( refs );

		var atlas = new ProbeAtlas( $"apex/maps/{MapName}" );
		var root = new GameObject( false, "light probe volumes" ) { Parent = world };
		// The sun is indexed light 0 (ConfigureSunForProbes). The game's model shaders light a model with the sun whenever
		// its probe's sun visibility (skyDirSunVis.w) is above zero, shadowed by the cascades, and only use that visibility
		// past the last cascade. Probes store it as 8192 (lit) or small (shadowed, gate still open), so in cascade range
		// every probe gets the whole sun and the cascades decide.
		int[] sunLight = [0, -1, -1, -1];
		var boxes = ProbeBoxes( points.Bricks );
		var boxData = boxes.Select( box => new ProbeTextureData( box.Size * ProbeCells ) ).ToArray();
		var brickList = boxes.SelectMany( ( box, index ) => box.Bricks().Select( brick => (Brick: brick, Box: index) ) ).ToArray();
		Sandbox.Utility.Parallel.For( 0, brickList.Length, b =>
		{
			var (brick, boxIndex) = brickList[b];
			var mins = new Vector3( brick.X, brick.Y, brick.Z ) * ProbeBrick;
			var window = points.Window( brick );
			var (boxMins, boxSize) = boxes[boxIndex];
			var data = boxData[boxIndex];
			// The brick's first probe in its box, and how far apart the box's rows and layers are
			var row = boxSize.x * ProbeCells;
			var layer = row * boxSize.y * ProbeCells;
			var first = (brick.X - boxMins.x + row * (brick.Y - boxMins.y) + layer * (brick.Z - boxMins.z)) * ProbeCells;
			var cube = new Vector3[6];
			var sunStrength = new float[4];
			for ( var z = 0; z < ProbeCells; z++ )
				for ( var y = 0; y < ProbeCells; y++ )
					for ( var x = 0; x < ProbeCells; x++ )
					{
						var position = mins + new Vector3( x + 0.5f, y + 0.5f, z + 0.5f ) * ProbeHashCell;
						Array.Clear( cube );
						sunStrength[0] = 1;
						if ( points.Nearest( window, x + ProbeSearch, y + ProbeSearch, z + ProbeSearch, position ) is var nearest and >= 0 )
						{
							var probe = probes.AsSpan( refs[nearest].Probe * MapAsset.LightProbeSize, MapAsset.LightProbeSize );
							ProbeCube( probe, position, skyColor, worldLights, resolve, cube );
							sunStrength[0] = BitConverter.ToInt16( probe[30..] ) > 0 ? 1 : 0;
						}
						data.Write( first + x + row * y + layer * z, cube, sunLight, sunStrength );
					}
		} );
		for ( var b = 0; b < boxes.Count; b++ )
		{
			var (mins, size) = boxes[b];
			var extents = new Vector3( size.x, size.y, size.z ) * (ProbeBrick / 2f);
			var go = new GameObject( false, $"light probes {mins.x} {mins.y} {mins.z}" ) { Parent = root, LocalPosition = new Vector3( mins.x, mins.y, mins.z ) * ProbeBrick + extents };
			var volume = go.AddComponent<LightProbeVolume>();
			volume.Bounds = new BBox( -extents, extents );
			atlas.Add( volume, size * ProbeCells, boxData[b] );
			go.Enabled = true;
		}
		atlas.Finish();
		_probeTextures.Clear();
		_probeTextures.AddRange( atlas.Textures );
		root.Enabled = true;
		return true;
	}

	/// <summary>Bricks filling a box: its first, and how many there are each way.</summary>
	readonly record struct ProbeBox( Vector3Int Mins, Vector3Int Size )
	{
		public IEnumerable<(int X, int Y, int Z)> Bricks()
		{
			for ( var z = 0; z < Size.z; z++ )
				for ( var y = 0; y < Size.y; y++ )
					for ( var x = 0; x < Size.x; x++ )
						yield return (Mins.x + x, Mins.y + y, Mins.z + z);
		}
	}

	/// <summary>
	/// The bricks joined into as few boxes as a greedy pass finds, without taking in any place that has no brick. The
	/// renderer looks through every volume for each object, and only draws objects lit by the same one together.
	/// </summary>
	static List<ProbeBox> ProbeBoxes( IEnumerable<(int X, int Y, int Z)> bricks )
	{
		var left = bricks.ToHashSet();
		var boxes = new List<ProbeBox>();
		foreach ( var (x, y, z) in left.OrderBy( b => b.Z ).ThenBy( b => b.Y ).ThenBy( b => b.X ).ToArray() )
		{
			if ( !left.Contains( (x, y, z) ) )
				continue;
			var box = new ProbeBox( new Vector3Int( x, y, z ), new Vector3Int( 1, 1, 1 ) );
			// Grows a brick at a time each way in turn, so it stays compact
			for ( var grew = true; grew; )
			{
				grew = false;
				foreach ( var step in new[] { new Vector3Int( 1, 0, 0 ), new Vector3Int( 0, 1, 0 ), new Vector3Int( 0, 0, 1 ) } )
				{
					var larger = box with { Size = box.Size + step };
					if ( larger.Size.z * ProbeCells > ProbeAtlas.MaxVolumeDepth || !larger.Bricks().All( left.Contains ) )
						continue;
					box = larger;
					grew = true;
				}
			}
			left.ExceptWith( box.Bricks() );
			boxes.Add( box );
		}
		return boxes;
	}

	/// <summary>The map's probe sample points, for finding the one nearest a position. Lookups are thread-safe.</summary>
	sealed class ProbePoints
	{
		readonly List<(Vector3 Position, int Probe)> _points;
		readonly Dictionary<(int, int, int), List<int>> _cells = [];

		/// <summary>The bricks that have sample points in them.</summary>
		public HashSet<(int X, int Y, int Z)> Bricks { get; } = [];

		public ProbePoints( List<(Vector3 Position, int Probe)> points )
		{
			_points = points;
			for ( var i = 0; i < points.Count; i++ )
			{
				var key = Key( points[i].Position, ProbeHashCell );
				if ( !_cells.TryGetValue( key, out var list ) )
					_cells[key] = list = [];
				list.Add( i );
				Bricks.Add( Key( points[i].Position, ProbeBrick ) );
			}
		}

		static (int, int, int) Key( Vector3 p, float size ) => ((int)MathF.Floor( p.x / size ), (int)MathF.Floor( p.y / size ), (int)MathF.Floor( p.z / size ));

		/// <summary>The sample points in and around a brick, by hash cell: one lookup each, as the brick's probes search the same cells.</summary>
		public List<int>[] Window( (int X, int Y, int Z) brick )
		{
			var window = new List<int>[ProbeWindow * ProbeWindow * ProbeWindow];
			for ( var z = 0; z < ProbeWindow; z++ )
				for ( var y = 0; y < ProbeWindow; y++ )
					for ( var x = 0; x < ProbeWindow; x++ )
						window[x + ProbeWindow * (y + ProbeWindow * z)] = _cells.GetValueOrDefault(
							(brick.X * ProbeCells + x - ProbeSearch, brick.Y * ProbeCells + y - ProbeSearch, brick.Z * ProbeCells + z - ProbeSearch) );
			return window;
		}

		/// <summary>The index of the sample point nearest a position in cell (cx, cy, cz) of a window, or -1.</summary>
		public int Nearest( List<int>[] window, int cx, int cy, int cz, Vector3 position )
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
								var distance = _points[i].Position.DistanceSquared( position );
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
}
