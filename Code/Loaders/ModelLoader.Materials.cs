using System;
using System.Runtime.CompilerServices;

namespace ApexMount;

/// <summary>
/// A model's materials and skins.
/// </summary>
partial class ModelLoader
{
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
}
