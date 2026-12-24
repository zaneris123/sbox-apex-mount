using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Builds a particle effect as a prefab of s&amp;box's particle components when it's loaded: a game object per particle system,
/// the ones it starts below it. Found by name; the asset's GUID is made from it.
/// </summary>
internal sealed class EffectLoader( string name ) : ResourceLoader<GameMount>
{
	const int MaxDepth = 8;
	PrefabFile _prefab;

	protected override object Load()
	{
		if ( Application.IsHeadless )
			return null;
		try
		{
			return Host.ReadEffect( EffectAsset.GuidFromName( name ) ) is { } asset ? _prefab = Build( asset ) : null;
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			Log.Warning( $"{Path}: {e.Message}" );
			return null;
		}
	}

	PrefabFile Build( EffectAsset asset )
	{
		var prefab = new PrefabBuilder().WithName( Path );
		using ( prefab.Scope() )
		{
			var root = new GameObject( true, asset.Name );
			root.AddComponent<TemporaryEffect>().BecomeOrphan = true;
			var builder = new EffectBuilder( Host, root );
			AddSystem( builder, asset, null, null, root, 0, 0 );
			builder.PlaceControlPoints();
		}
		return prefab.Create();
	}

	void AddSystem( EffectBuilder builder, EffectAsset asset, EffectDesign parent, ParticleEffect parentEffect, GameObject parentObject, float delay, int depth )
	{
		var design = new EffectDesign( asset, parent );
		var go = depth == 0 ? parentObject : new GameObject( parentObject, true, asset.Name );
		var effect = design.HasParticles ? builder.Build( design, go, asset.MaterialGuid, parentEffect, delay ) : null;
		if ( depth == MaxDepth )
			return;
		foreach ( var child in asset.Children )
			if ( Host.ReadEffect( child.Guid ) is { } childAsset )
				AddSystem( builder, childAsset, design, effect, go, delay + child.Delay, depth + 1 );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>Makes the components of one effect's systems (<see cref="EffectDesign"/>) in the scene its prefab is taken from.</summary>
internal sealed class EffectBuilder( GameMount mount, GameObject root )
{
	/// <summary>Some effects have lights many times brighter than any other.</summary>
	const float MaxLightBrightness = 50;

	/// <summary>The control points used so far, by number minus one.</summary>
	readonly List<GameObject> _points = [];
	readonly List<List<GameObject>> _pointLists = [];

	/// <summary>The object of a control point, a child of the effect with its number in its name.</summary>
	GameObject Point( EffectDesign design, int number )
	{
		while ( _points.Count < number )
			_points.Add( null );
		return _points[number - 1] ??= new GameObject( root, true, $"control point {number}" ) { LocalPosition = Position( design, number ) };
	}

	static Vector3 Position( EffectDesign design, int number ) => design.PointPosition( number ) is var (x, y, z) ? new Vector3( x, y, z ) : default;

	/// <summary>Gives every component that has the control points all of them. Call once the systems are built.</summary>
	public void PlaceControlPoints()
	{
		foreach ( var list in _pointLists )
			list.AddRange( _points );
	}

	List<GameObject> PointList()
	{
		var list = new List<GameObject>();
		_pointLists.Add( list );
		return list;
	}

	/// <summary>A system's components on <paramref name="go"/>. Null when nothing of it can be drawn or used.</summary>
	public ParticleEffect Build( EffectDesign design, GameObject go, ulong materialGuid, ParticleEffect parentEffect, float delay )
	{
		foreach ( var number in design.ControlPoints )
			Point( design, number );
		// All of it at another control point: it goes there, so it also moves with it.
		if ( design.OnlyPoint is > 0 and var only && go != root )
			go.SetParent( Point( design, only ), false );

		var sprite = materialGuid == 0 || !design.Renders.Any( r => r.Look is EffectLook.Sprite or EffectLook.Trail or EffectLook.Rope ) ? null : mount.GetEffectMaterial( materialGuid );
		var isDrawn = sprite is { IsRefraction: false } && EffectSpriteLoader.CanCreate( mount, sprite );

		// Particles that can't be seen are only needed by the systems that start from them.
		if ( !design.HasChildren && !design.Renders.Any( r => r.Look == EffectLook.Light || (r.Look == EffectLook.Model ? ModelPath( r ) is not null : isDrawn) ) )
			return null;

		var effect = go.AddComponent<ParticleEffect>();
		effect.MaxParticles = design.MaxParticles;
		effect.Lifetime = design.Lifetime;
		effect.ApplyShape = effect.ApplyAlpha = effect.ApplyColor = effect.ApplyRotation = true;
		effect.InitialScale = 1;
		effect.Scale = design.Size;
		effect.Alpha = design.Alpha;
		effect.Gradient = design.Color;
		// Lit sprites get the light's strength from the scene; the others' is scaled as everything that glows is.
		var isLit = design.IsLit && sprite is { IsAdditive: false };
		effect.Brightness = design.Brightness( (sprite?.Overbright ?? 1) * (isLit ? 1 : MapLoader.LightScale) );
		effect.Roll = design.Roll;
		effect.Yaw = design.Yaw;
		effect.AngularVelocity = new ParticleVector3 { Y = design.YawSpin, Z = design.Spin };
		effect.Damping = design.Drag <= 0 ? 0 : design.Drag >= 1 ? 1000 : -30 * MathF.Log( 1 - design.Drag );
		if ( design.Gravity != default )
		{
			effect.Force = true;
			effect.ForceDirection = new Vector3( design.Gravity.X, design.Gravity.Y, design.Gravity.Z );
			effect.ForceSpace = ParticleEffect.SimulationSpace.World;
		}
		if ( design.Lock is { } held )
			effect.LocalSpace = held.Start >= 1 ? 1 : new ParticleFloat
			{
				Type = ParticleFloat.ValueType.Curve,
				Evaluation = ParticleFloat.EvaluationType.Life,
				CurveA = new Curve( new Curve.Frame( 0, 1 ), new Curve.Frame( held.Start, 1 ), new Curve.Frame( MathF.Max( held.End, held.Start + 0.001f ), 0 ) ),
			};
		if ( design.Collision is { } collision )
		{
			effect.Collision = true;
			effect.Bounce = collision.Bounce;
			effect.Friction = collision.Friction;
			effect.CollisionRadius = MathF.Min( collision.Radius, 16 );
			effect.DieOnCollisionChance = collision.Kills ? 1 : 0;
			effect.CollisionIgnore = [];
			foreach ( var tag in new[] { "trigger", "player", "debris", "ragdoll" } )
				effect.CollisionIgnore.Add( tag );
		}

		if ( design.LivesForever )
			go.AddComponent<EffectStop>().Duration = design.StopTime;
		if ( design.ColorPoint > 0 )
		{
			var tint = go.AddComponent<EffectTint>();
			tint.ControlPoint = Point( design, design.ColorPoint );
			tint.Unset = tint.ControlPoint.LocalPosition;
		}
		if ( design.Forces.Count > 0 )
		{
			var forces = go.AddComponent<EffectForces>();
			forces.Forces = design.Forces;
			forces.ControlPoints = PointList();
		}

		foreach ( var render in design.Renders )
			switch ( render.Look )
			{
				case EffectLook.Light:
					var light = go.AddComponent<ParticleLightRenderer>();
					// The particle's size is twice its radius.
					light.Scale = 0.5f * render.LightRadius;
					// The particle's brightness has the sprite's in it, which isn't the light's.
					light.Brightness = MathF.Min( render.LightBrightness, MaxLightBrightness ) / MathF.Max( sprite?.Overbright ?? 1, 0.01f );
					light.MaximumLights = 2;
					break;
				case EffectLook.Model:
					AddModel( go, render );
					break;
				case EffectLook.Rope when isDrawn:
					var rope = go.AddComponent<EffectRope>();
					rope.Texture = LoadSprite( materialGuid, firstLayerOnly: true );
					rope.Additive = sprite.IsAdditive;
					rope.UnitsPerTexture = render.TexturePerUnit > 0 ? 1 / render.TexturePerUnit : 100;
					rope.Scroll = render.Scroll;
					break;
				case EffectLook.Sprite or EffectLook.Trail when isDrawn:
					AddSprites( go, effect, design, render, sprite, materialGuid, isLit );
					break;
			}

		foreach ( var emission in design.Emissions )
		{
			var emitter = go.AddComponent<EffectEmitter>();
			emitter.Steps = design.Placements;
			emitter.ControlPoints = PointList();
			emitter.ParentEffect = parentEffect;
			emitter.Delay = delay + emission.Start;
			emitter.Loop = emission.Loops;
			emitter.Duration = new ParticleFloat( emission.Duration.Min, emission.Duration.Max );
			emitter.Burst = new ParticleFloat( emission.Burst.Min, emission.Burst.Max );
			emitter.RateOverDistance = emission.PerHundredUnits;
			emitter.Rate = emission.Rate;
			// s&box's rates are whole numbers. Below that, it's one particle, over and over.
			if ( emission.Rate is > 0 and < 5 && emission.Rate % 1 != 0 && emission.Loops )
			{
				emitter.Rate = 0;
				emitter.Burst = 1;
				emitter.Duration = 1 / emission.Rate;
			}
		}
		return effect;
	}

	Texture LoadSprite( ulong material, bool firstLayerOnly ) => Texture.Load( $"mount://{mount.Ident}/{EffectFolder.SpritePath( material, firstLayerOnly )}", false );

	void AddSprites( GameObject go, ParticleEffect effect, EffectDesign design, EffectRender render, SpriteMaterial sprite, ulong material, bool isLit )
	{
		if ( LoadSprite( material, firstLayerOnly: false ) is not { IsValid: true } texture )
			return;
		var renderer = go.AddComponent<ParticleSpriteRenderer>();
		renderer.Sprite = Sprite.FromTexture( texture );
		renderer.Sprite.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };
		renderer.Additive = sprite.IsAdditive;
		renderer.Lighting = isLit;
		renderer.DepthFeather = MathF.Min( sprite.DepthFeather, 64 );
		if ( !sprite.IsAdditive )
			renderer.SortMode = ParticleSpriteRenderer.ParticleSortMode.ByDistance;

		if ( sprite.Sequences.Count > 1 || sprite.Sequences[0].Layers.Length > 1 )
		{
			var last = Math.Min( sprite.Sequences.Count, 256 ) - 1;
			var (from, to) = (Math.Clamp( design.Sequence.Min, 0, last ), Math.Clamp( design.Sequence.Max, 0, last ));
			effect.SheetSequence = true;
			effect.SequenceTime = 0;
			effect.SequenceId = from == to ? from : new ParticleFloat( from, to + 0.999f );
			effect.SequenceFitToLifetime = render.FitsLife && !design.LivesForever;
			effect.SequenceSpeed = render.FitsLife ? design.LivesForever ? 1 / design.MeanLife : 1
				: render.FramesPerSecond > 0 ? render.FramesPerSecond / sprite.Sequences[from].Layers.Length : render.AnimationSpeed;
		}

		if ( render.Look == EffectLook.Trail )
		{
			// Source's trails are as wide as the particle's radius, not twice that. The renderer's scale is for the length too.
			const float half = 0.5f;
			renderer.Scale = half;
			renderer.VelocityStretch = true;
			renderer.StretchTime = Scale( design.TrailLength, 1 / half );
			renderer.StretchLengthLimits = new Vector2( render.TrailLength.Min, MathF.Max( render.TrailLength.Min, render.TrailLength.Max ) ) / half;
			renderer.StretchFadeIn = render.TrailFadeIn;
			return;
		}

		if ( render.Orientation == 1 )
			renderer.Alignment = ParticleSpriteRenderer.BillboardAlignment.RotateToCamera;
		else if ( render.Orientation is 2 or 3 )
		{
			// Flat on the world's ground or the effect's own.
			renderer.Alignment = render.InWorldSpace && render.Orientation == 2 ? ParticleSpriteRenderer.BillboardAlignment.Particle : ParticleSpriteRenderer.BillboardAlignment.Object;
			effect.InitialPitch = 90;
		}
	}

	static ParticleFloat Scale( ParticleFloat value, float scale )
	{
		static Curve Scaled( Curve curve, float scale ) => new( curve.Frames.Select( f => f.WithValue( f.Value * scale ) ) );
		if ( value.Type is ParticleFloat.ValueType.Constant or ParticleFloat.ValueType.Range )
		{
			value.ConstantA *= scale;
			value.ConstantB *= scale;
			return value;
		}
		value.CurveA = Scaled( value.CurveA, scale );
		if ( value.Type == ParticleFloat.ValueType.CurveRange )
			value.CurveB = Scaled( value.CurveB, scale );
		return value;
	}

	/// <summary>
	/// The model a system's particles are, or null when it isn't listed. Most aren't: they're shapes with an effect material, which
	/// models are drawn without.
	/// </summary>
	string ModelPath( EffectRender render ) =>
		GameMount.ModelKey( render.Model ) is { } key && $"mount://{mount.Ident}/models/{key}.vmdl" is var path && mount.GetByPath( path ) is not null ? path : null;

	void AddModel( GameObject go, EffectRender render )
	{
		if ( ModelPath( render ) is not { } path || Model.Load( path ) is not { IsError: false } model )
			return;
		var renderer = go.AddComponent<ParticleModelRenderer>();
		renderer.Choices = [model];
		renderer.Scale = 0.5f;
		renderer.CastShadows = false;
	}
}
