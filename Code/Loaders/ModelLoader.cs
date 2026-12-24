using System;

namespace ApexMount;

/// <summary>
/// A mounted "mdl_" asset (<c>models/&lt;name&gt;.vmdl</c>). The model itself is built and cached by
/// <see cref="GameMount.GetModel(ulong)"/>, which maps use too, so both get the same instance. Its pak is opened (and so
/// indexed) first: the small ones are closed after registration, or never opened when their names came from the cache.
/// </summary>
internal sealed partial class ModelLoader( string pakName, ulong guid ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		Host.GetPak( pakName );
		return Host.GetModel( guid ) ?? throw new InvalidDataException( $"Model {guid:X16} in {pakName} could not be loaded." );
	}

	/// <summary>How many levels of detail an s&amp;box model has room for.</summary>
	const int MaxLods = 8;

	/// <summary>
	/// Builds an s&amp;box model the way the Source mount builds a studio model (Resource/Model.cs, Model.Geometry.cs,
	/// Model.Skeleton.cs): one <see cref="Mesh"/> per RMDL mesh, model-space vertices and
	/// bones, triangle winding reversed, no axis conversion (Respawn models are Source's inches, Z up, as s&amp;box's).
	/// </summary>
	/// <param name="getMaterial">The material for a "matl" GUID (null or an error material when it can't be loaded).</param>
	/// <param name="getSurface">The surface for one of the game's surface numbers (null for s&amp;box's default).</param>
	internal static Model Create( IModelSource source, string name, Func<ulong, Material> getMaterial, Func<byte, Surface> getSurface )
	{
		var builder = Model.Builder.WithName( name );

		var boneNames = GetBoneNames( source.Bones );
		var boneCount = Math.Max( 1, boneNames.Length );

		// Body groups: each body part's choices, so choice 0 stays the default (Model.Metadata.cs AddBodyGroups).
		var bodyGroupNames = AddBodyGroups( builder, source );

		var lodCount = source.LodSwitchPoints is { Count: > 0 } switches ? switches.Count : 1;
		// Every slot is set: the renderer tests unused ones too, and their default distances (150 to 350) are often nearer than
		// the model's own, so it would jump to the coarsest level. 0 leaves a slot out, as Facepunch's Unreal mount does.
		for ( var lod = 0; lod < MaxLods && lodCount > 1; lod++ )
			builder.WithLodDistance( lod, lod < lodCount ? source.LodSwitchPoints[lod] : 0 );

		var materials = new MaterialSlots( source, name, getMaterial );

		var meshes = source.Meshes.Where( m => m.Lod < lodCount && m.Positions is { Length: > 0 } && m.Indices is { Length: >= 3 } ).ToArray();
		var viewBounds = ComputeBounds( meshes.Where( m => m.Lod == 0 ) );

		var rigid = meshes.Length > 0 && IsRigid( source );
		foreach ( var data in meshes )
		{
			var indices = CreateIndices( data, name );
			if ( data.Lod == 0 )
				builder.AddTraceMesh( data.Positions.AsSpan(), indices.AsSpan() );

			var mesh = new Mesh( materials.Get( data.MaterialIndex ) );
			if ( rigid )
				mesh.CreateVertexBuffer<RigidVertex>( data.Positions.Length, CreateRigidVertices( data ).AsSpan() );
			else
				mesh.CreateVertexBuffer<SkinnedVertex>( data.Positions.Length, CreateVertices( data, boneCount ).AsSpan() );
			mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
			mesh.Bounds = viewBounds;
			var bodyPart = Math.Clamp( data.BodyPart, 0, bodyGroupNames.Length - 1 );
			builder.AddMesh( mesh, data.Lod, bodyGroupNames[bodyPart], Math.Max( 0, data.Model ) );
		}

		if ( !rigid )
			AddBones( builder, source, boneNames, parentLocal: meshes.Length == 0 );
		if ( boneNames.Length > 0 )
			using ( LoadStats.Measure( "model add animations" ) ) AddAnimations( builder, source, name );

		// Static props only (no skeleton beyond a root, no animations). s&box copies a collision mesh for every collider, so
		// Apex's simple movement shape matters on a map with 250,000 props; the trace mesh above has the exact surface.
		if ( source.Collision is { } collision && source.Bones.Count <= 1 && source.Animations is not { Count: > 0 } )
			builder.AddCollisionMesh( ModelSource.Vec3( collision.Positions ).AsSpan(), collision.Indices.AsSpan(), collision.Surfaces, getSurface );

		AddHitboxes( builder, source, boneNames );
		AddAttachments( builder, source, rigid ? null : boneNames );
		materials.AddGroups( builder );
		builder.WithViewBounds( viewBounds );
		return KeepMaterials( builder.Create(), materials.All );
	}

	/// <summary>
	/// Whether nothing in a model can move by itself: at most one bone, which no animation or hitbox uses. It's built without
	/// that bone, as s&amp;box only leaves culling, levels of detail and draws to the GPU for models that have none.
	/// </summary>
	static bool IsRigid( IModelSource source ) => source.Bones is not { Count: > 1 } && source.Animations is not { Count: > 0 }
		&& (source.HitboxSets is not { Count: > 0 } sets || sets[0].Hitboxes.Length == 0);

	/// <summary>The skeleton. With meshes, s&amp;box takes bones in model space; without any, relative to their parent (as the Source mount's AddSkeleton).</summary>
	static void AddBones( ModelBuilder builder, IModelSource source, string[] names, bool parentLocal )
	{
		// A model with no skeleton still gets a root bone: its vertices are bound to bone 0.
		if ( names.Length == 0 )
		{
			builder.AddBone( "root", Vector3.Zero, Rotation.Identity, null );
			return;
		}
		var transforms = GetBoneTransforms( source.Bones );
		var bones = new ModelBuilder.Bone[names.Length];
		for ( var i = 0; i < bones.Length; i++ )
		{
			var parent = source.Bones[i].Parent;
			var transform = parentLocal ? new Transform( source.Bones[i].Position, source.Bones[i].Rotation ) : transforms[i];
			bones[i] = new ModelBuilder.Bone( names[i], parent < 0 ? null : names[parent], transform.Position, transform.Rotation );
		}
		builder.AddBones( bones );
	}

	/// <summary>A stand-in for a model that couldn't be read: a box with the error material.</summary>
	internal static Model CreateFallback( string name )
	{
		var box = new BBox( new Vector3( -16, -16, 0 ), new Vector3( 16, 16, 32 ) );
		var (vertices, indices) = CreateBox( box );
		var mesh = new Mesh( MaterialLoader.ErrorMaterial );
		mesh.CreateVertexBuffer<SkinnedVertex>( vertices.Length, vertices.AsSpan() );
		mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
		mesh.Bounds = box;
		return Model.Builder.WithName( name ).AddMesh( mesh ).AddBone( "root", Vector3.Zero, Rotation.Identity, null ).WithViewBounds( box ).Create();
	}

	/// <summary>
	/// Adds the source's decoded animations. Frames are parent-local transforms, which is what AddFrame takes (checked in the
	/// editor with a translated, rotated parent). One that fails is skipped; the count is logged once.
	/// </summary>
	static void AddAnimations( ModelBuilder builder, IModelSource source, string name )
	{
		if ( source.Animations is not { Count: > 0 } animations )
			return;
		var boneCount = source.Bones.Count;
		var failed = 0;
		string first = null;
		Transform[] frame = null;
		var events = new List<ModelSequenceData>();
		foreach ( var anim in animations )
		{
			try
			{
				if ( anim.FrameCount <= 0 || anim.Base is null || anim.Base.Length != boneCount || anim.Animated is null
					|| anim.Samples is null || anim.Samples.Length != anim.FrameCount * anim.Animated.Length )
					throw new InvalidDataException( $"{anim.Name}: frames don't match the {boneCount} bones." );
				var a = builder.AddAnimation( anim.Name, anim.Fps ).WithLooping( anim.Looping ).WithDelta( anim.Delta );
				// AddFrame copies the span, so one buffer serves every frame.
				frame ??= new Transform[boneCount];
				for ( var f = 0; f < anim.FrameCount; f++ )
				{
					anim.GetFrame( f, frame );
					a.AddFrame( frame.AsSpan() );
				}
				if ( anim.Events is not null )
					events.Add( new ModelSequenceData { Name = anim.Name, Looping = anim.Looping, Events = anim.Events } );
			}
			catch ( Exception e )
			{
				failed++;
				first ??= e.Message;
			}
		}
		if ( events.Count > 0 )
			builder.WithData( events.ToArray() );
		if ( failed > 0 )
			Log.Warning( $"{name}: {failed} of {animations.Count} animations could not be added (first: {first})" );
	}

	/// <summary>
	/// The model's hitbox sets, for traces with UseHitboxes (a <see cref="ModelHitboxes"/> component places them). Each box is
	/// tagged "hitbox" and with its body part (<see cref="HitGroupTag"/>), and "crit" when it counts as a critical hit
	/// whatever its body part is.
	/// </summary>
	static void AddHitboxes( ModelBuilder builder, IModelSource source, string[] boneNames )
	{
		// Most models have one set with nothing in it. (s&box would also skip an empty default set and use the next.)
		if ( source.HitboxSets is not { Count: > 0 } sets || sets[0].Hitboxes.Length == 0 )
			return;
		var names = new UniqueNames( StringComparer.OrdinalIgnoreCase, 2 );
		for ( var i = 0; i < sets.Count; i++ )
		{
			var name = !string.IsNullOrWhiteSpace( sets[i].Name ) ? sets[i].Name : i == 0 ? "default" : $"hitboxset{i}";
			var set = builder.AddHitboxSet( names.Take( name ) );
			for ( var k = 0; k < sets[i].Hitboxes.Length; k++ )
			{
				var box = sets[i].Hitboxes[k];
				var hitbox = set.AddBox( $"hitbox_{k}", boneNames[box.Bone], new BBox( box.Min, box.Max ) );
				hitbox.AddTag( "hitbox" );
				hitbox.AddTag( HitGroupTag( box.Group ) );
				if ( box.Critical )
					hitbox.AddTag( "crit" );
			}
		}
	}

	/// <summary>
	/// The model's attachments, as the Source mount adds a studio model's (Model.Metadata.cs AddMetadata): relative to their
	/// bone, turned to the matrix's x and z axes. One with no direction (all zero in the file) is turned as its bone is.
	/// s&amp;box drops the attachments of a model with no meshes, like the holo sprays, which are only effects.
	/// </summary>
	/// <param name="boneNames">Null for a model built without its bone: they're in model space then.</param>
	static void AddAttachments( ModelBuilder builder, IModelSource source, string[] boneNames )
	{
		if ( source.Attachments is not { Count: > 0 } attachments )
			return;
		// The first of a repeated name keeps it, as that's the one the game finds.
		var names = new UniqueNames( StringComparer.OrdinalIgnoreCase, 2 );
		var bones = boneNames is null ? GetBoneTransforms( source.Bones ) : null;
		foreach ( var attachment in attachments )
		{
			var rotation = Vector3.Cross( attachment.Forward, attachment.Up ).LengthSquared >= 1e-12f
				? Rotation.LookAt( attachment.Forward, attachment.Up ) : Rotation.Identity;
			var place = new Transform( attachment.Position, rotation );
			if ( bones is not null )
				place = bones[attachment.Bone].ToWorld( place );
			builder.AddAttachment( names.Take( attachment.Name ), place.Position, place.Rotation, boneNames?[attachment.Bone] );
		}
	}

	/// <summary>The tag for one of Source's hit groups (HITGROUP_HEAD and so on).</summary>
	static string HitGroupTag( int group ) => group switch
	{
		0 => "generic",
		1 => "head",
		2 => "chest",
		3 => "stomach",
		4 => "left_arm",
		5 => "right_arm",
		6 => "left_leg",
		7 => "right_leg",
		10 => "gear",
		_ => $"group_{group}"
	};

	static string[] GetBoneNames( IReadOnlyList<ModelBone> bones )
	{
		var names = new string[bones?.Count ?? 0];
		var unique = new UniqueNames( StringComparer.Ordinal, 1 );
		for ( var i = 0; i < names.Length; i++ )
			names[i] = unique.Take( string.IsNullOrWhiteSpace( bones[i].Name ) ? $"_bone{i}" : bones[i].Name );
		return names;
	}

	/// <summary>Each bone's model-space bind transform, from the parent-relative position and rotation (Model.Skeleton.cs).</summary>
	static Transform[] GetBoneTransforms( IReadOnlyList<ModelBone> bones )
	{
		var count = bones?.Count ?? 0;
		var transforms = new Transform[count];
		var state = new byte[count];
		for ( var i = 0; i < count; i++ )
			Resolve( i );
		return transforms;

		void Resolve( int index )
		{
			if ( state[index] == 2 )
				return;
			if ( state[index] == 1 )
				throw new InvalidDataException( "RMDL bone hierarchy contains a cycle." );
			state[index] = 1;
			var bone = bones[index];
			if ( bone.Parent < -1 || bone.Parent >= count )
				throw new InvalidDataException( $"RMDL bone {index} has an invalid parent {bone.Parent}." );
			var local = new Transform( bone.Position, bone.Rotation );
			if ( bone.Parent >= 0 )
			{
				Resolve( bone.Parent );
				transforms[index] = transforms[bone.Parent].ToWorld( local );
			}
			else
				transforms[index] = local;
			state[index] = 2;
		}
	}

	static string[] AddBodyGroups( ModelBuilder builder, IModelSource source )
	{
		var partCount = Math.Max( Math.Max( 1, source.BodyParts?.Count ?? 0 ), source.Meshes.Count == 0 ? 1 : source.Meshes.Max( m => m.BodyPart ) + 1 );
		var names = new string[partCount];
		var unique = new UniqueNames( StringComparer.Ordinal, 1 );
		for ( var part = 0; part < partCount; part++ )
		{
			var sourceName = part < (source.BodyParts?.Count ?? 0) && !string.IsNullOrWhiteSpace( source.BodyParts[part] ) ? source.BodyParts[part] : $"bodypart_{part}";
			var name = names[part] = unique.Take( sourceName );

			var choices = source.Meshes.Where( m => m.BodyPart == part ).Select( m => m.Model + 1 ).DefaultIfEmpty( 1 ).Max();
			for ( var choice = 0; choice < choices; choice++ )
				builder.AddMesh( null, name, choice );
		}
		return names;
	}
}
