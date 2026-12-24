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
					_drawnStep[y * _blocks + x] = step > TerrainBlendStep && LayersMeet( x * TerrainBlock, y * TerrainBlock ) ? (byte)TerrainBlendStep : step;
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

		/// <summary>Whether a block, or the cells around it, have more than one layer between them.</summary>
		bool LayersMeet( int x0, int y0 )
		{
			if ( _layers is null )
				return false;
			Span<byte> layers = stackalloc byte[TerrainLayers.MaxPerCell];
			var first = -1;
			for ( var y = y0 - 1; y <= y0 + TerrainBlock; y++ )
				for ( var x = x0 - 1; x <= x0 + TerrainBlock; x++ )
				{
					var count = _layers.Read( x, y, layers );
					var layer = count == 0 ? 255 : layers[0];
					if ( first < 0 )
						first = layer;
					if ( count > 1 || layer != first )
						return true;
				}
			return false;
		}

		public TerrainPart Build( int x0, int y0 )
		{
			var part = new TerrainPart();
			for ( var y = y0; y < Math.Min( y0 + TerrainChunk, _blocks * TerrainBlock ); y += TerrainBlock )
				for ( var x = x0; x < Math.Min( x0 + TerrainChunk, _blocks * TerrainBlock ); x += TerrainBlock )
				{
					AddBlock( part, x, y, _solidStep, false );
					AddBlock( part, x, y, _drawnStep, true );
				}
			return part;
		}

		void AddBlock( TerrainPart part, int x0, int y0, byte[] steps, bool drawn )
		{
			int step = steps[y0 / TerrainBlock * _blocks + x0 / TerrainBlock];
			if ( step == 0 )
				return;
			Span<(int X, int Y)> corners = stackalloc (int, int)[4];
			Span<Vertex> vertices = new Vertex[4];
			Span<float> weights = stackalloc float[4 * 256];
			for ( var y = y0; y < y0 + TerrainBlock; y += step )
				for ( var x = x0; x < x0 + TerrainBlock; x += step )
				{
					corners[0] = (x, y);
					corners[1] = (x + step, y);
					corners[2] = (x + step, y + step);
					corners[3] = (x, y + step);
					var whole = true;
					for ( var i = 0; i < 4 && whole; i++ )
					{
						var z = Height( corners[i].X, corners[i].Y, steps );
						whole = !float.IsNaN( z );
						vertices[i].Position = new Vector3( _terrain.Origin.X + corners[i].X * _terrain.CellX, _terrain.Origin.Y + corners[i].Y * _terrain.CellY, z );
					}
					if ( !whole )
						continue;
					if ( !drawn )
						part.Solid.AddQuad( corners, vertices );
					else if ( PickLayers( corners, step, weights, out var a, out var b ) )
					{
						for ( var i = 0; i < 4; i++ )
							Dress( ref vertices[i], corners[i], a == b ? 0 : weights[i * 256 + b] / MathF.Max( weights[i * 256 + a] + weights[i * 256 + b], 1e-6f ) );
						if ( !part.Drawn.TryGetValue( (a, b), out var mesh ) )
							part.Drawn[(a, b)] = mesh = new TerrainMesh();
						mesh.AddQuad( corners, vertices );
					}
				}
		}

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

		/// <summary>
		/// The two layers a quad shows most of, in number order, with each corner's share of every layer in
		/// <paramref name="weights"/> (256 a corner). False when it isn't drawn. The game's own weights are in a texture whose
		/// order isn't known, so a corner takes its share from the cells around it.
		/// </summary>
		bool PickLayers( ReadOnlySpan<(int X, int Y)> corners, int step, Span<float> weights, out byte a, out byte b )
		{
			a = b = 0;
			if ( _layers is null )
				return true;
			Span<byte> layers = stackalloc byte[TerrainLayers.MaxPerCell];
			var drawn = false;
			for ( var y = corners[0].Y; y < corners[0].Y + step && !drawn; y++ )
				for ( var x = corners[0].X; x < corners[0].X + step && !drawn; x++ )
					drawn = _layers.Read( x, y, layers ) > 0;
			if ( !drawn )
				return false;

			weights.Clear();
			Span<float> total = stackalloc float[256];
			total.Clear();
			for ( var i = 0; i < 4; i++ )
				for ( var cell = 0; cell < 4; cell++ )
				{
					var count = _layers.Read( corners[i].X - (cell & 1), corners[i].Y - (cell >> 1), layers );
					for ( var k = 0; k < count; k++ )
					{
						weights[i * 256 + layers[k]] += 1f / count;
						total[layers[k]] += 1f / count;
					}
				}
			int first = 0, second = -1;
			for ( var i = 1; i < 256; i++ )
				if ( total[i] > total[first] ) (first, second) = (i, first);
				else if ( total[i] > 0 && (second < 0 || total[i] > total[second]) ) second = i;
			if ( second < 0 || total[second] <= 0 )
				second = first;
			(a, b) = ((byte)Math.Min( first, second ), (byte)Math.Max( first, second ));
			return true;
		}

		/// <summary>The rest of a drawn vertex. The second layer's share goes in its alpha, as Apex's blended meshes have it.</summary>
		void Dress( ref Vertex vertex, (int X, int Y) at, float second )
		{
			float Near( int x, int y, float fallback ) => x < 0 || y < 0 || x > _terrain.Size || y > _terrain.Size || float.IsNaN( At( x, y ) ) ? fallback : At( x, y );
			var z = vertex.Position.z;
			var normal = new Vector3( (Near( at.X - 1, at.Y, z ) - Near( at.X + 1, at.Y, z )) / (2 * _terrain.CellX),
				(Near( at.X, at.Y - 1, z ) - Near( at.X, at.Y + 1, z )) / (2 * _terrain.CellY), 1 ).Normal;
			vertex.Normal = normal;
			vertex.Tangent = new Vector4( (Vector3.Forward - normal * normal.x).Normal, -1 );
			// The layers' materials take the world position; this is the same for one that would rather have a UV.
			vertex.TexCoord0 = new Vector4( vertex.Position.x / 256, -vertex.Position.y / 256, 0, 0 );
			vertex.Color = new Color32( 255, 255, 255, (byte)MathF.Round( Math.Clamp( second, 0, 1 ) * 255 ) );
		}
	}
}
