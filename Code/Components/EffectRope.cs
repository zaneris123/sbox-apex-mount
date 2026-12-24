using System;

namespace ApexMount;

/// <summary>
/// Draws an effect's particles as one ribbon from the first made to the last (Source's render_rope): as wide as each particle and
/// with its color, the texture repeating along it. After Facepunch's rope for its Source mounts.
/// </summary>
[Title( "Apex Effect Rope" ), Category( "Apex Legends" ), Icon( "timeline" )]
public sealed class EffectRope : Component, Component.ExecuteInEditor
{
	[Property] public Texture Texture { get; set; }
	[Property] public bool Additive { get; set; }
	/// <summary>How long the rope is for the texture to repeat once.</summary>
	[Property] public float UnitsPerTexture { get; set; } = 100;
	[Property] public float Scroll { get; set; }

	ParticleEffect _effect;
	LineRenderer _line;
	readonly List<Particle> _particles = [];
	readonly List<Vector3> _points = [];

	protected override void OnEnabled()
	{
		_effect = GetComponent<ParticleEffect>();
		var go = new GameObject( GameObject, true, "rope" ) { Flags = GameObjectFlags.NotSaved | GameObjectFlags.Hidden, NetworkMode = NetworkMode.Never };
		_line = go.AddComponent<LineRenderer>( false );
		_line.UseVectorPoints = true;
		_line.VectorPoints = _points;
		_line.Opaque = false;
		_line.Additive = Additive;
		_line.CastShadows = false;
		_line.Lighting = false;
#pragma warning disable CS0618
		_line.Texturing = _line.Texturing with { Texture = Texture, WorldSpace = true, UnitsPerTexture = UnitsPerTexture, Scale = 1, Scroll = Scroll };
#pragma warning restore CS0618
	}

	protected override void OnDisabled()
	{
		_line?.GameObject.Destroy();
		_line = null;
	}

	protected override void OnPreRender()
	{
		if ( !_line.IsValid() || !_effect.IsValid() )
			return;
		_line.Enabled = _effect.Particles.Count > 1;
		if ( !_line.Enabled )
			return;

		_particles.Clear();
		_particles.AddRange( _effect.Particles );
		_particles.Sort( static ( a, b ) => a.BornTime.CompareTo( b.BornTime ) );
		_points.Clear();
		var total = 0f;
		for ( var i = 0; i < _particles.Count; i++ )
		{
			_points.Add( _particles[i].Position );
			if ( i > 0 )
				total += _points[i].Distance( _points[i - 1] );
		}

		var widths = new Curve.Frame[_particles.Count];
		var colors = new Gradient.ColorFrame[_particles.Count];
		var length = 0f;
		for ( var i = 0; i < _particles.Count; i++ )
		{
			var p = _particles[i];
			if ( i > 0 )
				length += _points[i].Distance( _points[i - 1] );
			var at = total > 0 ? length / total : i / (_particles.Count - 1f);
			// A particle's size is its full width, twice Source's radius, which is a rope's full width; a line's width is half its own.
			widths[i] = new Curve.Frame( at, p.Size.x * 0.25f ) { Mode = Curve.HandleMode.Linear };
			var alpha = p.Alpha * p.Color.a;
			colors[i] = new Gradient.ColorFrame( at, Additive ? (p.Color * alpha).WithAlpha( 1 ) : p.Color.WithAlpha( alpha ) );
		}
		_line.VectorPoints = _points;
		_line.Width = new Curve( widths );
		_line.Color = new Gradient( colors );
	}
}
