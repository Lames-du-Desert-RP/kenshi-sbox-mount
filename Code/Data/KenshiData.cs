using System.Buffers.Binary;

namespace Kenshi.Data;

/// <summary>
/// Textures a mesh is drawn with. Character bodies keep the head on a second UV tile (V below 0),
/// drawn with its own textures.
/// </summary>
/// <summary>A piece of clothing or armour: record id, name, Kenshi slot number, meshes and icon files.</summary>
internal sealed record ArmourRecord( string Id, string Name, int Slot, string MaleMesh, string FemaleMesh, string Icon );

internal sealed record MeshTextures( string Diffuse, string Normal, bool AlphaTest, string HeadDiffuse = null, string HeadNormal = null, HairChannels Hair = null );

/// <summary>Which channels (0 to 3: RGBA) of a hair texture hold a style's shade and coverage, and the coverage under which it is cut out.</summary>
internal sealed record HairChannels( int Shade, int Cover, float Cut );

/// <summary>A playable race: its title and the body meshes of each sex.</summary>
internal sealed record Race( string Title, string MaleMesh, string FemaleMesh );

/// <summary>
/// Index of Kenshi's loose files, plus what it takes to texture a mesh: Kenshi meshes mostly name
/// their material "StaticObject" and get their textures from the game data (.base / .mod files)
/// or, for older assets, from OGRE .material scripts.
/// </summary>
internal sealed class KenshiData
{
	/// <summary>Folders of the install that hold game content: the base game and local mods.</summary>
	public static readonly string[] Roots = ["data", "mods"];

	static readonly HashSet<string> TextureExtensions = [".dds", ".png", ".tga"];

	readonly Func<string, byte[]> read;
	readonly Func<string, Stream> open;
	readonly Dictionary<string, string> byPath = new();
	readonly Dictionary<string, List<string>> byName = new();
	readonly Dictionary<string, List<string>> texturesByDirectory = new();
	readonly Lazy<Dictionary<string, MeshTextures>> meshTextures;
	readonly Lazy<Dictionary<string, string>> materialScripts;

	/// <summary>Every file, relative to the install folder, with forward slashes.</summary>
	public List<string> Files { get; } = new();

	public KenshiData( BaseFileSystem fileSystem )
		: this( ListFiles( fileSystem ), file => fileSystem.ReadAllBytes( file ).ToArray(), file => fileSystem.OpenRead( file ) )
	{
	}

	/// <param name="files">Files relative to the install folder.</param>
	/// <param name="read">Reads one of those files.</param>
	/// <param name="open">Opens one of those files, to read a part of it.</param>
	public KenshiData( IEnumerable<string> files, Func<string, byte[]> read, Func<string, Stream> open = null )
	{
		this.read = read;
		this.open = open ?? (file => new MemoryStream( read( file ) ));

		foreach ( var raw in files )
		{
			var file = raw.Replace( '\\', '/' );
			var key = Normalize( file );
			if ( !byPath.TryAdd( key, file ) ) continue;

			Files.Add( file );
			Add( byName, Path.GetFileName( key ), file );

			if ( TextureExtensions.Contains( Path.GetExtension( key ) ) )
				Add( texturesByDirectory, Directory( key ), file );
		}

		meshTextures = new Lazy<Dictionary<string, MeshTextures>>( ReadGameData );
		materialScripts = new Lazy<Dictionary<string, string>>( ReadMaterialScripts );
	}

	static IEnumerable<string> ListFiles( BaseFileSystem fileSystem )
	{
		foreach ( var root in Roots )
		{
			if ( !fileSystem.DirectoryExists( root ) ) continue;
			foreach ( var relative in fileSystem.FindFile( root, "*", true ) )
				yield return $"{root}/{relative.Replace( '\\', '/' )}";
		}
	}

	static void Add( Dictionary<string, List<string>> map, string key, string value )
	{
		if ( !map.TryGetValue( key, out var list ) ) map[key] = list = new List<string>();
		list.Add( value );
	}

	/// <summary>Lower case, forward slashes, no leading ".\" as the game data writes it.</summary>
	public static string Normalize( string path )
	{
		path = path.Trim().Replace( '\\', '/' );
		while ( path.StartsWith( "./" ) ) path = path[2..];
		return path.TrimStart( '/' ).ToLowerInvariant();
	}

	static string Directory( string normalized )
	{
		int slash = normalized.LastIndexOf( '/' );
		return slash < 0 ? "" : normalized[..slash];
	}

	public byte[] ReadAllBytes( string file ) => read( file );

	public bool Exists( string file ) => file is not null && byPath.ContainsKey( Normalize( file ) );

	readonly Dictionary<string, bool> swizzled = new();

	/// <summary>
	/// True for a DXT5 normal map that keeps X in alpha and Y in green, with grey RGB (creatures and
	/// characters). A regular tangent space map is mostly blue: B stays near 255 while R and G vary.
	/// </summary>
	public bool IsSwizzledNormal( string file )
	{
		if ( file is null || !file.EndsWith( ".dds", StringComparison.OrdinalIgnoreCase ) ) return false;

		lock ( swizzled )
		{
			if ( swizzled.TryGetValue( file, out var known ) ) return known;
		}

		bool result = false;
		try
		{
			// A few hundred blocks spread over the texture are enough: reading all of it (up to 22 MB) is not worth it.
			using var stream = open( file );
			var b = new byte[128];
			if ( stream.Length > 128 + 16 && stream.ReadAtLeast( b, 128, false ) == 128 && b.AsSpan( 84, 4 ).SequenceEqual( "DXT5"u8 ) )
			{
				int blocks = (int)((stream.Length - 128) / 16);
				int step = Math.Max( 1, blocks / 256 );
				long difference = 0, blue = 0, count = 0;

				for ( int k = 0; k < blocks; k += step )
				{
					// Colour endpoint 0 of the block, RGB565.
					stream.Position = 128 + k * 16L + 8;
					if ( stream.ReadAtLeast( b.AsSpan( 0, 2 ), 2, false ) < 2 ) break;
					int c = BinaryPrimitives.ReadUInt16LittleEndian( b );
					int r = ((c >> 11) & 31) * 255 / 31, bl = (c & 31) * 255 / 31;
					difference += Math.Abs( r - bl );
					blue += bl;
					count++;
				}

				result = count > 0 && difference / count < 12 && blue / count < 215;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"Kenshi: couldn't inspect normal map {file}: {e.Message}" );
		}

		lock ( swizzled ) swizzled[file] = result;
		return result;
	}

	/// <summary>
	/// Finds the file a reference from the game data or a material script points at. Kenshi refers to the
	/// same texture as .tga, .png or .dds depending on the tool that wrote it, and scripts give bare names.
	/// </summary>
	public string Resolve( string reference, string nearFile = null ) => Resolve( reference, nearFile, true );

	string Resolve( string reference, string nearFile, bool allowHiSwap )
	{
		if ( string.IsNullOrWhiteSpace( reference ) ) return null;
		var key = Normalize( reference );

		foreach ( var candidate in WithTextureExtensions( key ) )
			if ( byPath.TryGetValue( candidate, out var file ) ) return file;

		var near = nearFile is null ? null : Directory( Normalize( nearFile ) );

		foreach ( var candidate in WithTextureExtensions( Path.GetFileName( key ) ) )
		{
			if ( !byName.TryGetValue( candidate, out var files ) ) continue;
			return files.FirstOrDefault( f => near is not null && Normalize( f ).StartsWith( near ) ) ?? files[0];
		}

		// The data often names the high resolution version (_HI) of a texture that only ships at
		// normal resolution, or the other way round.
		var ext = Path.GetExtension( key );
		var stem = key[..^ext.Length];
		if ( !allowHiSwap ) return null;
		return stem.EndsWith( "_hi" ) ? Resolve( stem[..^3] + ext, nearFile, false ) : Resolve( stem + "_hi" + ext, nearFile, false );
	}

	static IEnumerable<string> WithTextureExtensions( string key )
	{
		yield return key;
		var ext = Path.GetExtension( key );
		if ( !TextureExtensions.Contains( ext ) ) yield break;
		var stem = key[..^ext.Length];
		foreach ( var other in TextureExtensions )
			if ( other != ext ) yield return stem + other;
	}

	/// <summary>Finds the skeleton a mesh links to, which usually sits beside it.</summary>
	public string ResolveSkeleton( string meshFile, string skeletonName )
	{
		if ( string.IsNullOrWhiteSpace( skeletonName ) ) return null;
		var dir = Directory( Normalize( meshFile ) );
		var name = Normalize( skeletonName );

		if ( byPath.TryGetValue( $"{dir}/{name}", out var file ) ) return file;
		if ( byName.TryGetValue( Path.GetFileName( name ), out var files ) )
			return files.FirstOrDefault( f => Normalize( f ).StartsWith( dir ) ) ?? files[0];

		return null;
	}

	/// <summary>The textures for a submesh of a mesh, or null when nothing fits.</summary>
	public MeshTextures FindTextures( string meshFile, string materialName )
	{
		var key = Normalize( meshFile );
		if ( meshTextures.Value.TryGetValue( key, out var known ) ) return known;

		bool alphaTest = key.Contains( "foliage" ) || key.Contains( "/hair/" ) || key.Contains( "leaves" );

		if ( !string.IsNullOrEmpty( materialName ) && materialScripts.Value.TryGetValue( materialName, out var scripted ) )
		{
			var diffuse = Resolve( scripted, meshFile );
			if ( diffuse is not null ) return new MeshTextures( diffuse, GuessNormal( diffuse ), alphaTest );
		}

		// Des textures au nom du modèle, à côté de lui (furniture/materials/chest1.dds) : c'est le plus sûr,
		// avant de copier celles d'un autre modèle qui porte le même nom de fichier.
		if ( GuessTextures( key, alphaTest ) is { } named ) return named;

		// The same mesh is sometimes copied elsewhere (animal/meshes/noLOD/whale2.mesh).
		var name = "/" + Path.GetFileName( key );
		var copy = meshTextures.Value.FirstOrDefault( kv => kv.Key.EndsWith( name, StringComparison.Ordinal ) ).Value;
		if ( copy is not null ) return copy;

		if ( key.StartsWith( "data/items/weapons/" ) && defaultWeaponTextures is not null ) return defaultWeaponTextures;

		return GuessTextures( key, alphaTest ) ?? SiblingTextures( key ) ?? KnownTextures( key );
	}

	/// <summary>
	/// Des modèles dont ni le jeu ni leur dossier ne nomment la texture : on leur donne celle d'un
	/// modèle de la même famille.
	/// </summary>
	MeshTextures KnownTextures( string key )
	{
		// Les gisements de cuivre ont la même texture que ceux de fer.
		if ( key.StartsWith( "data/buildings/mining/raw" ) && meshTextures.Value.TryGetValue( "data/buildings/mining/rawore.mesh", out var ore ) )
			return ore;

		// La rampe intérieure des tours carrées est celle des tours rondes.
		if ( key.EndsWith( "/bravo-interior_ramp_level00.mesh" ) ) return FindTextures( key.Replace( "/bravo-", "/hpg-" ), null );

		// Old hair meshes the game no longer uses, and has no texture for: plain, in the character's hair colour.
		if ( key.Contains( "/hair/" ) ) return new MeshTextures( null, null, true, Hair: new HairChannels( -1, 3, 0.5f ) );

		return null;
	}

	Dictionary<string, List<string>> texturedByDirectory;

	/// <summary>
	/// Parts of the same building or prop set (Storm_House_05_Interior_MASK, moor07-stairs, ..._LODA)
	/// share their textures with a part the game data does name, so use the one with the longest
	/// common name prefix in the same folder.
	/// </summary>
	MeshTextures SiblingTextures( string key )
	{
		var known = meshTextures.Value;

		if ( texturedByDirectory is null )
		{
			var map = new Dictionary<string, List<string>>();
			foreach ( var mesh in known.Keys ) Add( map, Directory( mesh ), mesh );
			texturedByDirectory = map;
		}

		if ( !texturedByDirectory.TryGetValue( Directory( key ), out var siblings ) ) return null;

		var stem = Path.GetFileNameWithoutExtension( key );
		string best = null;
		int bestLength = 0;

		foreach ( var sibling in siblings )
		{
			var other = Path.GetFileNameWithoutExtension( sibling );
			int common = 0;
			while ( common < stem.Length && common < other.Length && stem[common] == other[common] ) common++;

			// Only count whole name parts, so "moor07-" doesn't match "moor03-".
			while ( common > 0 && common < stem.Length && char.IsLetterOrDigit( stem[common - 1] ) && char.IsLetterOrDigit( stem[common] ) ) common--;

			if ( common > bestLength )
			{
				best = sibling;
				bestLength = common;
			}
		}

		return best is not null && bestLength >= Math.Max( 5, stem.Length / 3 ) ? known[best] : null;
	}

	#region Name based guesses

	static readonly HashSet<string> DiffuseTokens = ["d", "dif", "diff", "diffuse", "c", "col", "color", "colour", "albedo", "tex", "texture"];
	static readonly HashSet<string> NormalTokens = ["n", "nm", "nml", "norm", "normal", "normals", "normalmap"];
	static readonly HashSet<string> NeutralTokens = ["hi", "lo", "f", "m"];

	enum TextureRole { None, Diffuse, Normal }

	static TextureRole Classify( string rest )
	{
		var tokens = rest.Split( ['_', '-', ' ', '.'], StringSplitOptions.RemoveEmptyEntries );
		var role = TextureRole.Diffuse;

		foreach ( var token in tokens )
		{
			if ( NormalTokens.Contains( token ) ) role = TextureRole.Normal;
			else if ( DiffuseTokens.Contains( token ) || NeutralTokens.Contains( token ) ) continue;
			else return TextureRole.None; // metalness, mask, specular, a different variant...
		}

		return role;
	}

	/// <summary>Looks for textures named after the mesh beside it or in a nearby texture folder.</summary>
	MeshTextures GuessTextures( string key, bool alphaTest )
	{
		var stem = Path.GetFileNameWithoutExtension( key );
		var stems = new List<string> { stem };
		foreach ( var suffix in new[] { "_female", "_male", "_f", "_m", " f", " m" } )
			if ( stem.EndsWith( suffix ) ) stems.Add( stem[..^suffix.Length] );

		var dir = Directory( key );
		var parent = Directory( dir );
		string[] dirs = [dir, $"{dir}/textures", $"{dir}/tex", $"{dir}/materials", parent, $"{parent}/textures", $"{parent}/tex", $"{parent}/materials"];

		foreach ( var s in stems )
		{
			string diffuse = null, normal = null;
			bool diffuseHi = false, normalHi = false;

			foreach ( var d in dirs )
			{
				if ( !texturesByDirectory.TryGetValue( d, out var textures ) ) continue;

				foreach ( var texture in textures )
				{
					var name = Path.GetFileNameWithoutExtension( texture ).ToLowerInvariant();
					if ( !name.StartsWith( s ) ) continue;

					var rest = name[s.Length..];
					if ( rest.Length > 0 && rest[0] is not ('_' or '-' or ' ') ) continue;

					bool hi = rest.Split( ['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries ).Contains( "hi" );
					switch ( Classify( rest ) )
					{
						case TextureRole.Diffuse when diffuse is null || (hi && !diffuseHi):
							diffuse = texture;
							diffuseHi = hi;
							break;
						case TextureRole.Normal when normal is null || (hi && !normalHi):
							normal = texture;
							normalHi = hi;
							break;
					}
				}

				if ( diffuse is not null ) break;
			}

			if ( diffuse is not null ) return new MeshTextures( diffuse, normal ?? GuessNormal( diffuse ), alphaTest );
		}

		return null;
	}

	/// <summary>Finds the normal map that goes with a diffuse texture, such as Rock_DIF.dds and Rock_NML.dds.</summary>
	string GuessNormal( string diffuse )
	{
		var key = Normalize( diffuse );
		var dir = Directory( key );
		var name = Path.GetFileNameWithoutExtension( key );

		(string From, string To)[] swaps =
		[
			("_dif", "_nml"), ("_diffuse", "_normal"), ("_diff", "_norm"), ("_d", "_n"), ("_color", "_normal"),
			("_c", "_n"), ("_col", "_n"),
		];

		foreach ( var (from, to) in swaps )
		{
			int at = name.LastIndexOf( from, StringComparison.Ordinal );
			if ( at < 0 ) continue;

			var candidate = name[..at] + to + name[(at + from.Length)..];
			var found = Resolve( $"{dir}/{candidate}.dds" );
			if ( found is not null ) return found;
		}

		return Resolve( $"{dir}/{name}_n.dds" ) ?? Resolve( $"{dir}/{name}_nml.dds" ) ?? Resolve( $"{dir}/{name}_normal.dds" );
	}

	#endregion

	#region Game data

	/// <summary>Keys of the game data that hold a mesh, and the kind of textures that go with it.</summary>
	static readonly Dictionary<string, char> MeshKeys = new()
	{
		["mesh"] = 'm',
		["phs or mesh"] = 'm',
		["male mesh"] = 'm',
		["distant mesh"] = 'm',
		["destroyed mesh"] = 'm',
		["ground mesh"] = 'm',
		["bare sword"] = 'm',
		["sheath"] = 'm',
		["mesh female"] = 'f',
		["female mesh"] = 'f',
		["leaves mesh"] = 'l',
	};

	/// <summary>One FCS record: its string id ("3386-TwoStorey.mod"), its strings and files, and the records it names as its material.</summary>
	sealed class Record
	{
		public string Id;
		public string Name;
		public Dictionary<string, string> Strings = new();
		public Dictionary<string, int> Ints = new();
		public List<string> Materials = new();

		/// <summary>Les pièces d'un bâtiment (records avec leur propre mesh), qui prennent sa matière.</summary>
		public List<string> Parts = new();
	}

	/// <summary>The base game's data files in the order the game loads them; later files override earlier ones.</summary>
	static readonly string[] BaseLoadOrder = ["data/gamedata.base", "data/newwworld.mod", "data/dialogue.mod", "data/rebirth.mod"];

	IEnumerable<string> GameDataFiles()
	{
		var data = Files.Where( f => Path.GetExtension( f ).ToLowerInvariant() is ".base" or ".mod" ).ToList();
		foreach ( var known in BaseLoadOrder )
			foreach ( var f in data.Where( f => Normalize( f ) == known ) )
				yield return f;
		foreach ( var f in data.Where( f => !BaseLoadOrder.Contains( Normalize( f ) ) ).OrderBy( f => f, StringComparer.OrdinalIgnoreCase ) )
			yield return f;
	}

	/// <summary>
	/// Reads the mesh to texture links of every record in the game data. A record holds its textures
	/// itself ("texture map", "normal map"...), or names a MATERIAL record that does; buildings and
	/// most items work the second way.
	/// </summary>
	Dictionary<string, MeshTextures> ReadGameData()
	{
		var records = new Dictionary<string, Record>();
		var versions = new List<Record>();

		foreach ( var file in GameDataFiles() )
		{
			byte[] bytes;
			try { bytes = ReadAllBytes( file ); }
			catch ( Exception e )
			{
				Log.Warning( $"Kenshi: couldn't read game data {file}: {e.Message}" );
				continue;
			}

			foreach ( var record in ReadRecords( bytes ) )
			{
				versions.Add( new Record { Id = record.Id, Name = record.Name, Strings = new( record.Strings ), Ints = new( record.Ints ), Materials = record.Materials.ToList(), Parts = record.Parts.ToList() } );

				if ( !records.TryGetValue( record.Id, out var merged ) )
				{
					records[record.Id] = record;
					continue;
				}

				// A later file changes only what it lists.
				foreach ( var (k, v) in record.Strings )
					if ( v.Length > 0 ) merged.Strings[k] = v;
				foreach ( var (k, v) in record.Ints )
					merged.Ints[k] = v;
				if ( record.Materials.Count > 0 ) merged.Materials = record.Materials;
				if ( record.Parts.Count > 0 ) merged.Parts = record.Parts;
			}
		}

		var result = new Dictionary<string, MeshTextures>();
		foreach ( var record in records.Values )
			AddRecord( result, records, record, null );

		// A later file can point a record at another mesh (rebirth.mod swaps dog1.mesh for dog.mesh).
		// The mesh it replaced still exists, and still goes with the textures it had.
		foreach ( var version in versions )
			AddRecord( result, records, version, records[version.Id] );

		// Les pièces d'un bâtiment (le métier à tisser...) n'ont souvent pas de matière à elles : elles
		// prennent celle du bâtiment qui les liste dans ses « parts ».
		foreach ( var building in records.Values.Where( r => r.Materials.Count > 0 && r.Parts.Count > 0 ) )
			foreach ( var partId in building.Parts )
				if ( records.TryGetValue( partId, out var part ) )
					AddRecord( result, records, part, building );

		// The in-game name of the record that uses each mesh, for titles.
		var titles = new Dictionary<string, string>();
		foreach ( var record in records.Values.Concat( versions ) )
		{
			if ( string.IsNullOrWhiteSpace( record.Name ) ) continue;
			foreach ( var key in MeshKeys.Keys )
				if ( record.Strings.TryGetValue( key, out var mesh ) && mesh.EndsWith( ".mesh", StringComparison.OrdinalIgnoreCase ) )
					titles.TryAdd( Normalize( mesh ), record.Name.Trim() );
		}
		meshTitles = titles;

		// L'icône de l'objet qui utilise chaque mesh : son champ « icon », sinon une image pré-rendue
		// de data/icons nommée d'après l'identifiant du record (« 1012-gamedata.base.<fabricant>.png »).
		var iconFiles = Files.Where( f => Normalize( f ).StartsWith( "data/icons/" ) && f.EndsWith( ".png", StringComparison.OrdinalIgnoreCase ) )
			.ToLookup( f => Path.GetFileName( Normalize( f ) ).Split( '.' )[0] + "." + Path.GetFileName( Normalize( f ) ).Split( '.' ).ElementAtOrDefault( 1 ) );
		var icons = new Dictionary<string, string>();
		string RecordIcon( Record record )
		{
			string icon = null;
			if ( record.Strings.TryGetValue( "icon", out var own ) && own.Length > 0 ) icon = Resolve( own );
			return icon ?? iconFiles[Normalize( record.Id )].OrderBy( f => f.Length ).FirstOrDefault();
		}
		// Comme pour les noms : aussi les versions d'origine des records qu'un mod a modifiés, pour
		// que l'ancien mesh garde son icône (Heavy Iron Club → blunt02).
		foreach ( var record in records.Values.Concat( versions ) )
		{
			var icon = RecordIcon( record );
			if ( icon is null ) continue;

			foreach ( var key in MeshKeys.Keys )
				if ( record.Strings.TryGetValue( key, out var mesh ) && mesh.EndsWith( ".mesh", StringComparison.OrdinalIgnoreCase ) )
					icons.TryAdd( Normalize( mesh ), icon );
		}
		meshIcons = icons;

		// Vêtements et armures : les records qui ont un emplacement (« slot ») et un mesh.
		var armours = new List<ArmourRecord>();
		foreach ( var record in records.Values )
		{
			if ( !record.Ints.TryGetValue( "slot", out var slot ) || string.IsNullOrWhiteSpace( record.Name ) ) continue;
			var male = Resolve( record.Strings.GetValueOrDefault( "mesh" ) ?? record.Strings.GetValueOrDefault( "male mesh" ) ?? "" );
			var female = Resolve( record.Strings.GetValueOrDefault( "female mesh" ) ?? record.Strings.GetValueOrDefault( "mesh female" ) ?? "" );
			if ( male is null && female is null ) continue;
			// L'icône de l'objet lui-même d'abord ; celle d'un autre objet au même mesh sinon.
			var icon = RecordIcon( record ) ?? icons.GetValueOrDefault( Normalize( male ?? female ) ) ?? (female is not null ? icons.GetValueOrDefault( Normalize( female ) ) : null);
			armours.Add( new ArmourRecord( record.Id, record.Name.Trim(), slot, male, female, icon ) );
		}
		Armours = armours;

		// Races: records with a body mesh for each sex among the character meshes.
		var races = new List<Race>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var record in records.Values )
		{
			var male = BodyMesh( record, "male mesh" );
			var female = BodyMesh( record, "female mesh" );
			if ( male is null && female is null ) continue;

			// The Greenlander race record kept the name of the tower it was copied from.
			var title = record.Name?.Trim() is { Length: > 0 } n && n != "tower1" ? n : "Greenlander";
			if ( seen.Add( title ) ) races.Add( new Race( title, male, female ) );
		}
		Races = races;

		// Weapons take their texture from the manufacturer chosen when they're made, and every
		// manufacturer texture fits every weapon. Prefer a high resolution one with a normal map.
		defaultWeaponTextures = records.Values
			.Select( r => (Diffuse: r.Strings.GetValueOrDefault( "texture map" ), Normal: r.Strings.GetValueOrDefault( "normal map" )) )
			.Where( t => t.Diffuse is not null && Normalize( t.Diffuse ).Contains( "items/weapons/tex/" ) && Resolve( t.Diffuse ) is not null )
			.OrderByDescending( t => string.IsNullOrEmpty( t.Normal ) ? 0 : 1 )
			.ThenByDescending( t => t.Diffuse.Contains( "_HI", StringComparison.OrdinalIgnoreCase ) ? 1 : 0 )
			.Select( t => new MeshTextures( Resolve( t.Diffuse ), Resolve( t.Normal ), false ) )
			.FirstOrDefault();

		return result;
	}

	Dictionary<string, string> meshTitles = new();
	Dictionary<string, string> meshIcons = new();

	/// <summary>Every piece of clothing or armour of the game data, with its slot.</summary>
	public IReadOnlyList<ArmourRecord> Armours { get { _ = meshTextures.Value; return armours; } private set => armours = value; }
	IReadOnlyList<ArmourRecord> armours = Array.Empty<ArmourRecord>();

	List<Race> races = new();

	/// <summary>Every race with a body mesh, from the game data.</summary>
	public List<Race> Races
	{
		get { _ = meshTextures.Value; return races; }
		private set => races = value;
	}

	string BodyMesh( Record record, string key )
	{
		if ( !record.Strings.TryGetValue( key, out var mesh ) || !Normalize( mesh ).StartsWith( "data/character/" ) ) return null;
		return byPath.GetValueOrDefault( Normalize( mesh ) ) ?? (byName.TryGetValue( Path.GetFileName( Normalize( mesh ) ), out var files ) ? files[0] : null);
	}

	/// <summary>The head texture beside a body texture: human_male_body_diffuse → human_male_head_diffuse(_HI).</summary>
	string HeadTexture( string bodyTexture )
	{
		if ( bodyTexture is null ) return null;
		var key = Normalize( bodyTexture );
		int at = key.LastIndexOf( "_body_", StringComparison.Ordinal );
		if ( at < 0 ) return null;
		return Resolve( key[..at] + "_head_" + key[(at + 6)..] );
	}
	MeshTextures defaultWeaponTextures;

	/// <summary>The in-game name of what uses a mesh ("Wakizashi", "Bull"), or null.</summary>
	/// <summary>Fichier d'icône de l'objet qui utilise ce mesh, ou null.</summary>
	public string FindIcon( string meshFile )
	{
		_ = meshTextures.Value;
		return meshIcons.GetValueOrDefault( Normalize( meshFile ) );
	}

	public string FindTitle( string meshFile )
	{
		_ = meshTextures.Value;
		return meshTitles.GetValueOrDefault( Normalize( meshFile ) );
	}

	void AddRecord( Dictionary<string, MeshTextures> result, Dictionary<string, Record> records, Record record, Record merged )
	{
		foreach ( var (key, kind) in MeshKeys )
		{
			if ( !record.Strings.TryGetValue( key, out var mesh ) || !mesh.EndsWith( ".mesh", StringComparison.OrdinalIgnoreCase ) )
				continue;
			if ( result.ContainsKey( Normalize( mesh ) ) ) continue;

			var textures = Textures( record.Strings, kind );
			if ( textures.Diffuse is null && merged is not null ) textures = Textures( merged.Strings, kind );

			foreach ( var id in record.Materials.Concat( merged?.Materials ?? [] ) )
			{
				if ( textures.Diffuse is not null ) break;
				if ( records.TryGetValue( id, out var material ) ) textures = Textures( material.Strings, 'm' );
			}

			var diffuseFile = Resolve( textures.Diffuse );
			if ( diffuseFile is null ) continue;

			var meshKey = Normalize( mesh );
			bool alphaTest = kind == 'l' || meshKey.Contains( "foliage" ) || meshKey.Contains( "/hair/" );
			var normalFile = Resolve( textures.Normal );
			string headDiffuse = null, headNormal = null;
			if ( meshKey.StartsWith( "data/character/" ) )
			{
				headDiffuse = HeadTexture( diffuseFile );
				headNormal = HeadTexture( normalFile );
			}

			// One hair texture packs several styles, one per channel: the record says which to read.
			HairChannels hair = null;
			if ( meshKey.Contains( "/hair/" ) && Ints( "hair diffuse channel" ) is int shade && Ints( "hair alpha channel" ) is int cover )
				hair = new HairChannels( shade, cover, (Ints( "alpha rejection" ) ?? 128) / 255f );

			int? Ints( string name ) => record.Ints.TryGetValue( name, out var v ) || (merged?.Ints.TryGetValue( name, out v ) ?? false) ? v : null;

			result.TryAdd( meshKey, new MeshTextures( diffuseFile, normalFile, alphaTest, headDiffuse, headNormal, hair ) );
		}
	}

	static (string Diffuse, string Normal) Textures( Dictionary<string, string> table, char kind )
	{
		return kind switch
		{
			'l' => (Get( "leaves texture" ), Get( "leaves normal" )),
			'f' => (Get( "texture map female" ) ?? Get( "body texture female" ) ?? Get( "texture map" ) ?? Get( "color map" ) ?? Get( "body texture male" ),
				Get( "nm female" ) ?? Get( "normal map" ) ?? Get( "nm male" )),
			_ => (Get( "texture map" ) ?? Get( "color map" ) ?? Get( "body texture male" ) ?? Get( "texture" ),
				Get( "normal map" ) ?? Get( "nm male" )),
		};

		string Get( string key ) => table.TryGetValue( key, out var v ) && v.Length > 0 ? v : null;
	}

	static bool IsRecordId( string s )
	{
		if ( s.Length < 6 || !char.IsAsciiDigit( s[0] ) ) return false;
		int dash = s.IndexOf( '-' );
		if ( dash < 1 ) return false;
		for ( int i = 0; i < dash; i++ )
			if ( !char.IsAsciiDigit( s[i] ) ) return false;
		return s.EndsWith( ".mod", StringComparison.OrdinalIgnoreCase ) || s.EndsWith( ".base", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>A length-prefixed string; names may hold any non-control byte.</summary>
	static bool TryString( byte[] b, int i, int maxLength, bool asciiOnly, out string value, out int next )
	{
		value = null;
		next = 0;
		if ( i + 4 > b.Length ) return false;

		int length = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i ) );
		if ( length < 1 || length > maxLength || i + 4 + length > b.Length ) return false;

		var span = b.AsSpan( i + 4, length );
		foreach ( var c in span )
			if ( c < 32 || c == 127 || (asciiOnly && c > 126) ) return false;

		value = System.Text.Encoding.Latin1.GetString( span );
		next = i + 4 + length;
		return true;
	}

	/// <summary>
	/// Splits a data file into records by their headers (name, string id, flags with the top bit set),
	/// then reads each record's strings and its "material" references. This avoids depending on the
	/// exact FCS layout, which changed between game versions.
	/// </summary>
	static List<Record> ReadRecords( byte[] b )
	{
		var headers = new List<(int Start, int Data, string Id, string Name)>();

		for ( int i = 0; i + 12 < b.Length; i++ )
		{
			if ( !TryString( b, i, 256, false, out var name, out var j ) ) continue;
			if ( !TryString( b, j, 128, true, out var id, out var k ) ) continue;
			if ( k + 4 > b.Length || !IsRecordId( id ) ) continue;

			// Records from the base game have the top bit set in their flags; ones a mod adds or
			// changes carry small values instead (0x10...). Anything else is not a header.
			uint flags = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( k ) );
			if ( (flags & 0x80000000) == 0 && flags > 0xFFFF ) continue;

			// A header follows the record's type and number, two small integers. A key / value pair
			// whose value happens to look like a record id follows text instead.
			if ( i < 8 ) continue;
			uint type = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( i - 8 ) );
			uint number = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( i - 4 ) );
			if ( type > 255 || number > 0xFFFFFF ) continue;

			headers.Add( (i, k + 4, id, name) );
			i = k + 3;
		}

		var records = new List<Record>( headers.Count );

		for ( int h = 0; h < headers.Count; h++ )
		{
			int start = headers[h].Data;
			int end = h + 1 < headers.Count ? headers[h + 1].Start : b.Length;
			var record = new Record { Id = headers[h].Id, Name = headers[h].Name };

			for ( int i = start; i + 8 < end; )
			{
				int next;
				// Before the strings: a number 0 also reads as an empty string.
				if ( TryHairNumber( b, i, end, out var hairKey, out var hairValue, out next ) )
				{
					record.Ints.TryAdd( hairKey, hairValue );
					i = next;
					continue;
				}

				if ( TryPair( b, i, out var key, out var value, out next ) && next <= end )
				{
					record.Strings.TryAdd( key, value );
					i = next;
					continue;
				}

				if ( TrySlot( b, i, end, out var slot ) )
				{
					record.Ints.TryAdd( "slot", slot );
					i += 12;
					continue;
				}

				if ( TryReferences( b, i, end, MaterialCategory, record.Materials, out next ) || TryReferences( b, i, end, PartsCategory, record.Parts, out next ) )
				{
					i = next;
					continue;
				}

				i++;
			}

			records.Add( record );
		}

		return records;
	}

	static readonly (string Name, byte[] Bytes)[] HairNumbers =
		new[] { "hair diffuse channel", "hair alpha channel", "alpha rejection" }.Select( n => (n, System.Text.Encoding.ASCII.GetBytes( n )) ).ToArray();

	/// <summary>One of the integer fields that describe a hair style: (int length, name, int value).</summary>
	static bool TryHairNumber( byte[] b, int i, int end, out string name, out int value, out int next )
	{
		foreach ( var (key, bytes) in HairNumbers )
		{
			next = i + 8 + bytes.Length;
			if ( next > end || BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i ) ) != bytes.Length || !b.AsSpan( i + 4, bytes.Length ).SequenceEqual( bytes ) ) continue;
			name = key;
			value = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i + 4 + bytes.Length ) );
			return value is >= 0 and <= 255;
		}

		name = null;
		value = next = 0;
		return false;
	}

	static readonly byte[] SlotKey = "slot"u8.ToArray();

	/// <summary>The integer "slot" field of an armour record: (int 4, "slot", int value).</summary>
	static bool TrySlot( byte[] b, int i, int end, out int slot )
	{
		slot = 0;
		if ( i + 12 > end ) return false;
		if ( BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i ) ) != 4 ) return false;
		if ( !b.AsSpan( i + 4, 4 ).SequenceEqual( SlotKey ) ) return false;
		slot = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i + 8 ) );
		return slot is >= 0 and <= 20;
	}

	static readonly byte[] MaterialCategory = "material"u8.ToArray();
	static readonly byte[] PartsCategory = "parts"u8.ToArray();

	/// <summary>Reads a reference list ("material", "parts"): name, count, then (record id, three ints) per reference.</summary>
	static bool TryReferences( byte[] b, int i, int end, byte[] category, List<string> into, out int next )
	{
		next = 0;
		if ( i + 12 + category.Length > end ) return false;
		if ( BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i ) ) != category.Length ) return false;
		if ( !b.AsSpan( i + 4, category.Length ).SequenceEqual( category ) ) return false;

		int p = i + 4 + category.Length;
		int count = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( p ) );
		if ( count is < 1 or > 64 ) return false;
		p += 4;

		var found = new List<string>();
		for ( int r = 0; r < count; r++ )
		{
			if ( !TryString( b, p, 128, true, out var id, out var after ) || !IsRecordId( id ) || after + 12 > end ) return false;
			found.Add( id );
			p = after + 12;
		}

		into.AddRange( found );
		next = p;
		return true;
	}

	static bool IsText( ReadOnlySpan<byte> s )
	{
		foreach ( var c in s )
			if ( c is < 32 or > 126 ) return false;
		return true;
	}

	/// <summary>An (int length, key, int length, value) pair of printable strings.</summary>
	static bool TryPair( byte[] b, int i, out string key, out string value, out int next )
	{
		key = value = null;
		next = 0;

		int keyLength = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i ) );
		if ( keyLength is < 1 or > 64 || i + 8 + keyLength > b.Length ) return false;

		var keySpan = b.AsSpan( i + 4, keyLength );
		if ( !IsText( keySpan ) ) return false;

		int valueLength = BinaryPrimitives.ReadInt32LittleEndian( b.AsSpan( i + 4 + keyLength ) );
		if ( valueLength is < 0 or > 512 || i + 8 + keyLength + valueLength > b.Length ) return false;

		var valueSpan = b.AsSpan( i + 8 + keyLength, valueLength );
		if ( !IsText( valueSpan ) ) return false;

		key = System.Text.Encoding.ASCII.GetString( keySpan );
		value = System.Text.Encoding.ASCII.GetString( valueSpan );
		next = i + 8 + keyLength + valueLength;
		return true;
	}

	#endregion

	#region Material scripts

	/// <summary>Material name to the first texture of its first pass, from every OGRE .material script.</summary>
	Dictionary<string, string> ReadMaterialScripts()
	{
		var result = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var file in Files )
		{
			if ( !file.EndsWith( ".material", StringComparison.OrdinalIgnoreCase ) ) continue;

			string text;
			try { text = System.Text.Encoding.Latin1.GetString( ReadAllBytes( file ) ); }
			catch { continue; }

			string material = null;

			foreach ( var raw in text.Split( '\n' ) )
			{
				var line = raw.Trim();
				int comment = line.IndexOf( "//", StringComparison.Ordinal );
				if ( comment >= 0 ) line = line[..comment].Trim();

				if ( line.StartsWith( "material ", StringComparison.OrdinalIgnoreCase ) )
				{
					material = line[9..].Trim();
					int inherit = material.IndexOf( " : ", StringComparison.Ordinal );
					if ( inherit >= 0 ) material = material[..inherit].Trim();
				}
				else if ( material is not null && line.StartsWith( "texture ", StringComparison.OrdinalIgnoreCase ) )
				{
					var texture = line[8..].Trim().Split( ' ', '\t' )[0];
					result.TryAdd( material, texture );
					material = null;
				}
			}
		}

		return result;
	}

	#endregion
}
