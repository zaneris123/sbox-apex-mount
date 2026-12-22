using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Color grading: each HDR color correction table loose in the install (<see cref="ColorGrade"/>), as a material for
/// <see cref="Tonemapping.CurveMaterial"/> that applies the table and rolls off the highlights (apex_grading.shader). Listed
/// at <c>materials/correction/&lt;name&gt;.vmat</c>; maps use the one their color_correction entity names.
/// </summary>
internal sealed class GradingLoader( string file ) : ResourceLoader<GameMount>
{
	const string Directory = "materials/correction";
	const string Extension = ".raw_hdr";
	const string ShaderPath = "shaders/apex/apex_grading.shader";

	public static void Register( GameMount mount, MountContext context )
	{
		foreach ( var file in mount.FindGameFiles( Directory, $"*{Extension}" ) )
			context.Add( ResourceType.Material, ListedPath( $"{Directory}/{System.IO.Path.GetFileName( file )}" ), new GradingLoader( $"{Directory}/{System.IO.Path.GetFileName( file )}" ) );
	}

	/// <summary>The material for the table a map names. Null when the install doesn't have it.</summary>
	public static Material Find( GameMount mount, string file )
	{
		file = file.Replace( '\\', '/' ).ToLowerInvariant();
		return file.EndsWith( Extension ) && mount.GameFileExists( file ) ? Material.Load( $"mount://{mount.Ident}/{ListedPath( file )}" ) : null;
	}

	static string ListedPath( string file ) => $"{file[..^Extension.Length]}.vmat".ToLowerInvariant();

	protected override object Load()
	{
		using var stream = Host.OpenGameFile( file );
		if ( stream?.Length != ColorGrade.FileLength )
			return null;
		var data = new byte[ColorGrade.FileLength];
		stream.ReadExactly( data );
		if ( ColorGrade.Read( data ) is not { } texels || Material.Create( Path, ShaderPath ) is not { } material )
			return null;
		const int size = ColorGrade.Size;
		material.Set( "g_tGradingVolume", Texture.CreateVolume( size, size, size, ImageFormat.RGBA16161616 ).WithData( texels ).Finish() );
		material.Set( "GradingUvTransform", new Vector2( 1 - 1f / size, 0.5f / size ) );
		return material;
	}
}
