using Kenshi.Data;
using Sandbox.Mounting;

namespace Kenshi;

/// <summary>
/// Mounts Kenshi (Lo-Fi Games, OGRE engine). Every .mesh becomes a model, every .dds/.png/.tga a texture.
/// Files are read straight from the user's install; nothing is converted ahead of time.
/// Mount de KenshiRP : version autonome (sans les prefabs du mode Sandbox) du mount Kenshi, chargée comme
/// addon par l'éditeur et par chaque client. Publie ses catalogues pour le jeu dans <see cref="CatalogPath"/>.
/// </summary>
public sealed class KenshiMount : BaseGameMount
{
	const long AppId = 233860;

	public override string Ident => "kenshi";
	public override string Title => "Kenshi";
	public override long? SteamAppId => AppId;

	/// <summary>Read-only file system rooted at the game's install folder.</summary>
	internal BaseFileSystem FileSystem { get; private set; }

	internal KenshiData Data { get; private set; }

	readonly Dictionary<string, Material> materials = new();
	readonly Dictionary<string, string> resourcePaths = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Kenshi bought elsewhere (GOG...): s&box only locates Steam games, so the player puts a folder link
	/// with this name in the game's data folder (see tools/Lier Kenshi GOG.bat).
	/// </summary>
	const string LinkedFolder = "kenshi";

	protected override void Initialize( InitializeContext context )
	{
		if ( context.IsAppInstalled( AppId ) ) FileSystem = context.GetFileSystem( AppId );
		if ( FileSystem?.DirectoryExists( "data" ) != true ) FileSystem = null;
		// Without a Steam install, the link can only be looked up once a game runs: Mount decides.
		IsInstalled = true;
	}

	/// <summary>The install linked in the running game's data folder, or null.</summary>
	static BaseFileSystem LinkedInstall()
	{
		var data = Sandbox.FileSystem.Data;
		return data?.DirectoryExists( $"{LinkedFolder}/data" ) == true ? data.CreateSubSystem( LinkedFolder ) : null;
	}

	protected override Task Mount( MountContext context )
	{
		FileSystem ??= LinkedInstall();
		if ( FileSystem is null )
		{
			context.AddError( "Kenshi not found: no Steam install, and no \"kenshi\" folder link in the game's data folder." );
			return Task.CompletedTask;
		}

		Data = new KenshiData( FileSystem );
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var file in Data.Files )
		{
			var ext = Path.GetExtension( file ).ToLowerInvariant();
			ResourceLoader loader;
			ResourceType type;

			switch ( ext )
			{
				case ".mesh":
					type = ResourceType.Model;
					// Skeletons are bind poses only, with no ragdoll bodies or joints to simulate.
					loader = new MeshLoader( file ) { Flags = ResourceFlags.NeverRagdoll };
					break;
				case ".dds":
					type = ResourceType.Texture;
					loader = new DdsTextureLoader( file );
					break;
				case ".png":
				case ".tga":
					type = ResourceType.Texture;
					loader = new ImageTextureLoader( file );
					break;
				default:
					continue;
			}

			var path = ResourcePath( file );
			if ( !used.Add( $"{type}:{path}" ) ) continue;

			resourcePaths[file] = path;
			context.Add( type, path, loader );
		}

		RegisterAmbience( context );
		RegisterRaces();
		RegisterWeapons();
		RegisterArmours();
		RegisterHairs();
		RegisterCatalog( context );

		IsMounted = true;
		return Task.CompletedTask;
	}

	/// <summary>Default hair for bodies that take it (humans and Shek), by sex.</summary>
	const string MaleHair = "data/character/hair/meshes/Hair03.mesh";
	const string FemaleHair = "data/character/hair/meshes/Haircut_Female01.mesh";

	/// <summary>
	/// Playable races found in the game data, for character creation: one entry per body mesh
	/// (races sharing a body would look the same), with the mounted model paths.
	/// </summary>
	public static IReadOnlyList<KenshiRace> Races { get; private set; } = Array.Empty<KenshiRace>();

	void RegisterRaces()
	{
		var list = new List<KenshiRace>();
		var bodies = new HashSet<string>();

		string ModelOf( string file )
		{
			if ( file is null ) return null;
			var match = Data.Files.FirstOrDefault( f => KenshiData.Normalize( f ) == KenshiData.Normalize( file ) );
			return match is not null && resourcePaths.TryGetValue( match, out var path ) ? $"mount://{Ident}/{path}.vmdl" : null;
		}

		foreach ( var race in Data.Races )
		{
			var male = ModelOf( race.MaleMesh );
			var female = ModelOf( race.FemaleMesh );
			if ( male is null && female is null ) continue;

			var key = KenshiData.Normalize( race.MaleMesh ?? race.FemaleMesh );
			if ( !bodies.Add( key ) ) continue;

			// Seuls les humains ont des cheveux (pas les Shek, ni les Ruches, ni les squelettes).
			bool takesHair = key.Contains( "/human/" ) || key.Contains( "/human_" );
			list.Add( new KenshiRace(
				race.Title,
				male ?? female,
				female ?? male,
				takesHair ? ModelOf( MaleHair ) : null,
				takesHair ? ModelOf( FemaleHair ) : null ) );
		}

		Races = list;
	}

	/// <summary>
	/// Icône du dossier items/weapons/_icons dont le nom ressemble le plus au mesh
	/// (« katana04fx » → katana04.png, « flattopper » → flattop.png), au moins 4 lettres en commun.
	/// </summary>
	string WeaponFolderIcon( string stem )
	{
		static int Common( string a, string b ) { int n = 0; while ( n < a.Length && n < b.Length && a[n] == b[n] ) n++; return n; }

		return Data.Files
			.Where( f => KenshiData.Normalize( f ).StartsWith( "data/items/weapons/_icons/" ) )
			.Select( f => (File: f, Score: Common( Path.GetFileNameWithoutExtension( KenshiData.Normalize( f ) ), stem )) )
			.Where( x => x.Score >= 4 )
			.OrderByDescending( x => x.Score )
			.Select( x => x.File )
			.FirstOrDefault();
	}

	/// <summary>
	/// Le prefab qui porte les catalogues (races, armes, vêtements, coiffures, barbes) en JSON dans sa
	/// métadonnée « Catalog ». Le jeu ne peut pas lire les types d'un mount : il passe par là.
	/// </summary>
	public const string CatalogPath = "kenshirp/catalog.prefab";

	void RegisterCatalog( MountContext context )
	{
		var json = Json.Serialize( new KenshiCatalogData( Races.ToList(), Weapons.ToList(), Armours.ToList(), Hairs.ToList(), Beards.ToList() ) );
		context.Add( ResourceType.PrefabFile, CatalogPath, new CatalogPrefabLoader( json ) );
	}

	/// <summary>Coiffures (avec squelette, pour suivre la tête) et barbes du jeu.</summary>
	public static IReadOnlyList<KenshiHair> Hairs { get; private set; } = Array.Empty<KenshiHair>();
	public static IReadOnlyList<KenshiHair> Beards { get; private set; } = Array.Empty<KenshiHair>();

	void RegisterHairs()
	{
		var hairs = new List<KenshiHair>();
		var beards = new List<KenshiHair>();

		foreach ( var file in Data.Files )
		{
			var key = KenshiData.Normalize( file );
			if ( !key.StartsWith( "data/character/hair/meshes/" ) || !key.EndsWith( ".mesh" ) ) continue;
			if ( key.Count( c => c == '/' ) != 4 ) continue; // pas les sous-dossiers (Bone_people...)

			var stem = Path.GetFileNameWithoutExtension( key );
			if ( stem.Contains( "attachment" ) || stem.Contains( "scalptest" ) ) continue;

			// Sans squelette, une coiffure ne peut pas suivre la tête : on l'écarte.
			if ( !Data.Exists( Path.ChangeExtension( file, ".skeleton" ) ) ) continue;
			if ( !resourcePaths.TryGetValue( file, out var path ) ) continue;

			var model = $"mount://{Ident}/{path}.vmdl";
			if ( stem.Contains( "beard" ) )
			{
				beards.Add( new KenshiHair( stem, model, false ) );
				continue;
			}

			bool female = stem.Contains( "female" ) || stem.EndsWith( "f" ) || stem.EndsWith( "fem" );
			hairs.Add( new KenshiHair( stem, model, female ) );
		}

		Hairs = hairs.OrderBy( h => h.Id ).ToList();
		Beards = beards.OrderBy( h => h.Id ).ToList();
	}

	/// <summary>Vêtements et armures du jeu, avec leur emplacement Kenshi (numéro brut).</summary>
	public static IReadOnlyList<KenshiArmour> Armours { get; private set; } = Array.Empty<KenshiArmour>();

	void RegisterArmours()
	{
		string Model( string file ) => file is not null && resourcePaths.TryGetValue( file, out var p ) ? $"mount://{Ident}/{p}.vmdl" : null;
		string Texture( string file ) => file is not null && resourcePaths.TryGetValue( file, out var p ) ? $"mount://{Ident}/{p}.vtex" : null;

		Armours = Data.Armours
			.Select( a => new KenshiArmour( ResourcePath( a.Id ).Replace( '.', '_' ), a.Name, a.Slot, Model( a.MaleMesh ), Model( a.FemaleMesh ), Texture( a.Icon ) ) )
			.Where( a => a.MaleModel is not null || a.FemaleModel is not null )
			.GroupBy( a => a.Title ).Select( g => g.First() )
			.OrderBy( a => a.Title )
			.ToList();
	}

	/// <summary>The region ambience loops: sounds/ambience/&lt;region&gt; (desert, plains, swamplands...).</summary>
	public static IReadOnlyList<string> Ambiences { get; private set; } = Array.Empty<string>();

	void RegisterAmbience( MountContext context )
	{
		var names = new List<string>();
		foreach ( var file in FileSystem.FindFile( "data/audio", "SFX_Amb_*.bnk" ) )
		{
			var bank = $"data/audio/{file}";
			var name = Path.GetFileNameWithoutExtension( file )["SFX_Amb_".Length..].Replace( "_Bank", "" ).ToLowerInvariant();
			context.Add( ResourceType.Sound, $"sounds/ambience/{name}", new AmbienceLoader( bank, name ) );
			names.Add( name );

			// The weather bank holds several loops (winds, rain, sand hiss) and thunder claps: each one on its
			// own, as sounds/ambience/weather/<id>.
			if ( name == "weather" )
			{
				var bytes = FileSystem.ReadAllBytes( bank ).ToArray();
				foreach ( var id in Kenshi.WwiseVorbis.BankSounds( bytes ).Keys )
					context.Add( ResourceType.Sound, $"sounds/ambience/weather/{id}", new AmbienceLoader( bank, $"weather_{id}", id ) );
			}
		}
		Ambiences = names;
	}

	/// <summary>Chemin de texture d'une image du jeu (« data/items/icons/Bread.png »), pour l'interface.</summary>
	public static string TexturePath( string file ) => $"mount://kenshi/{ResourcePath( file )}.vtex";

	/// <summary>Variants of a weapon mesh that aren't a weapon of their own.</summary>
	static readonly string[] WeaponVariants = ["_sheath", "_bare", "bolt", "_slack", "_drawn", "loaded", "unloaded"];

	/// <summary>Every blade, club and polearm of the game, with its in-game name, for shops.</summary>
	public static IReadOnlyList<KenshiWeapon> Weapons { get; private set; } = Array.Empty<KenshiWeapon>();

	void RegisterWeapons()
	{
		var list = new List<KenshiWeapon>();
		var seen = new HashSet<string>();

		foreach ( var file in Data.Files )
		{
			var key = KenshiData.Normalize( file );
			if ( !key.EndsWith( ".mesh" ) || !key.StartsWith( "data/items/weapons/mesh/" ) ) continue;

			var stem = Path.GetFileNameWithoutExtension( key );
			if ( WeaponVariants.Any( stem.Contains ) || !resourcePaths.TryGetValue( file, out var modelPath ) ) continue;

			var id = ResourcePath( stem ).Replace( '\'', '_' );
			if ( !seen.Add( id ) ) continue;

			var title = Data.FindTitle( file ) ?? System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase( stem.Replace( '_', ' ' ) );
			// Icône : celle des données du jeu, sinon celle du dossier _icons au nom du mesh.
			var iconFile = Data.FindIcon( file ) ?? WeaponFolderIcon( stem );
			string icon = iconFile is not null && resourcePaths.TryGetValue( iconFile, out var iconPath ) ? $"mount://{Ident}/{iconPath}.vtex" : null;

			// Un mesh qu'aucun objet du jeu n'utilise (ni nom ni icône, « Hacker08 ») n'est pas une vraie arme.
			if ( icon is null && Data.FindTitle( file ) is null ) continue;

			list.Add( new KenshiWeapon( id, title, $"mount://{Ident}/{modelPath}.vmdl", icon ) );
		}

		Weapons = list.OrderBy( w => w.Title ).ToList();
	}

	/// <summary>
	/// The path a file is mounted at: lower case, spaces replaced, since Kenshi's file names
	/// ("Barbarian Helmet.mesh") don't make good resource paths.
	/// </summary>
	static string ResourcePath( string file ) => file.Replace( '\\', '/' ).Replace( ' ', '_' ).ToLowerInvariant();

	/// <summary>Loads one of the mounted textures, going through the engine's resource cache.</summary>
	internal Texture LoadTexture( string file )
	{
		if ( file is null ) return null;
		if ( !resourcePaths.TryGetValue( file, out var path ) ) path = ResourcePath( file );

		try
		{
			var texture = Texture.Load( $"mount://{Ident}/{path}.vtex" );
			if ( texture is not null && texture.IsValid && !texture.IsError ) return texture;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Kenshi: couldn't load texture {file}: {e.Message}" );
		}

		Log.Warning( $"Kenshi: texture {file} didn't load" );
		return null;
	}

	Texture fallback;

	/// <summary>A light grey for meshes without a texture, so they don't render as the missing-texture grid.</summary>
	Texture Fallback => fallback ??= Texture.Create( 4, 4, ImageFormat.RGBA8888 )
		.WithData( Enumerable.Repeat( new byte[] { 160, 160, 160, 255 }, 16 ).SelectMany( x => x ).ToArray() )
		.Finish();

	Texture flatNormal;

	/// <summary>A tangent space normal pointing straight out, for meshes without a normal map.</summary>
	Texture FlatNormal => flatNormal ??= Texture.Create( 4, 4, ImageFormat.RGBA8888 )
		.WithData( Enumerable.Repeat( new byte[] { 128, 128, 255, 255 }, 16 ).SelectMany( x => x ).ToArray() )
		.Finish();

	/// <summary>A vector that picks one channel of a texture out of a dot product.</summary>
	static Vector4 Channel( int index ) => new( index == 0 ? 1f : 0f, index == 1 ? 1f : 0f, index == 2 ? 1f : 0f, index == 3 ? 1f : 0f );

	int materialCount;

	/// <summary>
	/// A shared material for a diffuse / normal pair, on the mount's own shader, which tints the texture
	/// by the vertex colour the way Kenshi does (props on the grey atlas get their colour from it).
	/// </summary>
	/// <param name="twoSided">
	/// Dessine aussi l'arrière des faces. Les murs de Kenshi n'ont qu'une face : sans ça, un bâtiment
	/// devient transparent vu de l'intérieur, ou quand la caméra recule dans un mur.
	/// </param>
	internal Material GetMaterial( MeshTextures textures, bool headTile = false, bool twoSided = false )
	{
		var key = textures is null ? $"default|{twoSided}" : $"{textures.Diffuse}|{textures.Normal}|{textures.AlphaTest}|{textures.Hair}|{headTile}|{twoSided}";

		lock ( materials )
		{
			if ( materials.TryGetValue( key, out var cached ) ) return cached;
		}

		int number = System.Threading.Interlocked.Increment( ref materialCount );
		var material = Material.Create( $"kenshi_{number}_{Path.GetFileNameWithoutExtension( textures?.Diffuse ?? "default" )}", "shaders/kenshi.shader" );

		if ( material is not null )
		{
			material.Set( "g_tColor", LoadTexture( textures?.Diffuse ) ?? Fallback );
			var normal = LoadTexture( textures?.Normal );
			material.Set( "g_tNormal", normal ?? FlatNormal );
			material.Set( "g_flNormalSwizzle", normal is not null && Data.IsSwizzledNormal( textures.Normal ) ? 1f : 0f );

			// Hair and beard textures are masks, coloured by the character's hair colour. The game data
			// says which channels each style reads; the unused leftovers (Hair03...) are plain grey with alpha.
			var diffuseKey = textures?.Diffuse is null ? "" : KenshiData.Normalize( textures.Diffuse );
			if ( textures?.Hair is not null || diffuseKey.Contains( "/hair/textures/" ) )
			{
				var hair = textures.Hair ?? new HairChannels( 0, 3, 0.5f );
				material.Set( "g_flHairMask", 1f );
				material.Set( "g_vHairShade", hair.Shade < 0 ? new Vector4( 0.3f, 0, 0, 0 ) : Channel( hair.Shade ) );
				material.Set( "g_vHairCover", Channel( hair.Cover ) );
				material.Set( "g_flHairCut", hair.Cut );
			}

			// Le visage : il reçoit le cuir chevelu et la barbe de base peints (voir le shader).
			if ( headTile ) material.Set( "g_flHeadTile", 1f );

			if ( twoSided ) material.SetFeature( "F_RENDER_BACKFACES", 1 );

			if ( textures?.AlphaTest == true )
			{
				// Foliage vertex colours carry wind and shading data rather than a tint.
				material.Set( "g_flVertexColor", 0f );
				material.SetFeature( "F_ALPHA_TEST", 1 );
				material.SetFeature( "F_RENDER_BACKFACES", 1 );
			}
		}

		lock ( materials )
		{
			if ( materials.TryGetValue( key, out var raced ) ) return raced;
			materials[key] = material;
		}

		return material;
	}

	protected override void Shutdown()
	{
		lock ( materials ) materials.Clear();
		base.Shutdown();
	}
}

/// <summary>A playable race: its title and the mounted models of each sex, with default hair.</summary>
public sealed record KenshiRace( string Title, string MaleModel, string FemaleModel, string MaleHair, string FemaleHair );

/// <summary>A melee weapon of the game: a stable id, its in-game name and its mounted model.</summary>
public sealed record KenshiWeapon( string Id, string Title, string Model, string Icon );

/// <summary>Un vêtement ou une armure : id stable, nom, emplacement Kenshi, modèles homme / femme, icône.</summary>
public sealed record KenshiArmour( string Id, string Title, int Slot, string MaleModel, string FemaleModel, string Icon );

/// <summary>Une coiffure ou une barbe : id (nom du fichier), modèle, et si c'est une coupe de femme.</summary>
public sealed record KenshiHair( string Id, string Model, bool Female );

/// <summary>Tout ce que le jeu doit savoir du contenu de Kenshi.</summary>
public sealed record KenshiCatalogData( List<KenshiRace> Races, List<KenshiWeapon> Weapons, List<KenshiArmour> Armours, List<KenshiHair> Hairs, List<KenshiHair> Beards );

/// <summary>Un prefab vide dont la métadonnée « Catalog » contient le catalogue en JSON.</summary>
public sealed class CatalogPrefabLoader( string json ) : ResourceLoader<KenshiMount>
{
	PrefabFile prefab;

	protected override object Load()
	{
		var builder = new PrefabBuilder()
			.WithName( Path )
			.WithMetadata( "Catalog", json );

		using ( builder.Scope() )
		{
			_ = new GameObject( true, "Catalogue Kenshi" );
		}

		return prefab = builder.Create();
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( prefab );
		base.Shutdown();
	}
}
