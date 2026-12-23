using System;
using System.Runtime.CompilerServices;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// A mounted "mdl_" asset (<c>models/&lt;name&gt;.vmdl</c>). The model itself is built and cached by
/// <see cref="GameMount.GetModel(ulong)"/>, which maps use too, so both get the same instance.
/// </summary>
internal sealed class ModelLoader( string pakName, RPak.Asset asset ) : ResourceLoader<GameMount>
{
	protected override object Load() => Host.GetModel( asset.Guid ) ?? throw new InvalidDataException( $"Model {asset.Guid:X16} in {pakName} could not be loaded." );

	/// <summary>
	/// Builds an s&amp;box model the way the Source mount builds a studio model (Resource/Model.cs, Model.Geometry.cs,
	/// Model.Skeleton.cs): one <see cref="Mesh"/> of <see cref="SkinnedVertex"/> per RMDL mesh, model-space vertices and
	/// bones, triangle winding reversed, no axis conversion (Respawn models are Source's inches, Z up, as s&amp;box's).
	/// </summary>
	/// <param name="getMaterial">The material for a "matl" GUID (null or an error material when it can't be loaded).</param>
	/// <summary>
	/// Whether static props get Apex's collision shape (so a map's props are solid). Turn off to build render-only models,
	/// which saves memory when nothing needs to collide with them.
	/// </summary>
	public static bool PropCollision { get; set; } = true;

	internal static Model Create( IModelSource source, string name, Func<ulong, Material> getMaterial )
	{
		var builder = Model.Builder.WithName( name );

		// Bones. With meshes, s&box takes them in model space (the Source mount's parentLocal: false).
		var boneNames = GetBoneNames( source.Bones );
		var boneTransforms = GetBoneTransforms( source.Bones );
		var boneCount = Math.Max( 1, boneNames.Length );

		// Body groups: each body part's choices, so choice 0 stays the default (Model.Metadata.cs AddBodyGroups).
		var bodyGroupNames = AddBodyGroups( builder, source );

		var lodCount = source.LodSwitchPoints is { Count: > 0 } switches ? switches.Count : 1;
		for ( var lod = 0; lod < lodCount && lodCount > 1; lod++ )
			builder.WithLodDistance( lod, source.LodSwitchPoints[lod] );

		var materials = new MaterialSlots( source, name, getMaterial );

		var meshes = source.Meshes.Where( m => m.Lod < lodCount && m.Positions is { Length: > 0 } && m.Indices is { Length: >= 3 } ).ToArray();
		var viewBounds = source.Bounds ?? ComputeBounds( meshes.Where( m => m.Lod == 0 ) );

		foreach ( var data in meshes )
		{
			var vertices = CreateVertices( data, boneCount );
			var indices = new int[data.Indices.Length - data.Indices.Length % 3];
			for ( var i = 0; i < indices.Length; i++ )
			{
				var index = data.Indices[i];
				if ( (uint)index >= (uint)vertices.Length )
					throw new InvalidDataException( $"{name}: mesh index {index} is out of range ({vertices.Length} vertices)." );
				indices[i] = index;
			}
			// Source winding to s&box's, as the Source loader does for every studio model (Titanfall 2's included).
			for ( var i = 0; i < indices.Length; i += 3 )
				(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);

			if ( data.Lod == 0 )
				builder.AddTraceMesh( data.Positions.AsSpan(), indices.AsSpan() );

			var mesh = new Mesh( materials.Get( data.MaterialIndex ) );
			mesh.CreateVertexBuffer<SkinnedVertex>( vertices.Length, vertices.AsSpan() );
			mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
			mesh.Bounds = viewBounds;
			var bodyPart = Math.Clamp( data.BodyPart, 0, bodyGroupNames.Length - 1 );
			builder.AddMesh( mesh, data.Lod, bodyGroupNames[bodyPart], Math.Max( 0, data.Model ) );
		}

		// A model with no skeleton still gets a root bone: its vertices are bound to bone 0.
		if ( boneNames.Length == 0 )
			builder.AddBone( "root", Vector3.Zero, Rotation.Identity, null );
		else
		{
			var bones = new ModelBuilder.Bone[boneNames.Length];
			for ( var i = 0; i < bones.Length; i++ )
			{
				var parent = source.Bones[i].Parent;
				bones[i] = new ModelBuilder.Bone( boneNames[i], parent < 0 ? null : boneNames[parent],
					boneTransforms[i].Position, boneTransforms[i].Rotation );
			}
			builder.AddBones( bones );
			using ( LoadStats.Measure( "model add animations" ) ) AddAnimations( builder, source, name );
		}

		// Static props only (no skeleton beyond a root, no animations). s&box copies a collision mesh for every collider, so
		// Apex's simple movement shape matters on a map with 250,000 props; the trace mesh above has the exact surface.
		if ( PropCollision && source.Collision is { } collision && source.Bones.Count <= 1 && source.Animations is not { Count: > 0 } )
			builder.AddCollisionMesh( ModelSource.Vec3( collision.Positions ).AsSpan(), collision.Indices.AsSpan() );

		AddHitboxes( builder, source, boneNames );
		materials.AddGroups( builder );
		builder.WithViewBounds( viewBounds );
		return KeepMaterials( builder.Create(), materials.All );
	}

	static readonly ConditionalWeakTable<Model, Material[]> modelMaterials = new();

	/// <summary>
	/// Keeps these materials alive for as long as the model is. A model refers to its materials natively only, but it's the
	/// C# material that holds the textures set on it: without this they're freed by the next garbage collection, and the
	/// model is drawn without them.
	/// </summary>
	internal static Model KeepMaterials( Model model, IEnumerable<Material> materials )
	{
		if ( model is not null )
			modelMaterials.AddOrUpdate( model, materials.Where( m => m is not null ).Distinct().ToArray() );
		return model;
	}

	/// <summary>
	/// The model's materials and its skin families as material groups, the way the Source mount's MaterialSlots does it: a
	/// group lists, for each of the model's materials in the order meshes first use them, that slot's material in the skin.
	/// A material shared by slots that differ in another skin gets a copy per slot, so each slot can be swapped on its own.
	/// A slot that's an unlit effect in a skin draws nothing in that skin.
	/// </summary>
	sealed class MaterialSlots( IModelSource source, string modelName, Func<ulong, Material> getMaterial )
	{
		readonly Dictionary<int, Material> _defaults = [];
		readonly Dictionary<Material, int> _owners = new( ReferenceEqualityComparer.Instance );
		readonly List<int> _order = [];
		readonly Dictionary<int, Material> _byIndex = [];
		Material _invisible;

		IReadOnlyList<ModelSkin> Skins => source.Skins is { Count: > 1 } skins ? skins : null;

		/// <summary>The material a mesh of slot <paramref name="slot"/> is built with (its skin family 0 material).</summary>
		public Material Get( int slot )
		{
			if ( _defaults.TryGetValue( slot, out var cached ) )
				return cached;
			var material = Load( slot, 0 );
			if ( _owners.TryGetValue( material, out var owner ) && !SameSkins( owner, slot ) )
				material = material.CreateCopy( $"{System.IO.Path.ChangeExtension( modelName, null )}_slot{slot}.vmat" );
			_owners.TryAdd( material, slot );
			_defaults.Add( slot, material );
			if ( _order.All( s => !ReferenceEquals( _defaults[s], material ) ) )
				_order.Add( slot );
			return material;
		}

		/// <summary>Every material used so far, with the ones copied for a slot: a copy may share its original's textures.</summary>
		public IEnumerable<Material> All => _byIndex.Values.Concat( _defaults.Values );

		/// <summary>One material group per skin family, named as the family. Nothing for a model with a single family.</summary>
		public void AddGroups( ModelBuilder builder )
		{
			if ( Skins is not { } skins || _order.Count == 0 )
				return;
			for ( var skin = 0; skin < skins.Count; skin++ )
			{
				var group = builder.AddMaterialGroup( skins[skin].Name );
				foreach ( var slot in _order )
					group.AddMaterial( skin == 0 ? _defaults[slot] : Load( slot, skin ) );
			}
		}

		bool SameSkins( int a, int b )
		{
			if ( Skins is not { } skins )
				return true;
			for ( var skin = 1; skin < skins.Count; skin++ )
				if ( Index( a, skin ) != Index( b, skin ) )
					return false;
			return true;
		}

		/// <summary>The <see cref="IModelSource.MaterialGuids"/> index of a slot in a skin; -1 for a slot that isn't drawn.</summary>
		int Index( int slot, int skin )
		{
			if ( Skins is { } skins )
				return (uint)slot < (uint)skins[skin].Materials.Length ? skins[skin].Materials[slot] : slot;
			return slot;
		}

		Material Load( int slot, int skin )
		{
			var index = Index( slot, skin );
			if ( index < 0 )
				return _invisible ??= InvisibleMaterial;
			if ( _byIndex.TryGetValue( index, out var cached ) )
				return cached;
			var guid = index < source.MaterialGuids.Count ? source.MaterialGuids[index] : 0;
			var material = (guid != 0 ? getMaterial( guid ) : null) ?? MaterialLoader.ErrorMaterial;
			_byIndex.Add( index, material );
			return material;
		}
	}

	static Material invisible;

	/// <summary>
	/// What a skin shows on a slot that's an unlit effect there: nothing, as effect meshes aren't drawn elsewhere. A
	/// translucent material with zero opacity (materials/tools/toolsinvisible.vmat would draw its magenta tool texture).
	/// </summary>
	static Material InvisibleMaterial
	{
		get
		{
			if ( invisible is { IsValid: true } )
				return invisible;
			const string name = "apex_mount/invisible.vmat";
			var material = Material.Create( name, MaterialLoader.ShaderPath, false ) ?? Material.Create( name, Shader.Load( MaterialLoader.ShaderPath ), false );
			if ( material is null )
				return MaterialLoader.ErrorMaterial;
			// Blended at zero opacity: draws nothing
			material.SetFeature( "F_TRANSLUCENT", 1 );
			material.Set( "g_tColor", Texture.Black );
			material.Set( "g_vR2AlbedoTint", new Vector4( 0, 0, 0, 0 ) );
			return invisible = material;
		}
	}

	/// <summary>
	/// A stand-in for a model whose geometry couldn't be read: a box (the model's bounds when known) with the error material,
	/// and its skeleton when that was read.
	/// </summary>
	internal static Model CreateFallback( string name, BBox? bounds, IReadOnlyList<ModelBone> bones = null )
	{
		var box = bounds ?? new BBox( new Vector3( -16, -16, 0 ), new Vector3( 16, 16, 32 ) );
		var (vertices, indices) = CreateBox( box );
		var mesh = new Mesh( MaterialLoader.ErrorMaterial );
		mesh.CreateVertexBuffer<SkinnedVertex>( vertices.Length, vertices.AsSpan() );
		mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
		mesh.Bounds = box;

		var builder = Model.Builder.WithName( name ).AddMesh( mesh );
		if ( bones is { Count: > 0 } )
		{
			var names = GetBoneNames( bones );
			var transforms = GetBoneTransforms( bones );
			builder.AddBones( names.Select( ( n, i ) => new ModelBuilder.Bone( n, bones[i].Parent < 0 ? null : names[bones[i].Parent],
				transforms[i].Position, transforms[i].Rotation ) ).ToArray() );
		}
		else
			builder.AddBone( "root", Vector3.Zero, Rotation.Identity, null );
		return builder.WithViewBounds( box ).Create();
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
			}
			catch ( Exception e )
			{
				failed++;
				first ??= e.Message;
			}
		}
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
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < sets.Count; i++ )
		{
			var baseName = !string.IsNullOrWhiteSpace( sets[i].Name ) ? sets[i].Name : i == 0 ? "default" : $"hitboxset{i}";
			var setName = baseName;
			for ( var suffix = 2; !used.Add( setName ); suffix++ )
				setName = $"{baseName}_{suffix}";
			var set = builder.AddHitboxSet( setName );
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
		var used = new HashSet<string>( StringComparer.Ordinal );
		for ( var i = 0; i < names.Length; i++ )
		{
			var name = string.IsNullOrWhiteSpace( bones[i].Name ) ? $"_bone{i}" : bones[i].Name;
			var unique = name;
			for ( var suffix = 1; !used.Add( unique ); suffix++ )
				unique = $"{name}_{suffix}";
			names[i] = unique;
		}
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
		var used = new HashSet<string>( StringComparer.Ordinal );
		for ( var part = 0; part < partCount; part++ )
		{
			var sourceName = part < (source.BodyParts?.Count ?? 0) && !string.IsNullOrWhiteSpace( source.BodyParts[part] ) ? source.BodyParts[part] : $"bodypart_{part}";
			var name = sourceName;
			for ( var suffix = 1; !used.Add( name ); suffix++ )
				name = $"{sourceName}_{suffix}";
			names[part] = name;

			var choices = source.Meshes.Where( m => m.BodyPart == part ).Select( m => m.Model + 1 ).DefaultIfEmpty( 1 ).Max();
			for ( var choice = 0; choice < choices; choice++ )
				builder.AddMesh( null, name, choice );
		}
		return names;
	}

	static BBox ComputeBounds( IEnumerable<ModelMeshData> meshes )
	{
		BBox? bounds = null;
		foreach ( var mesh in meshes )
			foreach ( var p in mesh.Positions )
				if ( float.IsFinite( p.x ) && float.IsFinite( p.y ) && float.IsFinite( p.z ) )
					bounds = bounds?.AddPoint( p ) ?? new BBox( p, p );
		return bounds ?? new BBox( -Vector3.One, Vector3.One );
	}

	static SkinnedVertex[] CreateVertices( ModelMeshData data, int boneCount )
	{
		var count = data.Positions.Length;
		var tangents = data.Tangents is { } t && t.Length >= count ? t : ComputeTangents( data );
		var vertices = new SkinnedVertex[count];
		for ( var i = 0; i < count; i++ )
		{
			var normal = data.Normals is { } n && n.Length > i ? n[i] : Vector3.Up;
			var uv = data.Uv0 is { } uv0 && uv0.Length > i ? uv0[i] : Vector2.Zero;
			GetBlendWeights( data, i, boneCount, out var blendIndices, out var blendWeights );
			var color = data.Colors is { } c && c.Length >= i * 4 + 4 ? new Color32( c[i * 4], c[i * 4 + 1], c[i * 4 + 2], c[i * 4 + 3] ) : Color32.White;
			vertices[i] = new SkinnedVertex( data.Positions[i], normal, tangents[i], uv, blendIndices, blendWeights, color );
		}
		return vertices;
	}

	/// <summary>
	/// Up to four weights scaled to bytes that sum to exactly 255, the remainder going to the largest fractions (as the Source
	/// mount's GetBlendWeights does for three). No weights: bone 0, fully.
	/// </summary>
	static void GetBlendWeights( ModelMeshData data, int vertex, int boneCount, out Color32 indices, out Color32 weights )
	{
		if ( data.BoneIndices is null || data.BoneWeights is null || data.BoneIndices.Length < vertex * 4 + 4 || data.BoneWeights.Length < vertex * 4 + 4 )
		{
			indices = new Color32( 0, 0, 0, 0 );
			weights = new Color32( 255, 0, 0, 0 );
			return;
		}

		Span<byte> bone = stackalloc byte[4];
		Span<double> scaled = stackalloc double[4];
		Span<int> whole = stackalloc int[4];
		double total = 0;
		for ( var k = 0; k < 4; k++ )
		{
			var w = data.BoneWeights[vertex * 4 + k];
			bone[k] = data.BoneIndices[vertex * 4 + k];
			if ( !float.IsFinite( w ) || w < 0 )
				throw new InvalidDataException( "RMDL vertex has an invalid bone weight." );
			if ( w > 0 && bone[k] >= boneCount )
				throw new InvalidDataException( $"RMDL vertex references bone {bone[k]} of {boneCount}." );
			if ( w == 0 ) bone[k] = 0;
			scaled[k] = w;
			total += w;
		}
		if ( total <= 0 )
		{
			indices = new Color32( bone[0], 0, 0, 0 );
			weights = new Color32( 255, 0, 0, 0 );
			return;
		}

		var remainder = 255;
		for ( var k = 0; k < 4; k++ )
		{
			scaled[k] = scaled[k] / total * 255;
			whole[k] = (int)scaled[k];
			remainder -= whole[k];
			scaled[k] -= whole[k];
		}
		while ( remainder-- > 0 )
		{
			var best = 0;
			for ( var k = 1; k < 4; k++ )
				if ( scaled[k] > scaled[best] ) best = k;
			whole[best]++;
			scaled[best] = -1;
		}
		indices = new Color32( bone[0], bone[1], bone[2], bone[3] );
		weights = new Color32( (byte)whole[0], (byte)whole[1], (byte)whole[2], (byte)whole[3] );
	}

	/// <summary>Per-vertex tangents from the triangles' UV derivatives, for meshes the format gives none for.</summary>
	static Vector4[] ComputeTangents( ModelMeshData data )
	{
		var count = data.Positions.Length;
		var tan = new Vector3[count];
		var bitan = new Vector3[count];
		if ( data.Uv0 is { } uv && uv.Length >= count )
		{
			for ( var i = 0; i + 2 < data.Indices.Length; i += 3 )
			{
				int a = data.Indices[i], b = data.Indices[i + 1], c = data.Indices[i + 2];
				if ( (uint)a >= count || (uint)b >= count || (uint)c >= count ) continue;
				var e1 = data.Positions[b] - data.Positions[a];
				var e2 = data.Positions[c] - data.Positions[a];
				var d1 = uv[b] - uv[a];
				var d2 = uv[c] - uv[a];
				var det = d1.x * d2.y - d2.x * d1.y;
				if ( MathF.Abs( det ) < 1e-12f ) continue;
				var r = 1 / det;
				var s = (e1 * d2.y - e2 * d1.y) * r;
				var t = (e2 * d1.x - e1 * d2.x) * r;
				tan[a] += s; tan[b] += s; tan[c] += s;
				bitan[a] += t; bitan[b] += t; bitan[c] += t;
			}
		}
		var result = new Vector4[count];
		for ( var i = 0; i < count; i++ )
		{
			var n = data.Normals is { } normals && normals.Length > i ? normals[i] : Vector3.Up;
			var t = tan[i] - n * Vector3.Dot( n, tan[i] );
			if ( t.LengthSquared < 1e-12f )
				t = MathF.Abs( n.x ) < 0.9f ? Vector3.Cross( n, Vector3.Forward ) : Vector3.Cross( n, Vector3.Left );
			t = t.Normal;
			var w = Vector3.Dot( Vector3.Cross( n, t ), bitan[i] ) < 0 ? -1f : 1f;
			result[i] = new Vector4( t.x, t.y, t.z, w );
		}
		return result;
	}

	static (SkinnedVertex[] Vertices, int[] Indices) CreateBox( BBox box )
	{
		var vertices = new List<SkinnedVertex>();
		var indices = new List<int>();
		var min = box.Mins;
		var max = box.Maxs;
		void Face( Vector3 normal, Vector3 tangent, Vector3 a, Vector3 b, Vector3 c, Vector3 d )
		{
			var start = vertices.Count;
			var t = new Vector4( tangent.x, tangent.y, tangent.z, 1 );
			var index = new Color32( 0, 0, 0, 0 );
			var weight = new Color32( 255, 0, 0, 0 );
			vertices.Add( new SkinnedVertex( a, normal, t, new Vector2( 0, 0 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( b, normal, t, new Vector2( 1, 0 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( c, normal, t, new Vector2( 1, 1 ), index, weight, Color32.White ) );
			vertices.Add( new SkinnedVertex( d, normal, t, new Vector2( 0, 1 ), index, weight, Color32.White ) );
			// Counter-clockwise seen from outside (s&box's front face).
			indices.AddRange( [start, start + 1, start + 2, start, start + 2, start + 3] );
		}
		var (x0, y0, z0, x1, y1, z1) = (min.x, min.y, min.z, max.x, max.y, max.z);
		Face( Vector3.Up, Vector3.Forward, new( x0, y0, z1 ), new( x1, y0, z1 ), new( x1, y1, z1 ), new( x0, y1, z1 ) );
		Face( Vector3.Down, Vector3.Forward, new( x0, y1, z0 ), new( x1, y1, z0 ), new( x1, y0, z0 ), new( x0, y0, z0 ) );
		Face( Vector3.Forward, Vector3.Left, new( x1, y0, z0 ), new( x1, y1, z0 ), new( x1, y1, z1 ), new( x1, y0, z1 ) );
		Face( Vector3.Backward, Vector3.Right, new( x0, y1, z0 ), new( x0, y0, z0 ), new( x0, y0, z1 ), new( x0, y1, z1 ) );
		Face( Vector3.Left, Vector3.Backward, new( x1, y1, z0 ), new( x0, y1, z0 ), new( x0, y1, z1 ), new( x1, y1, z1 ) );
		Face( Vector3.Right, Vector3.Forward, new( x0, y0, z0 ), new( x1, y0, z0 ), new( x1, y0, z1 ), new( x0, y0, z1 ) );
		return (vertices.ToArray(), indices.ToArray());
	}

	/// <summary>
	/// The Source mount's skinned model vertex (Model.Geometry.cs). Its [StructLayout( LayoutKind.Sequential )] is left out:
	/// that attribute isn't on the whitelist, and sequential is a struct's default layout anyway.
	/// </summary>
	public struct SkinnedVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Color32 blendIndices, Color32 blendWeights, Color32 color )
	{
		[VertexLayout.Position]
		public Vector3 position = position;

		[VertexLayout.Normal]
		public Vector3 normal = normal;

		[VertexLayout.Tangent]
		public Vector4 tangent = tangent;

		[VertexLayout.TexCoord]
		public Vector2 texcoord = texcoord;

		[VertexLayout.BlendIndices]
		public Color32 blendIndices = blendIndices;

		[VertexLayout.BlendWeight]
		public Color32 blendWeights = blendWeights;

		[VertexLayout.Color]
		public Color32 color = color;

		public static readonly VertexAttribute[] Layout =
		[
			new( VertexAttributeType.Position, VertexAttributeFormat.Float32, 3 ),
			new( VertexAttributeType.Normal, VertexAttributeFormat.Float32, 3 ),
			new( VertexAttributeType.Tangent, VertexAttributeFormat.Float32, 4 ),
			new( VertexAttributeType.TexCoord, VertexAttributeFormat.Float32, 2 ),
			new( VertexAttributeType.BlendIndices, VertexAttributeFormat.UInt8, 4 ),
			new( VertexAttributeType.BlendWeights, VertexAttributeFormat.UInt8, 4 ),
			new( VertexAttributeType.Color, VertexAttributeFormat.UInt8, 4 )
		];
	}
}
