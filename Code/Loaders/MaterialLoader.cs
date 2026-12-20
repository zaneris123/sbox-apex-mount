using System;
using ApexMount.Formats;
using ApexMount.Textures;

namespace ApexMount;

/// <summary>
/// A listed "matl" asset (see <see cref="MaterialRegistration"/>). Holds only its pak and GUID until it's loaded. The
/// material itself is built and cached by <see cref="GameMount.GetMaterial(ulong)"/>, which models use too, so both get the
/// same instance. Opening the pak first indexes it: small paks are closed after registration, or never opened when their
/// entries came from the cache.
/// </summary>
internal sealed class MaterialLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		Host.GetPak( pakName );
		var material = Host.GetMaterial( guid );
		if ( material is null || material == ErrorMaterial )
			throw new InvalidDataException( $"Material {guid:X16} in {pakName} could not be loaded." );
		return material;
	}

	/// <summary>
	/// s&amp;box's standard lit shader. The Source mount's own (shaders/source1/pbr.shader, and r2_model.shader for Titanfall 2's
	/// RPak materials) ship with that mount's assets and aren't available to other mounts, so this is the engine's equivalent.
	/// </summary>
	internal const string ShaderPath = "shaders/complex.shader";

	/// <summary>Roughness where a material has no roughness or gloss texture.</summary>
	internal const float DefaultRoughness = 0.6f;

	/// <summary>
	/// Whether the normal map's green channel is flipped on the way in. Respawn's normal maps are Source's (DirectX) convention;
	/// unverified against s&amp;box's, so it's a switch: check a model with a strong bevel under a moving light.
	/// </summary>
	internal static bool FlipNormalGreen { get; set; }

	/// <summary>Whether materials share packed textures with the same sources (see PackCache). Off makes each its own.</summary>
	internal static bool SharePacked { get; set; } = true;

	/// <summary>The largest normal/roughness texture packed on the CPU; larger ones use a smaller mip.</summary>
	const int MaxPackedSize = 1024;

	/// <summary>The engine's error material, for slots that can't be resolved.</summary>
	internal static Material ErrorMaterial => Material.Load( "materials/error.vmat" );

	/// <summary>
	/// Builds the material: albedo in g_tColor, and the normal and roughness packed into g_tNormal the way complex.shader
	/// reads it (a hemi-octahedral normal in rg, roughness in b; complex.shader has no separate roughness texture at run time).
	/// </summary>
	internal static Material Create( GameMount mount, IMaterialSource source, string name ) =>
		Finish( mount, Prepare( mount, source, name ), name );

	/// <summary>
	/// A packed texture's identity: what it's made from. Materials often share a normal + roughness pair or a spec + albedo
	/// pair, so packed textures are made once per key and shared (the CPU work and the GPU texture).
	/// </summary>
	internal readonly record struct PackKey( bool IsColor, ulong First, ulong Second, int Flags );

	/// <summary>
	/// Pixel data packed on the CPU: RGBA8, its mip chain smallest first, and for spec conversion the material's metalness.
	/// <see cref="Data"/> is null when the texture for <see cref="Key"/> was already uploaded (see <see cref="Finish"/>).
	/// </summary>
	internal sealed record Packed( PackKey Key, byte[] Data, int Width, int Height, int Mips, float Metalness )
	{
		/// <summary>The shared GPU texture, when it was already uploaded (held here so it stays alive until used).</summary>
		public Texture Uploaded { get; init; }
	}

	/// <summary>A material's CPU work, done: safe to run on any thread, so a map can prepare its materials in parallel.</summary>
	internal sealed record Prepared( IMaterialSource Source, Packed Color, Packed Normal, float Metalness );

	/// <summary>
	/// The CPU half of building a material: decodes and packs its textures (spec to metal, normal + roughness), and reads
	/// the textures it binds as they are (albedo, AO) so <see cref="Finish"/> only uploads them. Thread-safe.
	/// </summary>
	internal static Prepared Prepare( GameMount mount, IMaterialSource source, string name )
	{
		var cache = PackCache.For( mount );

		// Respawn's materials are specular/gloss; complex.shader is metal/roughness. Where the spec map is bright or coloured
		// (a metal), its colour becomes the base colour, and the material's average metal amount becomes g_flMetalness.
		Packed color = null;
		var cutout = source.AlphaTestReference is > 0 and < 1;
		if ( (cutout || source.IsTranslucent) && source.OpacityGuid != 0 && source.AlbedoGuid != 0 )
		{
			// A cut-out or glass with its own mask: albedo with the mask as alpha (no spec conversion; the mask matters more).
			using ( LoadStats.Measure( "pack albedo+opacity" ) )
				color = cache.Get( new PackKey( true, source.AlbedoGuid, source.OpacityGuid, 4 ),
					k => PackAlbedoOpacity( mount, k, name ) );
		}
		if ( color is null && source.SpecularGuid != 0 && !source.IsHair )
		{
			using ( LoadStats.Measure( "spec convert" ) )
				color = cache.Get( new PackKey( true, source.SpecularGuid, source.AlbedoGuid, 0 ),
					k => ConvertSpecular( mount, k, name ) );
		}
		if ( color is null && source.AlbedoGuid != 0 )
			mount.PrefetchTexture( source.AlbedoGuid );
		if ( source.AmbientOcclusionGuid != 0 )
			mount.PrefetchTexture( source.AmbientOcclusionGuid );

		Packed normal = null;
		if ( source.NormalGuid != 0 || source.RoughnessOrGlossGuid != 0 )
		{
			using ( LoadStats.Measure( "pack normal+rough" ) )
				normal = cache.Get( new PackKey( false, source.NormalGuid, source.RoughnessOrGlossGuid, (source.IsGloss ? 1 : 0) | (FlipNormalGreen ? 2 : 0) ),
					k => PackNormalRoughness( mount, k, name ) );
		}
		return new Prepared( source, color, normal, color?.Metalness ?? 0 );
	}

	/// <summary>
	/// The GPU half: creates the material and uploads its textures. Albedo in g_tColor, and the normal and roughness packed
	/// into g_tNormal the way complex.shader reads it (a hemi-octahedral normal in rg, roughness in b).
	/// </summary>
	internal static Material Finish( GameMount mount, Prepared prepared, string name )
	{
		var source = prepared.Source;
		var material = Material.Create( name, ShaderPath, false );
		// The shader name only resolves once the shader is loaded; the Shader overload loads it.
		material ??= Material.Create( name, Shader.Load( ShaderPath ), false );
		if ( material is null || !material.IsValid )
			throw new InvalidOperationException( $"{name}: could not create a material with {ShaderPath}." );

		var cache = PackCache.For( mount );
		var albedo = prepared.Color is not null ? cache.Upload( prepared.Color, $"{name}_color" ) : null;
		albedo ??= source.AlbedoGuid != 0 ? mount.GetTexture( source.AlbedoGuid ) : null;
		material.Set( "g_tColor", albedo ?? Texture.White );

		var normal = prepared.Normal is not null ? cache.Upload( prepared.Normal, $"{name}_normal_roughness" ) : null;
		material.Set( "g_tNormal", normal ?? FlatNormal( DefaultRoughness ) );
		material.Set( "g_flMetalness", prepared.Metalness );

		// complex.shader always samples g_tAmbientOcclusion (by default on the second UV set, which these meshes don't have),
		// and an unset texture is the engine's checker: ambient light then comes out in black squares. Respawn's AO map
		// (BC4, red channel, first UV set) where the material has one, else white (no AO).
		var ao = source.AmbientOcclusionGuid != 0 ? mount.GetTexture( source.AmbientOcclusionGuid ) : null;
		material.Set( "g_tAmbientOcclusion", ao ?? Texture.White );
		material.Set( "g_bUseSecondaryUvForAmbientOcclusion", false );

		// Cut-out materials (foliage, fences, chain link): the albedo's alpha is the mask, tested against Respawn's cutoff.
		if ( source.AlphaTestReference is > 0 and < 1 )
		{
			material.Set( "F_ALPHA_TEST", 1 );
			material.Set( "g_flAlphaTestReference", source.AlphaTestReference );
		}
		// Glass and decals: blended, opacity = the mask (packed into the albedo's alpha above) or the albedo's own alpha,
		// scaled by c_opacity.
		else if ( source.IsTranslucent )
		{
			material.Set( "F_TRANSLUCENT", 1 );
			material.Set( "g_flOpacityScale", Math.Clamp( source.Opacity, 0, 1 ) );
		}
		// Cloth, tarps, foliage and thin panels have one layer of triangles and are drawn from both sides.
		if ( source.IsTwoSided )
			material.Set( "F_RENDER_BACKFACES", 1 );
		return material;
	}

	/// <summary>
	/// Packed textures shared between materials, for one mount. CPU results are kept from when the first material makes
	/// them until one is uploaded (so a map's parallel prefetch makes each once); the uploaded textures are kept as the
	/// mount keeps its other textures: weakly, so they're freed once no material uses them.
	/// </summary>
	sealed class PackCache
	{
		static readonly object gate = new();
		static PackCache current;

		readonly GameMount mount;
		readonly System.Collections.Concurrent.ConcurrentDictionary<PackKey, Lazy<Packed>> cpu = new();
		// Weak, like the mount's other built resources: a shared texture is freed once no material uses it.
		readonly System.Collections.Concurrent.ConcurrentDictionary<PackKey, (WeakReference<Texture> Texture, Packed Packed)> gpu = new();

		PackCache( GameMount mount ) => this.mount = mount;

		/// <summary>Forgets this mount's cache (the mount is shutting down).</summary>
		public static void Release( GameMount mount )
		{
			lock ( gate )
			{
				if ( current is not null && current.mount == mount )
					current = null;
			}
		}

		/// <summary>The cache for this mount; a new mount (a remount) starts a new one.</summary>
		public static PackCache For( GameMount mount )
		{
			lock ( gate )
			{
				if ( current is null || current.mount != mount )
					current = new PackCache( mount );
				return current;
			}
		}

		/// <summary>The packed texture for a key, made once (null results too). Without pixels if it's uploaded already.</summary>
		public Packed Get( PackKey key, Func<PackKey, Packed> make )
		{
			if ( !SharePacked )
				return make( key );
			if ( gpu.TryGetValue( key, out var done ) && done.Texture.TryGetTarget( out var alive ) && alive.IsValid )
				return done.Packed with { Uploaded = alive };
			return cpu.GetOrAdd( key, k => new Lazy<Packed>( () => make( k ) ) ).Value;
		}

		/// <summary>The packed texture on the GPU: uploaded on first use, then shared. Main thread.</summary>
		public Texture Upload( Packed packed, string name )
		{
			if ( packed.Uploaded is { IsValid: true } uploaded )
				return uploaded;
			if ( gpu.TryGetValue( packed.Key, out var done ) && done.Texture.TryGetTarget( out var alive ) && alive.IsValid )
				return alive;
			if ( packed.Data is null )
				return null;
			if ( !SharePacked )
				return Build( packed, name );
			var texture = Build( packed, name );
			gpu[packed.Key] = (new WeakReference<Texture>( texture ), packed with { Data = null });
			// The pixels are on the GPU now: drop the CPU copy once the materials holding it are finished.
			cpu.TryRemove( packed.Key, out _ );
			return texture;
		}

		static Texture Build( Packed packed, string name )
		{
			return new Texture2DBuilder()
				.WithName( name )
				.WithFormat( ImageFormat.RGBA8888 )
				.WithSize( packed.Width, packed.Height )
				.WithData( packed.Data )
				.WithMips( packed.Mips )
				.WithStaticUsage()
				.Finish();
		}
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Texture> flatNormals = new();

	/// <summary>Drops static state that refers to a mount that's shutting down.</summary>
	internal static void ReleaseCaches( GameMount mount ) => PackCache.Release( mount );

	/// <summary>A 1x1 g_tNormal: +Z (hemi-octahedral 128, 128) and this roughness.</summary>
	internal static Texture FlatNormal( float roughness ) => flatNormals.GetOrAdd( (int)Math.Round( Math.Clamp( roughness, 0, 1 ) * 255 ), b =>
		Texture.Create( 1, 1 ).WithData( new byte[] { 128, 128, (byte)b, 255 } ).Finish() );

	/// <summary>
	/// Decodes the normal map and roughness/gloss map (BC1, BC4, BC5, RGBA8 or I8) and packs them as complex.shader's g_tNormal,
	/// RGBA8 with a full mip chain. Null when neither can be decoded.
	/// </summary>
	static Packed PackNormalRoughness( GameMount mount, PackKey key, string name )
	{
		var normal = key.First != 0 ? DecodeLargest( mount, key.First, name ) : null;
		var rough = key.Second != 0 ? DecodeLargest( mount, key.Second, name ) : null;
		if ( normal is null && rough is null )
			return null;

		var data = TextureDecode.PackNormalRoughness( normal, rough, (key.Flags & 1) != 0, (key.Flags & 2) != 0,
			(byte)Math.Round( DefaultRoughness * 255 ), out var width, out var height, out var mips );
		return new Packed( key, data, width, height, mips, 0 );
	}

	/// <summary>
	/// The base colour for a spec/gloss material: albedo blended toward the spec colour by a per-pixel metal estimate. Null
	/// when the spec map has no metal (the albedo is used as is) or a texture can't be decoded (BC7, BC6H, ...).
	/// </summary>
	static Packed ConvertSpecular( GameMount mount, PackKey key, string name )
	{
		var (specGuid, albedoGuid) = (key.First, key.Second);
		var spec = DecodeLargest( mount, specGuid, name );
		if ( spec is null || spec.Channels < 3 )
			return null;

		var count = spec.Width * spec.Height;
		var total = TextureDecode.SpecularMetal( spec, out var maxima );
		if ( total < count * 0.02 )
			return null;
		var metalness = (float)(total / count);

		var albedo = albedoGuid != 0 ? DecodeLargest( mount, albedoGuid, name ) : null;
		if ( albedoGuid != 0 && (albedo is null || albedo.Channels < 3) )
			return null;

		var data = TextureDecode.BlendSpecular( spec, maxima, albedo, out var mips );
		return new Packed( key, data, spec.Width, spec.Height, mips, metalness );
	}

	/// <summary>Albedo colour with a separate opacity mask in its alpha, for alpha-tested materials that have one.</summary>
	static Packed PackAlbedoOpacity( GameMount mount, PackKey key, string name )
	{
		var albedo = DecodeLargest( mount, key.First, name );
		var opacity = DecodeLargest( mount, key.Second, name );
		if ( albedo is null || albedo.Channels < 3 || opacity is null )
			return null;
		var data = TextureDecode.WithAlphaFrom( albedo, opacity, out var mips );
		return new Packed( key, data, albedo.Width, albedo.Height, mips, 0 );
	}

	/// <summary>The largest loadable mip no bigger than <see cref="MaxPackedSize"/>, decoded, or null.</summary>
	static DecodedImage DecodeLargest( GameMount mount, ulong guid, string name )
	{
		using var _ = LoadStats.Measure( "cpu texture decode" );
		try
		{
			if ( !mount.TryFindAsset( guid, out var pakName, out var asset ) )
			{
				Log.Warning( $"{name}: texture {guid:X16} is in none of the indexed paks." );
				return null;
			}
			// Only the mip used is read (and decompressed), not the whole chain.
			var mip = TextureSource.ReadForPacking( mount, mount.GetPak( pakName ), asset, MaxPackedSize );
			var image = TextureDecode.Decode( mip.Format, mip.Width, mip.Height, mip.Data );
			if ( image is null )
				Log.Warning( $"{name}: texture {guid:X16} has format {mip.Format}, which can't be decoded for packing." );
			return image;
		}
		catch ( Exception e ) when ( e is NotSupportedException or InvalidDataException or IOException )
		{
			Log.Warning( $"{name}: texture {guid:X16} was not loaded: {e.Message}" );
		}
		return null;
	}
}
