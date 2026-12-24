using System;

namespace ApexMount;

/// <summary>
/// Ends particles that live until their effect is stopped (Source's end cap): when the effect is told to stop looping, which a
/// <see cref="TemporaryEffect"/> does as its parent goes away, they fade out.
/// </summary>
[Title( "Apex Effect Stop" ), Category( "Apex Legends" ), Icon( "stop_circle" )]
public sealed class EffectStop : Component, Component.ExecuteInEditor, Component.ITemporaryEffect
{
	/// <summary>Seconds the fade takes.</summary>
	[Property] public float Duration { get; set; } = 0.1f;

	ParticleEffect _effect;
	float _alpha = 1;
	float? _left;

	bool ITemporaryEffect.IsActive => _left > 0;

	void ITemporaryEffect.DisableLooping() => _left ??= Duration;

	protected override void OnEnabled()
	{
		_effect = GetComponent<ParticleEffect>();
		if ( _left is not null && _effect.IsValid() )
			_effect.Tint = _effect.Tint.WithAlpha( _alpha );
		_left = null;
		_alpha = _effect.IsValid() ? _effect.Tint.a : 1;
	}

	protected override void OnUpdate()
	{
		if ( _left is not > 0 || !_effect.IsValid() )
			return;
		_left = MathF.Max( 0, _left.Value - Time.Delta );
		_effect.Tint = _effect.Tint.WithAlpha( _alpha * _left.Value / MathF.Max( Duration, 0.001f ) );
		if ( _left == 0 )
			_effect.Clear();
	}
}
