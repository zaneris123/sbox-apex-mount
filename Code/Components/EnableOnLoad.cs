using System.Threading.Tasks;

namespace ApexMount;

/// <summary>
/// Switches an object on when its scene is loaded, then goes away. A map is built in a scene that's only written out and
/// thrown away, and switched on there, every solid prop would have its collision mesh cooked for nothing: most of the time
/// a large map took to load.
/// </summary>
[Title( "Enable On Load" ), Category( "Apex" ), Icon( "toggle_on" )]
public sealed class EnableOnLoad : Component, Component.ExecuteInEditor
{
	[Property] public GameObject Target { get; set; }

	/// <summary>Part of loading the scene: the navigation mesh is only made after it, with the target in it.</summary>
	protected override Task OnLoad()
	{
		Apply();
		return Task.CompletedTask;
	}

	/// <summary>For a scene whose objects were made some other way than by loading it.</summary>
	protected override void OnStart() => Apply();

	void Apply()
	{
		if ( Target.IsValid() )
			Target.Enabled = true;
		Destroy();
	}
}
