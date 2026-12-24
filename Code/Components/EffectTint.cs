using System;

namespace ApexMount;

/// <summary>
/// Colors an effect by where one of its control points is, as the game does it: its position from the effect is red, green and
/// blue, from 0 to 255. While the point is where it was made, the effect has the color it has without.
/// </summary>
[Title( "Apex Effect Tint" ), Category( "Apex Legends" ), Icon( "palette" )]
public sealed class EffectTint : Component, Component.ExecuteInEditor
{
	[Property] public GameObject ControlPoint { get; set; }

	/// <summary>Where the point is made.</summary>
	[Property] public Vector3 Unset { get; set; }

	Vector3? _applied;

	protected override void OnUpdate()
	{
		if ( !ControlPoint.IsValid() || ControlPoint.LocalPosition is var position && (position == _applied || (_applied is null && position == Unset)) )
			return;
		_applied = position;
		var color = position == Unset ? Vector3.One : position / 255;
		// The game's shaders square colors, which makes them linear.
		if ( GetComponent<ParticleEffect>() is { } effect )
			effect.Tint = new Color( color.x * color.x, color.y * color.y, color.z * color.z, effect.Tint.a );
	}
}
