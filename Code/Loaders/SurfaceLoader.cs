using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// One of the game's surfaces. Its base is the s&amp;box surface most like it, which its sounds and impact effects come from, and its
/// tags are its name and the names of the surfaces it's a kind of ("asphalt rock concrete"). It rubs and bounces as s&amp;box's
/// default surface does, so things move over the maps the same whatever these are made of.
/// </summary>
/// <param name="names">Its name, then those of the surfaces it's a kind of.</param>
internal sealed class SurfaceLoader( SurfaceProperty surface, string[] names ) : ResourceLoader<GameMount>
{
	const string DefaultSurface = "default";

	protected override object Load()
	{
		// Null while s&box's own surfaces aren't there yet (it's starting): asked again later.
		if ( Engine( DefaultSurface ) is not { } standard )
			return null;
		return new Surface
		{
			Description = $"{surface.Name} (Apex Legends)",
			BaseSurface = (Engine( names.Select( Similar ).FirstOrDefault( s => s is not null ) ?? DefaultSurface ) ?? standard).ResourcePath,
			Tags = string.Join( ' ', names ),
			Friction = standard.Friction,
			Elasticity = standard.Elasticity,
			Density = standard.Density,
			RollingResistance = standard.RollingResistance,
			BounceThreshold = standard.BounceThreshold,
		};
	}

	static Surface Engine( string name ) => GameResource.Load<Surface>( $"surfaces/{name}.surface" );

	/// <summary>The s&amp;box surface that's most like one of the game's, or null to go by what it's a kind of.</summary>
	static string Similar( string name ) => name switch
	{
		"solidmetal" or "metal_titan" => "metal",
		"metalgrate" or "metalvent" or "chainlink" or "metalpanel" => "metal.sheet",
		"dirt" or "snow" => "dirt",
		"grass" or "foliage" or "alienplant" => "grass",
		"wood" => "wood",
		"wood_panel" or "wood_plank" => "wood.sheet",
		"glass" or "glass_breakable" or "ice" => "glass",
		"tile" or "porcelain" or "pottery" => "ceramic",
		"plastic_box" or "plastic_barrel" => "plastic",
		"rubber" => "rubber",
		"cardboard" => "cardboard",
		"carpet" or "upholstery" => "fabric",
		"flesh" or "alienflesh" => "flesh",
		"water" or "slime" => "water",
		_ => null,
	};
}
