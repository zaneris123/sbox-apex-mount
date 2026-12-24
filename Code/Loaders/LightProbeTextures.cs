using System;

namespace ApexMount;

/// <summary>
/// One light probe volume's samples in the layout <see cref="LightProbeVolume"/>'s textures take (Facepunch's
/// BspProbeTextureData): six ambient cube layers of RGBA16F, four direct-light indices (255 none), and four half-float
/// strengths (square roots).
/// </summary>
internal sealed class ProbeTextureData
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
internal sealed class ProbeAtlas( string resourcePrefix )
{
	const int MaxDepth = 2048;
	/// <summary>The most probes a volume can have in z: an atlas has six slices for each.</summary>
	public const int MaxVolumeDepth = MaxDepth / 6;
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
