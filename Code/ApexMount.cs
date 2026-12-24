using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Apex Legends (Steam app 1172470). Its content is in Respawn RPaks (v8) under paks/Win64, with the large texture mips
/// streamed from .starpak files next to them. Registered: the models of the catalog paks
/// (<see cref="ModelRegistration"/>, <c>models/&lt;name&gt;.vmdl</c>), and the materials and textures of those paks and of
/// <see cref="TexturePaks"/> (<see cref="MaterialRegistration"/>, <c>materials/&lt;name&gt;.vmat</c>, <c>textures/.../&lt;name&gt;.vtex</c>).
/// A model's materials and textures are found by GUID in any indexed pak (<see cref="TryFindAsset"/>), as they're often
/// in another pak than the model, and built under their listed path when they have one (else <see cref="MaterialPath"/>).
/// What things are made of is listed too (<see cref="SurfaceRegistration"/>, <c>surfaces/&lt;name&gt;.surface</c>).
/// Sounds come from a bank of their own (<see cref="SoundBank"/>, <c>sounds/&lt;group&gt;/&lt;name&gt;.vsnd</c>), as do the sound events that
/// play them (<see cref="SoundEventRegistration"/>, <c>sounds/events/&lt;name&gt;.sound</c>), and particle effects are prefabs
/// (<see cref="EffectRegistration"/>, <c>particles/&lt;group&gt;/&lt;name&gt;.prefab</c>).
/// The pictures of its menus and HUD are textures (<see cref="UiImageRegistration"/>, <c>ui/&lt;name&gt;.vtex</c>).
/// </summary>
public sealed partial class GameMount : BaseGameMount
{
	public override string Ident => "apex";
	public override string Title => "Apex Legends";

	public const long AppId = 1172470;
	public override long? SteamAppId => AppId;

	/// <summary>Where the paks live, relative to the game's install folder.</summary>
	public const string PakDirectory = "paks/Win64";

	/// <summary>
	/// Paks whose materials and textures are listed besides those of <see cref="ModelRegistration.CatalogPaks"/> (see
	/// <see cref="MaterialRegistration"/>). Also indexed for GUID lookups.
	/// </summary>
	public static List<string> TexturePaks { get; } = ["common_early.rpak"];

	/// <summary>
	/// Paks indexed for GUID lookups (<see cref="TryFindAsset"/>) without registering anything from them, e.g. "common.rpak"
	/// for shared materials and textures. <see cref="TexturePaks"/> and every pak opened through <see cref="GetPak"/> (map paks
	/// included) are indexed anyway.
	/// </summary>
	public static List<string> IndexPaks { get; } = ["common.rpak", "common_mp.rpak"];

	BaseFileSystem _fileSystem;

	/// <summary>
	/// Every base pak name in paks/Win64. Patches like "common(01).rpak" aren't listed: a pak with a patch is opened
	/// from its newest patch (see <see cref="PakFileName"/>), under its base name.
	/// </summary>
	public IReadOnlyList<string> BasePaks => _basePaks;
	readonly List<string> _basePaks = [];

	SoundBank _sounds;

	/// <summary>Opens the game's sounds, to stay open until shutdown. Null when it has none.</summary>
	internal SoundBank OpenSounds() => _sounds ??= SoundBank.Open( this );

	/// <summary>
	/// Whether paks are read patched, as the game has them: from the patch patch_master.rpak names for them (else their
	/// highest numbered one). Off reads the base paks as shipped before the patches. Takes effect at the next mount.
	/// </summary>
	public static bool UsePatches { get; set; } = true;

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_fileSystem = context.GetFileSystem( AppId );
		IsInstalled = _fileSystem is not null && _fileSystem.DirectoryExists( PakDirectory );
	}

	protected override void Shutdown()
	{
		// Static caches that point back at this mount would keep it, its loaders and everything they built alive after
		// an unmount.
		ShaderSetReflection.ReleaseCaches();
		MapLoader.ReleaseIndexes();
		foreach ( var pak in _paks.Values )
		{
			if ( pak.IsValueCreated )
				pak.Value.Dispose();
		}
		_paks.Clear();
		foreach ( var starPak in _starPaks.Values )
		{
			if ( starPak.IsValueCreated )
				starPak.Value?.Dispose();
		}
		_starPaks.Clear();
		_sounds?.Dispose();
		_sounds = null;
		_basePaks.Clear();
		_patchFiles.Clear();
		lock ( _indexGate )
		{
			_guidIndex.Clear();
			_indexedPaks.Clear();
			_modelNames.Clear();
			_namedModels.Clear();
			_unnamedModels.Clear();
		}
		_indexBuilt = false;
		_models.Clear();
		_materials.Clear();
		_textures.Clear();
		_preparedModels.Clear();
		_preparedMaterials.Clear();
		_preparedTextures.Clear();
		_effectMaterials.Clear();
		_materialPaths = [];
		_texturePaths = [];
		_surfaceProperties = [];
		_surfaces = [];
		_uiImages = [];
	}

	protected override Task Mount( MountContext context )
	{
		Shutdown();
		if ( _fileSystem is null )
			return Task.CompletedTask;
		var mountTimer = System.Diagnostics.Stopwatch.StartNew();

		var patches = new List<string>();
		foreach ( var name in _fileSystem.FindFile( PakDirectory, "*.rpak" ).Order( StringComparer.OrdinalIgnoreCase ) )
		{
			var file = Path.GetFileName( name );
			if ( RPak.PatchNumber( file ) > 0 )
				patches.Add( file );
			else if ( !file.Contains( '(' ) )
				_basePaks.Add( file );
		}
		if ( UsePatches )
			FindPatches( patches );

		TryRegister( context, "Models", ModelRegistration.Register );
		TryRegister( context, "Materials and textures", MaterialRegistration.Register );
		GradingLoader.Register( this, context );
		TryRegister( context, "Surfaces", SurfaceRegistration.Register );
		TryRegister( context, "Maps", MapRegistration.Register );
		TryRegister( context, "Sounds", SoundRegistration.Register );
		TryRegister( context, "Sound events", SoundEventRegistration.Register );
		TryRegister( context, "Effects", EffectRegistration.Register );
		TryRegister( context, "Interface images", UiImageRegistration.Register );

		IsMounted = true;
		Log.Info( $"Apex: mounted in {mountTimer.ElapsedMilliseconds} ms; registered {ModelRegistration.LastReport}; {MaterialRegistration.LastReport}; {SoundRegistration.LastReport}; {SoundEventRegistration.LastReport}; {EffectRegistration.LastReport}; {UiImageRegistration.LastReport}." );
		return Task.CompletedTask;
	}

	delegate void Registration( GameMount mount, MountContext context );

	/// <summary>Registers one kind of asset. When its paks can't be read, the mount carries on with the others.</summary>
	void TryRegister( MountContext context, string what, Registration register )
	{
		try
		{
			register( this, context );
		}
		catch ( Exception e ) when ( e.IsUnreadable() || e is InvalidOperationException )
		{
			context.AddError( $"{what} were not registered: {e.Message}" );
		}
	}

	/// <summary>The mount-relative path a pak's texture is registered at.</summary>
	public static string TexturePath( string pakFolder, ulong guid ) => $"textures/{pakFolder}/{guid:x16}.vtex";

	/// <summary>
	/// The mount-relative path of a model: <c>models/&lt;name&gt;.vmdl</c> from its asset name ("mdl/props/x.rmdl" gives
	/// "models/props/x.vmdl"), or <c>models/&lt;pak&gt;/&lt;guid&gt;.vmdl</c> when the name isn't known.
	/// </summary>
	public static string ModelPath( string pakFolder, ulong guid, string name ) =>
		ModelKey( name ) is { Length: > 0 } key ? $"models/{key}.vmdl" : $"models/{pakFolder}/{guid:x16}.vmdl";

	/// <summary>The mount-relative path of a material by GUID, for materials not listed by name (see <see cref="GetMaterialPath"/>).</summary>
	public static string MaterialPath( ulong guid ) => $"materials/{guid:x16}.vmat";

	/// <summary>A pak's folder name in mount paths: "common_early.rpak" is "common_early".</summary>
	public static string PakFolder( string pakName ) => Path.GetFileNameWithoutExtension( pakName ).ToLowerInvariant();

	/// <summary>
	/// A model name without its folder prefix and extension, lower case with forward slashes: "mdl/Props/x.rmdl",
	/// "models/props/x.vmdl", "props/x.rmdl" and "props/x" are all "props/x". Null for an empty name.
	/// </summary>
	public static string ModelKey( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;
		name = name.Trim().Replace( '\\', '/' ).ToLowerInvariant();
		if ( name.StartsWith( "mount://" ) && name.IndexOf( '/', 8 ) is var slash and > 0 )
			name = name[(slash + 1)..];
		foreach ( var prefix in new[] { "mdl/", "models/" } )
			if ( name.StartsWith( prefix ) ) { name = name[prefix.Length..]; break; }
		foreach ( var extension in new[] { ".rmdl", ".vmdl", ".mdl" } )
			if ( name.EndsWith( extension ) ) { name = name[..^extension.Length]; break; }
		return name.Length == 0 ? null : name;
	}
}
