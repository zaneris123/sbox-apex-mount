using System;
using ApexMount.Formats;

namespace ApexMount;

partial class MapLoader
{
	/// <summary>Turns heights and layers into meshes. <see cref="Build"/> can run on any thread.</summary>
	sealed class TerrainGround
	{
		readonly MapAsset.Terrain _terrain;
		readonly TerrainLayers _layers;
		readonly int _row, _blocks;

		/// <summary>For each block of cells, the step it's solid at and drawn at: 1, 2, 4 or 8 cells, or 0 where there's no terrain.</summary>
		readonly byte[] _solidStep, _drawnStep;

		public TerrainGround( MapAsset.Terrain terrain, TerrainLayers layers )
		{
			_terrain = terrain;
			_layers = layers;
			_row = terrain.Size + 1;
			_blocks = terrain.Size / TerrainBlock;
			_solidStep = new byte[_blocks * _blocks];
			_drawnStep = new byte[_blocks * _blocks];
			Sandbox.Utility.Parallel.For( 0, _blocks, y =>
			{
				for ( var x = 0; x < _blocks; x++ )
				{
					var step = SolidStep( x * TerrainBlock, y * TerrainBlock );
					_solidStep[y * _blocks + x] = step;
					_drawnStep[y * _blocks + x] = step > TerrainFineStep && NeedsFineStep( x * TerrainBlock, y * TerrainBlock ) ? (byte)TerrainFineStep : step;
				}
			} );
		}

		float At( int x, int y ) => _terrain.Heights[y * _row + x];

		/// <summary>The coarsest step that keeps a block within <see cref="TerrainTolerance"/> of its heights.</summary>
		byte SolidStep( int x0, int y0 )
		{
			var some = false;
			var holes = false;
			for ( var y = y0; y <= y0 + TerrainBlock; y++ )
				for ( var x = x0; x <= x0 + TerrainBlock; x++ )
					if ( float.IsNaN( At( x, y ) ) ) holes = true;
					else some = true;
			if ( !some )
				return 0;
			if ( holes )
				return 1;
			for ( var step = TerrainBlock; step > 1; step /= 2 )
				if ( Fits( x0, y0, step ) )
					return (byte)step;
			return 1;
		}

		bool Fits( int x0, int y0, int step )
		{
			for ( var y = y0; y <= y0 + TerrainBlock; y++ )
				for ( var x = x0; x <= x0 + TerrainBlock; x++ )
					if ( MathF.Abs( Stepped( x, y, x0, y0, step ) - At( x, y ) ) > TerrainTolerance )
						return false;
			return true;
		}

		/// <summary>The height at a point when its block only has every step-th one.</summary>
		float Stepped( int x, int y, int x0, int y0, int step )
		{
			int cx = Math.Min( (x - x0) / step * step, TerrainBlock - step ) + x0, cy = Math.Min( (y - y0) / step * step, TerrainBlock - step ) + y0;
			float u = (x - cx) / (float)step, v = (y - cy) / (float)step;
			// As AddQuad splits it, from the first corner to the third.
			float a = At( cx, cy ), b = At( cx + step, cy ), c = At( cx + step, cy + step ), d = At( cx, cy + step );
			return u >= v ? a + (b - a) * u + (c - b) * v : a + (c - d) * u + (d - a) * v;
		}

		/// <summary>Whether part of a block isn't drawn, or it has more grounds than a material can show.</summary>
		bool NeedsFineStep( int x0, int y0 )
		{
			if ( _layers is null )
				return false;
			Span<byte> layers = stackalloc byte[TerrainLayers.MaxPerCell];
			var drawn = 0;
			for ( var y = y0; y < y0 + TerrainBlock; y++ )
				for ( var x = x0; x < x0 + TerrainBlock; x++ )
					if ( _layers.Read( x, y, layers ) > 0 )
						drawn++;
			if ( drawn is not (0 or TerrainBlock * TerrainBlock) )
				return true;
			FindGrounds( x0, y0, TerrainBlock, out var all );
			return !all;
		}

		/// <summary>
		/// The grounds of a square of cells and those around it, which it blends into; the most common when there are more
		/// than a material can show (<paramref name="all"/> is false). <see cref="GroundSet.Empty"/> when it isn't drawn.
		/// </summary>
		GroundSet FindGrounds( int x0, int y0, int step, out bool all )
		{
			const int Most = 32;
			Span<byte> layers = stackalloc byte[TerrainLayers.MaxPerCell], found = stackalloc byte[Most];
			Span<int> cells = stackalloc int[Most];
			var count = 0;
			var drawn = false;
			// Two on the far sides, as the layers' cells fall up to one behind the heights' (TerrainCover.Size)
			for ( var y = y0 - 1; y <= y0 + step + 1; y++ )
				for ( var x = x0 - 1; x <= x0 + step + 1; x++ )
				{
					var has = _layers.Read( x, y, layers );
					drawn |= has > 0 && x >= x0 && y >= y0 && x < x0 + step && y < y0 + step;
					for ( var i = 0; i < has; i++ )
					{
						var at = found[..count].IndexOf( layers[i] );
						if ( at < 0 && count < Most )
							found[at = count++] = layers[i];
						if ( at >= 0 )
							cells[at]++;
					}
				}
			all = count <= GroundSet.Most;
			var grounds = GroundSet.Empty;
			if ( !drawn )
				return grounds;
			for ( ; count > GroundSet.Most; count-- )
			{
				var least = 0;
				for ( var i = 1; i < count; i++ )
					if ( cells[i] < cells[least] )
						least = i;
				(found[least], cells[least]) = (found[count - 1], cells[count - 1]);
			}
			found[..count].Sort();
			for ( var i = 0; i < count; i++ )
				grounds = grounds.With( i, found[i] );
			return grounds;
		}

		/// <summary>
		/// Joins sets of grounds while a material can show them all, so there are fewer meshes: a piece's most common first.
		/// Returns the set each is drawn with.
		/// </summary>
		static Dictionary<GroundSet, GroundSet> Join( Dictionary<GroundSet, int> quads )
		{
			var joined = new List<GroundSet>();
			foreach ( var (set, _) in quads.OrderByDescending( q => q.Key.Count ).ThenByDescending( q => q.Value ).ThenBy( q => q.Key.Packed ) )
			{
				// One that has them all already, else the one that needs the fewest more
				var best = -1;
				var larger = set;
				for ( var i = 0; i < joined.Count; i++ )
					if ( joined[i].TryJoin( set, out var both ) && (best < 0 || both.Count - joined[i].Count < larger.Count - joined[best].Count) )
						(best, larger) = (i, both);
				if ( best < 0 )
					joined.Add( set );
				else
					joined[best] = larger;
			}
			return quads.Keys.ToDictionary( s => s, s => joined.Find( j => j.TryJoin( s, out var both ) && both == j ) );
		}

		public TerrainPart Build( int x0, int y0 )
		{
			var part = new TerrainPart();
			var drawn = new List<(int X, int Y, int Step, GroundSet Grounds)>();
			for ( var y = y0; y < Math.Min( y0 + TerrainChunk, _blocks * TerrainBlock ); y += TerrainBlock )
				for ( var x = x0; x < Math.Min( x0 + TerrainChunk, _blocks * TerrainBlock ); x += TerrainBlock )
				{
					AddSolid( part, x, y );
					FindDrawn( drawn, x, y );
				}
			var count = new Dictionary<GroundSet, int>();
			foreach ( var quad in drawn )
				count[quad.Grounds] = count.GetValueOrDefault( quad.Grounds ) + 1;
			var joined = Join( count );
			foreach ( var quad in drawn )
				AddDrawn( part, quad.X, quad.Y, quad.Step, joined[quad.Grounds] );
			// Done here rather than when it's placed, which is one part at a time on the loading thread.
			foreach ( var mesh in part.Drawn.Values )
				mesh.Bounds = BBox.FromPoints( mesh.Vertices.Select( v => v.Position ) );
			return part;
		}

		void AddSolid( TerrainPart part, int x0, int y0 )
		{
			int step = _solidStep[y0 / TerrainBlock * _blocks + x0 / TerrainBlock];
			if ( step == 0 )
				return;
			Span<(int X, int Y)> corners = stackalloc (int, int)[4];
			Span<float> heights = stackalloc float[4];
			Span<int> index = stackalloc int[4];
			for ( var y = y0; y < y0 + TerrainBlock; y += step )
				for ( var x = x0; x < x0 + TerrainBlock; x += step )
				{
					if ( !GetQuad( x, y, step, _solidStep, corners, heights ) )
						continue;
					// The quads around a corner share its vertex
					for ( var i = 0; i < 4; i++ )
						if ( (index[i] = part.Solid.Find( corners[i] )) < 0 )
							index[i] = part.Solid.Add( corners[i], Position( corners[i], heights[i] ) );
					part.Solid.AddQuad( index );
					// Two triangles
					var surface = MainSurface( x, y, step );
					part.SolidSurfaces.Add( surface );
					part.SolidSurfaces.Add( surface );
				}
		}

		/// <summary>What most of a square of cells is made of.</summary>
		byte MainSurface( int x0, int y0, int step )
		{
			Span<byte> found = stackalloc byte[TerrainBlock * TerrainBlock];
			for ( var y = 0; y < step; y++ )
				_terrain.Surfaces.AsSpan( (y0 + y) * _terrain.Size + x0, step ).CopyTo( found[(y * step)..] );
			found = found[..(step * step)];
			var main = found[0];
			if ( found.IndexOfAnyExcept( main ) < 0 )
				return main;
			var most = 0;
			foreach ( var surface in found )
				if ( found.Count( surface ) is var count && count > most )
					(most, main) = (count, surface);
			return main;
		}

		/// <summary>Lists a block's drawn quads and their grounds.</summary>
		void FindDrawn( List<(int X, int Y, int Step, GroundSet Grounds)> quads, int x0, int y0 )
		{
			int step = _drawnStep[y0 / TerrainBlock * _blocks + x0 / TerrainBlock];
			if ( step == 0 )
				return;
			for ( var y = y0; y < y0 + TerrainBlock; y += step )
				for ( var x = x0; x < x0 + TerrainBlock; x += step )
				{
					var grounds = _layers is null ? GroundSet.Empty : FindGrounds( x, y, step, out _ );
					if ( _layers is null || grounds != GroundSet.Empty )
						quads.Add( (x, y, step, grounds) );
				}
		}

		void AddDrawn( TerrainPart part, int x, int y, int step, GroundSet grounds )
		{
			Span<(int X, int Y)> corners = stackalloc (int, int)[4];
			Span<float> heights = stackalloc float[4];
			Span<int> index = stackalloc int[4];
			if ( !GetQuad( x, y, step, _drawnStep, corners, heights ) )
				return;
			if ( !part.Drawn.TryGetValue( grounds, out var mesh ) )
				part.Drawn[grounds] = mesh = new TerrainMesh<TerrainVertex>();
			for ( var i = 0; i < 4; i++ )
				if ( (index[i] = mesh.Find( corners[i] )) < 0 )
					index[i] = mesh.Add( corners[i], Dress( Position( corners[i], heights[i] ), corners[i] ) );
			mesh.AddQuad( index );
		}

		/// <summary>A quad's corners, counter-clockwise seen from above, and their heights. False when there's a hole in it.</summary>
		bool GetQuad( int x, int y, int step, byte[] steps, Span<(int X, int Y)> corners, Span<float> heights )
		{
			corners[0] = (x, y);
			corners[1] = (x + step, y);
			corners[2] = (x + step, y + step);
			corners[3] = (x, y + step);
			for ( var i = 0; i < 4; i++ )
				if ( float.IsNaN( heights[i] = Height( corners[i].X, corners[i].Y, steps ) ) )
					return false;
			return true;
		}

		Vector3 Position( (int X, int Y) corner, float height ) =>
			new( _terrain.Origin.X + corner.X * _terrain.CellX, _terrain.Origin.Y + corner.Y * _terrain.CellY, height );

		/// <summary>A corner's height. On a block's edge it follows the coarser of the blocks that share it, so they meet without a crack.</summary>
		float Height( int x, int y, byte[] steps )
		{
			bool edgeX = x % TerrainBlock == 0, edgeY = y % TerrainBlock == 0;
			if ( edgeX == edgeY )
				return At( x, y );
			int Step( int bx, int by ) => bx >= 0 && by >= 0 && bx < _blocks && by < _blocks ? steps[by * _blocks + bx] : 0;
			int blockX = x / TerrainBlock, blockY = y / TerrainBlock;
			var step = edgeX ? Math.Max( Step( blockX, blockY ), Step( blockX - 1, blockY ) ) : Math.Max( Step( blockX, blockY ), Step( blockX, blockY - 1 ) );
			var along = (edgeX ? y : x) % Math.Max( step, 1 );
			if ( along == 0 )
				return At( x, y );
			var (from, to) = edgeX ? (At( x, y - along ), At( x, y - along + step )) : (At( x - along, y ), At( x - along + step, y ));
			return from + (to - from) * along / step;
		}

		TerrainVertex Dress( Vector3 position, (int X, int Y) at )
		{
			float Near( int x, int y, float fallback ) => x < 0 || y < 0 || x > _terrain.Size || y > _terrain.Size || float.IsNaN( At( x, y ) ) ? fallback : At( x, y );
			var z = position.z;
			var normal = new Vector3( (Near( at.X - 1, at.Y, z ) - Near( at.X + 1, at.Y, z )) / (2 * _terrain.CellX),
				(Near( at.X, at.Y - 1, z ) - Near( at.X, at.Y + 1, z )) / (2 * _terrain.CellY), 1 ).Normal;
			return new TerrainVertex
			{
				Position = position,
				Normal = normal,
				Tangent = new Vector4( (Vector3.Forward - normal * normal.x).Normal, -1 ),
				// Where the game samples every layer
				TexCoord0 = new Vector2( position.x, -position.y ) / TerrainMaterials.TileUnits,
			};
		}
	}
}
