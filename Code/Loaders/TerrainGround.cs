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

		/// <summary>How much of each layer the four corners of a quad have, and all of them together.</summary>
		sealed class LayerShares
		{
			readonly float[] _corners = new float[4 * 256], _total = new float[256];
			/// <summary>A bit for each layer that has a share: only those are looked at and cleared, not all 256.</summary>
			readonly ulong[] _used = new ulong[4];

			public float Of( int corner, int layer ) => _corners[corner * 256 + layer];

			public void Clear()
			{
				for ( var layer = Next( 0 ); layer < 256; layer = Next( layer + 1 ) )
				{
					_total[layer] = 0;
					for ( var corner = 0; corner < 4; corner++ )
						_corners[corner * 256 + layer] = 0;
				}
				Array.Clear( _used );
			}

			public void Add( int corner, int layer, float share )
			{
				_corners[corner * 256 + layer] += share;
				_total[layer] += share;
				_used[layer >> 6] |= 1UL << (layer & 63);
			}

			/// <summary>The first layer from this one up that has a share, or 256.</summary>
			int Next( int layer )
			{
				for ( ; layer < 256; layer = (layer | 63) + 1 )
					if ( _used[layer >> 6] >> (layer & 63) is var rest and not 0 )
						return layer + System.Numerics.BitOperations.TrailingZeroCount( rest );
				return 256;
			}

			/// <summary>The two layers with the largest shares; the same one twice when there's only one.</summary>
			public (int First, int Second) Largest()
			{
				int first = 0, second = -1;
				for ( var i = Next( 1 ); i < 256; i = Next( i + 1 ) )
					if ( _total[i] > _total[first] ) (first, second) = (i, first);
					else if ( second < 0 || _total[i] > _total[second] ) second = i;
				return (first, second < 0 || _total[second] <= 0 ? first : second);
			}
		}

		public TerrainPart Build( int x0, int y0 )
		{
			var part = new TerrainPart();
			var shares = new LayerShares();
			for ( var y = y0; y < Math.Min( y0 + TerrainChunk, _blocks * TerrainBlock ); y += TerrainBlock )
				for ( var x = x0; x < Math.Min( x0 + TerrainChunk, _blocks * TerrainBlock ); x += TerrainBlock )
				{
					AddBlock( part, x, y, _solidStep, null );
					AddBlock( part, x, y, _drawnStep, shares );
				}
			// Done here rather than when it's placed, which is one part at a time on the loading thread.
			foreach ( var mesh in part.Drawn.Values )
				mesh.Bounds = BBox.FromPoints( mesh.Vertices.Select( v => v.Position ) );
			return part;
		}

		/// <param name="shares">Null for what's solid, else it's drawn and this is room to work out its layers in.</param>
		void AddBlock( TerrainPart part, int x0, int y0, byte[] steps, LayerShares shares )
		{
			int step = steps[y0 / TerrainBlock * _blocks + x0 / TerrainBlock];
			if ( step == 0 )
				return;
			Span<(int X, int Y)> corners = stackalloc (int, int)[4];
			Span<float> heights = stackalloc float[4];
			Span<int> index = stackalloc int[4];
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
						heights[i] = Height( corners[i].X, corners[i].Y, steps );
						whole = !float.IsNaN( heights[i] );
					}
					if ( !whole )
						continue;

					// The quads around a corner share its vertex
					if ( shares is null )
					{
						for ( var i = 0; i < 4; i++ )
							if ( (index[i] = part.Solid.Find( corners[i] )) < 0 )
								index[i] = part.Solid.Add( corners[i], Position( corners[i], heights[i] ) );
						part.Solid.AddQuad( index );
						continue;
					}
					if ( !PickLayers( corners, step, shares, out var a, out var b ) )
						continue;
					if ( !part.Drawn.TryGetValue( (a, b), out var mesh ) )
						part.Drawn[(a, b)] = mesh = new TerrainMesh<TerrainVertex>();
					for ( var i = 0; i < 4; i++ )
						if ( (index[i] = mesh.Find( corners[i] )) < 0 )
							index[i] = mesh.Add( corners[i], Dress( Position( corners[i], heights[i] ), corners[i],
								a == b ? 0 : shares.Of( i, b ) / MathF.Max( shares.Of( i, a ) + shares.Of( i, b ), 1e-6f ) ) );
					mesh.AddQuad( index );
				}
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

		/// <summary>
		/// The two layers a quad shows most of, in number order, with each corner's share of every layer in
		/// <paramref name="shares"/>. False when it isn't drawn. The game's own weights are in a texture whose
		/// order isn't known, so a corner takes its share from the cells around it.
		/// </summary>
		bool PickLayers( ReadOnlySpan<(int X, int Y)> corners, int step, LayerShares shares, out byte a, out byte b )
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

			shares.Clear();
			for ( var i = 0; i < 4; i++ )
				for ( var cell = 0; cell < 4; cell++ )
				{
					var count = _layers.Read( corners[i].X - (cell & 1), corners[i].Y - (cell >> 1), layers );
					for ( var k = 0; k < count; k++ )
						shares.Add( i, layers[k], 1f / count );
				}
			var (first, second) = shares.Largest();
			(a, b) = ((byte)Math.Min( first, second ), (byte)Math.Max( first, second ));
			return true;
		}

		/// <summary>A drawn vertex. The second layer's share goes in its alpha, as Apex's blended meshes have it.</summary>
		TerrainVertex Dress( Vector3 position, (int X, int Y) at, float second )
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
				// The layers' materials take the world position; this is the same for one that would rather have a UV.
				TexCoord0 = new Vector2( position.x / 256, -position.y / 256 ),
				// The second layer's share
				Color = new Color32( 255, 255, 255, (byte)MathF.Round( Math.Clamp( second, 0, 1 ) * 255 ) ),
			};
		}
	}
}
