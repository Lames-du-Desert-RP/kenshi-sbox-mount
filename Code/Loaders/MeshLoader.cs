using System.Runtime.InteropServices;
using Kenshi.Data;
using Kenshi.Ogre;

namespace Kenshi;

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct StaticVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Vector2 texcoord2, Color32 color )
{
	[VertexLayout.Position] public Vector3 position = position;
	[VertexLayout.Normal] public Vector3 normal = normal;
	[VertexLayout.Tangent] public Vector4 tangent = tangent;
	[VertexLayout.TexCoord] public Vector2 texcoord = texcoord;
	[VertexLayout.TexCoord( 1 )] public Vector2 texcoord2 = texcoord2;
	[VertexLayout.Color] public Color32 color = color;
}

[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct SkinnedVertex( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 texcoord, Vector2 texcoord2, Color32 color, Color32 blendIndices, Color32 blendWeights )
{
	[VertexLayout.Position] public Vector3 position = position;
	[VertexLayout.Normal] public Vector3 normal = normal;
	[VertexLayout.Tangent] public Vector4 tangent = tangent;
	[VertexLayout.TexCoord] public Vector2 texcoord = texcoord;
	[VertexLayout.TexCoord( 1 )] public Vector2 texcoord2 = texcoord2;
	[VertexLayout.Color] public Color32 color = color;
	[VertexLayout.BlendIndices] public Color32 blendIndices = blendIndices;
	[VertexLayout.BlendWeight] public Color32 blendWeights = blendWeights;
}

/// <summary>Converts an OGRE .mesh, with its skeleton's bind pose when it has one, into a model.</summary>
public sealed class MeshLoader( string file ) : ResourceLoader<KenshiMount>
{
	/// <summary>Models larger than this (in inches) get mesh collision instead of a convex hull.</summary>
	const float HullLimit = 400f;

	protected override object Load()
	{
		var data = Host.Data;
		var mesh = OgreMesh.Read( data.ReadAllBytes( file ) );
		var builder = Model.Builder.WithName( Path );

		var skeleton = LoadSkeleton( mesh, out var handleToIndex, out var animations );
		bool skinned = skeleton is not null;

		if ( skinned )
		{
			foreach ( var (bone, model) in skeleton )
			{
				string parent = handleToIndex.TryGetValue( bone.Parent, out var p ) ? skeleton[p].Bone.Name : null;
				builder.AddBone( bone.Name, model.Position, model.Rotation, parent );
			}

			AddAnimations( builder, skeleton, animations );
		}

		var allPositions = new List<Vector3>();
		var allIndices = new List<int>();

		foreach ( var sub in mesh.SubMeshes )
		{
			var geometry = sub.UseSharedVertices ? mesh.SharedVertices : sub.Vertices;
			if ( geometry is null || sub.OperationType != 4 ) continue; // triangle lists only

			var assignments = sub.UseSharedVertices ? mesh.BoneAssignments : sub.BoneAssignments;
			var textures = data.FindTextures( file, sub.Material );

			foreach ( var (indices, head) in SplitHeadTile( geometry, sub.Indices, textures ) )
			{
			// Les modèles statiques (bâtiments, décors, armes) sont dessinés des deux côtés ; les personnages non.
			var material = head ? Host.GetMaterial( new MeshTextures( textures.HeadDiffuse, textures.HeadNormal, false ), headTile: true ) : Host.GetMaterial( textures, twoSided: !skinned );

			foreach ( var part in Part.Build( geometry, indices, skinned ? assignments : null ) )
			{
			if ( head ) part.ShiftV( 1f );
			var result = new Mesh( material ) { Bounds = BBox.FromPoints( part.Positions ) };

			if ( skinned )
			{
				var blend = part.Blend( assignments, handleToIndex );
				var vertices = new List<SkinnedVertex>( part.Count );
				for ( int i = 0; i < part.Count; i++ )
					vertices.Add( new SkinnedVertex( part.Positions[i], part.Normals[i], part.Tangents[i], part.Uv0[i], part.Uv1[i], part.Colors[i], blend[i].Indices, blend[i].Weights ) );
				result.CreateVertexBuffer( vertices.Count, vertices );
			}
			else
			{
				var vertices = new List<StaticVertex>( part.Count );
				for ( int i = 0; i < part.Count; i++ )
					vertices.Add( new StaticVertex( part.Positions[i], part.Normals[i], part.Tangents[i], part.Uv0[i], part.Uv1[i], part.Colors[i] ) );
				result.CreateVertexBuffer( vertices.Count, vertices );
			}

			result.CreateIndexBuffer( part.Indices.Count, part.Indices );
			builder.AddMesh( result );

			int offset = allPositions.Count;
			allPositions.AddRange( part.Positions );
			allIndices.AddRange( part.Indices.Select( x => x + offset ) );
			}
			}
		}

		if ( allIndices.Count >= 3 )
		{
			builder.AddTraceMesh( allPositions, allIndices );
			AddCollision( builder, allPositions, allIndices, skinned, file );
		}

		return builder.Create();
	}

	/// <summary>
	/// Character bodies keep the head on a second UV tile (V below 0) with its own texture. Splits the
	/// triangles into the body tile and the head tile when there is a head texture to draw it with.
	/// </summary>
	static IEnumerable<(int[] Indices, bool Head)> SplitHeadTile( VertexData geometry, int[] indices, MeshTextures textures )
	{
		var uv = geometry.Find( VertexSemantic.TexCoord );
		if ( textures?.HeadDiffuse is null || uv is not { } element )
		{
			yield return (indices, false);
			yield break;
		}

		var body = new List<int>( indices.Length );
		var head = new List<int>();

		for ( int t = 0; t + 2 < indices.Length; t += 3 )
		{
			int a = indices[t], b = indices[t + 1], c = indices[t + 2];
			if ( a >= geometry.Count || b >= geometry.Count || c >= geometry.Count ) continue;

			float v = (geometry.Read( element, a ).y + geometry.Read( element, b ).y + geometry.Read( element, c ).y) / 3f;
			var target = v < 0 ? head : body;
			target.Add( a );
			target.Add( b );
			target.Add( c );
		}

		if ( body.Count > 0 ) yield return (body.ToArray(), false);
		if ( head.Count > 0 ) yield return (head.ToArray(), true);
	}

	const float AnimationFrameRate = 30f;

	/// <summary>Animations that repeat; the rest (attacks, getting up, dying...) play once.</summary>
	static bool IsLooping( string name )
	{
		name = name.ToLowerInvariant();
		return name.Contains( "idle" ) || name.Contains( "walk" ) || name.Contains( "run" ) || name.Contains( "loop" )
			|| name.Contains( "breathing" ) || name.Contains( "strafe" ) || name == "sleep" || name.Contains( "swim" )
			|| name.Contains( "crawl" ) || name.Contains( "stance" );
	}

	/// <summary>Bones driven by the "upper" half of a split animation: the torso from Spine1 up, arms and head.</summary>
	static bool IsUpperBody( string bone )
	{
		// « Prop » : les os qui portent les armes (Prop2 dans la main droite), animés avec les bras.
		string[] upper = ["Spine1", "Spine2", "Neck", "Head", "Clavicle", "UpperArm", "Forearm", "Hand", "Finger", "Prop", "Ponytail", "Hair"];
		return upper.Any( u => bone.Contains( u, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>
	/// Kenshi plays human locomotion as two halves blended at runtime ("walk lower" for the legs and
	/// "walk upper" for the torso). A sequence plays one clip, so each pair becomes one full clip ("walk").
	/// The armed torso ("walk upper sword") makes a second clip with the same legs ("walk sword"), whose
	/// arms hold the weapon instead of swinging it along the arm.
	/// </summary>
	static List<OgreAnimation> CombineHalves( List<OgreAnimation> animations, List<(OgreBone Bone, Transform Model)> skeleton )
	{
		var byName = animations.GroupBy( a => a.Name, StringComparer.OrdinalIgnoreCase ).ToDictionary( g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase );
		var result = new List<OgreAnimation>();

		foreach ( var lower in animations )
		{
			if ( !lower.Name.EndsWith( " lower", StringComparison.OrdinalIgnoreCase ) ) continue;
			var name = lower.Name[..^" lower".Length];

			foreach ( var (upperName, combinedName) in new[] { (name + " upper", name), (name + " upper sword", name + " sword") } )
			{
				if ( byName.ContainsKey( combinedName ) || !byName.TryGetValue( upperName, out var upper ) ) continue;

				var combined = new OgreAnimation { Name = combinedName, Length = Math.Max( lower.Length, upper.Length ) };
				foreach ( var (bone, _) in skeleton )
				{
					bool top = IsUpperBody( bone.Name );
					var preferred = top ? upper : lower;
					var other = top ? lower : upper;
					if ( preferred.Tracks.TryGetValue( bone.Handle, out var keys ) || other.Tracks.TryGetValue( bone.Handle, out keys ) )
						combined.Tracks[bone.Handle] = keys;
				}

				result.Add( combined );
			}
		}

		return result;
	}

	static void AddAnimations( ModelBuilder builder, List<(OgreBone Bone, Transform Model)> skeleton, List<OgreAnimation> animations )
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var animation in animations.Concat( CombineHalves( animations, skeleton ) ) )
		{
			if ( animation.Tracks.Count == 0 || animation.Length <= 0 || !names.Add( animation.Name ) ) continue;

			var clip = builder.AddAnimation( animation.Name, AnimationFrameRate ).WithLooping( IsLooping( animation.Name ) );
			foreach ( var frame in OgreSkeleton.Sample( animation, skeleton, AnimationFrameRate ) )
				clip.AddFrame( frame );
		}
	}

	/// <summary>Smallest extent (inches) a convex hull needs on every axis; flatter shapes get a box.</summary>
	const float MinHullThickness = 0.5f;

	/// <summary>Directions sampled for a hull: at most as many points (the engine silently drops hulls with too many edges).</summary>
	const int HullDirections = 40;

	/// <summary>
	/// Large static models (buildings, rocks) collide with their triangles. Everything else, and anything
	/// with a skeleton, gets a single convex hull so it can be simulated as a prop.
	/// </summary>
	static void AddCollision( ModelBuilder builder, List<Vector3> positions, List<int> indices, bool skinned, string path )
	{
		var bounds = BBox.FromPoints( positions );
		var size = bounds.Size;

		// Les rochers sont petits à l'origine, mais on les agrandit beaucoup : une coque simplifiée s'y verrait.
		bool rock = path.Replace( '\\', '/' ).Contains( "/assets/rocks/", StringComparison.OrdinalIgnoreCase );
		if ( !skinned && (rock || Math.Max( size.x, Math.Max( size.y, size.z ) ) > HullLimit) )
		{
			// Les triangles d'une collision ne bloquent que de face. Les murs de Kenshi n'ont qu'une
			// face (vers l'extérieur) : sans leur double inversé, on traverse un bâtiment depuis l'intérieur.
			var doubleSided = new List<int>( indices.Count * 2 );
			doubleSided.AddRange( indices );
			for ( int t = 0; t + 2 < indices.Count; t += 3 )
			{
				doubleSided.Add( indices[t] );
				doubleSided.Add( indices[t + 2] );
				doubleSided.Add( indices[t + 1] );
			}
			builder.AddCollisionMesh( positions, doubleSided );
			return;
		}

		var thickness = Vector3.Max( size, new Vector3( MinHullThickness ) );
		if ( size.x < MinHullThickness || size.y < MinHullThickness || size.z < MinHullThickness )
		{
			builder.AddCollisionBox( thickness * 0.5f, bounds.Center );
			return;
		}

		// Au-delà d'une centaine d'arêtes, le moteur refuse la coque sans prévenir : on ne garde que les
		// points les plus avancés dans une quarantaine de directions, qui en dessinent le contour.
		var points = positions;
		if ( points.Count > HullDirections )
		{
			var outline = new HashSet<Vector3>();
			for ( int i = 0; i < HullDirections; i++ )
			{
				// Des directions réparties également sur une sphère.
				float z = 1f - (i + 0.5f) * 2f / HullDirections;
				float angle = i * 2.3999632f, around = MathF.Sqrt( 1f - z * z );
				var direction = new Vector3( MathF.Cos( angle ) * around, MathF.Sin( angle ) * around, z );
				outline.Add( positions.MaxBy( p => Vector3.Dot( p, direction ) ) );
			}
			points = outline.ToList();
		}

		builder.AddCollisionHull( points );
	}

	List<(OgreBone Bone, Transform Model)> LoadSkeleton( OgreMesh mesh, out Dictionary<int, int> handleToIndex, out List<OgreAnimation> animations )
	{
		handleToIndex = new Dictionary<int, int>();
		animations = new List<OgreAnimation>();
		if ( mesh.BoneAssignments.Count == 0 && mesh.SubMeshes.All( s => s.BoneAssignments.Count == 0 ) ) return null;

		// Hair and beards are skinned but don't name their skeleton; it sits beside them (Hair03.skeleton).
		var skeletonFile = Host.Data.ResolveSkeleton( file, mesh.SkeletonName ?? System.IO.Path.GetFileNameWithoutExtension( file ) + ".skeleton" );
		if ( skeletonFile is null ) return null;

		try
		{
			// Clothes and hair follow the body they are merged on: their copy of its 180 animations would never play.
			var folder = file.Replace( '\\', '/' );
			bool worn = folder.Contains( "/armour/", StringComparison.OrdinalIgnoreCase ) || folder.Contains( "/hair/", StringComparison.OrdinalIgnoreCase );
			var skeleton = OgreSkeleton.Read( Host.Data.ReadAllBytes( skeletonFile ), keyframes: !worn );
			var bones = skeleton.Flatten( out handleToIndex );
			if ( bones.Count == 0 || bones.Count > 255 ) return null;
			animations = skeleton.Animations;
			return bones;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Kenshi: couldn't read skeleton {skeletonFile} for {file}: {e.Message}" );
			return null;
		}
	}

	/// <summary>The vertices a submesh uses, converted to s&amp;box space and renumbered from zero.</summary>
	sealed class Part
	{
		public int Count => Positions.Count;
		public List<int> Source = new();
		public List<int> Indices = new();
		public List<Vector3> Positions = new();
		public List<Vector3> Normals = new();
		public List<Vector4> Tangents = new();
		public List<Vector2> Uv0 = new();
		public List<Vector2> Uv1 = new();
		public List<Color32> Colors = new();

		/// <summary>Most vertices in one engine mesh, so its indices fit in 16 bits.</summary>
		const int MaxVertices = 65535;

		/// <summary>
		/// Splits a submesh into parts of at most <see cref="MaxVertices"/> vertices. Kenshi exports most meshes
		/// unindexed (one vertex per triangle corner), so identical vertices are merged first: some animals
		/// and props would otherwise have 70,000+ vertices in one mesh.
		/// </summary>
		public static List<Part> Build( VertexData geometry, int[] sourceIndices, List<BoneAssignment> assignments )
		{
			var parts = new List<Part>();
			if ( geometry.Find( VertexSemantic.Position ) is null ) return parts;

			var canonical = Weld( geometry, assignments );
			var part = new Part();
			var remap = new Dictionary<int, int>();

			for ( int t = 0; t + 2 < sourceIndices.Length; t += 3 )
			{
				int a = sourceIndices[t], b = sourceIndices[t + 1], c = sourceIndices[t + 2];
				if ( a >= geometry.Count || b >= geometry.Count || c >= geometry.Count ) continue;

				a = canonical[a];
				b = canonical[b];
				c = canonical[c];

				int added = (remap.ContainsKey( a ) ? 0 : 1) + (remap.ContainsKey( b ) ? 0 : 1) + (remap.ContainsKey( c ) ? 0 : 1);
				if ( part.Source.Count + added > MaxVertices )
				{
					Finish( part, geometry, parts );
					part = new Part();
					remap.Clear();
				}

				part.Indices.Add( Map( a ) );
				part.Indices.Add( Map( b ) );
				part.Indices.Add( Map( c ) );
			}

			Finish( part, geometry, parts );
			return parts;

			int Map( int source )
			{
				if ( remap.TryGetValue( source, out var index ) ) return index;
				index = part.Source.Count;
				part.Source.Add( source );
				remap[source] = index;
				return index;
			}
		}

		/// <summary>For each vertex, the first vertex with the same bytes in every buffer (and the same bone weights).</summary>
		static int[] Weld( VertexData geometry, List<BoneAssignment> assignments )
		{
			var canonical = new int[geometry.Count];
			var buffers = geometry.Buffers.OrderBy( x => x.Key ).Select( x => x.Value ).ToArray();
			int size = buffers.Sum( b => b.Stride );

			ILookup<int, BoneAssignment> weights = assignments?.ToLookup( x => x.Vertex );
			var seen = new Dictionary<string, int>( geometry.Count );
			var key = new byte[size];

			for ( int v = 0; v < geometry.Count; v++ )
			{
				int o = 0;
				foreach ( var (stride, data) in buffers )
				{
					Array.Copy( data, v * stride, key, o, stride );
					o += stride;
				}

				var text = Convert.ToBase64String( key );
				if ( weights is not null )
					text += string.Join( ";", weights[v].OrderBy( x => x.Bone ).Select( x => $"{x.Bone}:{x.Weight}" ) );

				canonical[v] = seen.TryGetValue( text, out var first ) ? first : seen[text] = v;
			}

			return canonical;
		}

		static void Finish( Part part, VertexData geometry, List<Part> parts )
		{
			if ( part.Indices.Count < 3 ) return;
			part.Fill( geometry );
			parts.Add( part );
		}

		/// <summary>Reads and converts the attributes of the vertices in <see cref="Source"/>.</summary>
		void Fill( VertexData geometry )
		{
			var part = this;
			var position = geometry.Find( VertexSemantic.Position ).Value;
			var normal = geometry.Find( VertexSemantic.Normal );
			var tangent = geometry.Find( VertexSemantic.Tangent );
			var binormal = geometry.Find( VertexSemantic.Binormal );
			var uv0 = geometry.Find( VertexSemantic.TexCoord, 0 );
			var uv1 = geometry.Find( VertexSemantic.TexCoord, 1 );
			var color = geometry.Find( VertexSemantic.Diffuse );

			foreach ( var v in part.Source )
			{
				var p = geometry.Read( position, v );
				part.Positions.Add( Space.Position( p.x, p.y, p.z ) );

				var n = normal is { } ne ? geometry.Read( ne, v ) : default;
				var nrm = Space.Direction( n.x, n.y, n.z ).Normal;
				part.Normals.Add( nrm );

				var uv = uv0 is { } u0 ? geometry.Read( u0, v ) : default;
				part.Uv0.Add( new Vector2( uv.x, uv.y ) );

				var uv2 = uv1 is { } u1 ? geometry.Read( u1, v ) : uv;
				part.Uv1.Add( new Vector2( uv2.x, uv2.y ) );

				if ( color is { } ce )
				{
					var c = geometry.Read( ce, v );
					part.Colors.Add( new Color32( (byte)(c.x * 255), (byte)(c.y * 255), (byte)(c.z * 255), (byte)(c.w * 255) ) );
				}
				else
				{
					part.Colors.Add( new Color32( 255, 255, 255, 255 ) );
				}

				if ( tangent is { } te )
				{
					var t = geometry.Read( te, v );
					var dir = Space.Direction( t.x, t.y, t.z ).Normal;
					float sign = 1;

					if ( VertexData.Components( te.Type ) == 4 ) sign = t.w < 0 ? -1 : 1;
					else if ( binormal is { } be )
					{
						var bn = geometry.Read( be, v );
						sign = Vector3.Dot( Vector3.Cross( nrm, dir ), Space.Direction( bn.x, bn.y, bn.z ) ) < 0 ? -1 : 1;
					}

					part.Tangents.Add( new Vector4( dir.x, dir.y, dir.z, sign ) );
				}
			}

			// Some meshes have no normals, or zero / broken ones on a few vertices.
			if ( normal is null || part.Normals.Any( n => !IsUnit( n ) ) ) part.ComputeNormals( keepValid: normal is not null );
			if ( tangent is null || part.Tangents.Any( t => float.IsNaN( t.x ) || float.IsNaN( t.y ) || float.IsNaN( t.z ) ) ) part.ComputeTangents();
		}

		/// <summary>Moves texture coordinates by whole tiles, so a second tile samples its own texture.</summary>
		public void ShiftV( float amount )
		{
			for ( int i = 0; i < Count; i++ )
			{
				Uv0[i] += new Vector2( 0, amount );
				Uv1[i] += new Vector2( 0, amount );
			}
		}

		static bool IsUnit( Vector3 n ) => !float.IsNaN( n.x ) && !float.IsNaN( n.y ) && !float.IsNaN( n.z ) && MathF.Abs( n.Length - 1 ) < 0.01f;

		void ComputeNormals( bool keepValid )
		{
			var sums = new Vector3[Count];
			for ( int i = 0; i + 2 < Indices.Count; i += 3 )
			{
				int a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
				var n = Vector3.Cross( Positions[b] - Positions[a], Positions[c] - Positions[a] );
				sums[a] += n;
				sums[b] += n;
				sums[c] += n;
			}

			for ( int i = 0; i < Count; i++ )
			{
				if ( keepValid && IsUnit( Normals[i] ) ) continue;
				Normals[i] = sums[i].IsNearZeroLength ? Vector3.Up : sums[i].Normal;
			}
		}

		void ComputeTangents()
		{
			var tan = new Vector3[Count];
			var bit = new Vector3[Count];

			for ( int i = 0; i + 2 < Indices.Count; i += 3 )
			{
				int a = Indices[i], b = Indices[i + 1], c = Indices[i + 2];
				var e1 = Positions[b] - Positions[a];
				var e2 = Positions[c] - Positions[a];
				var d1 = Uv0[b] - Uv0[a];
				var d2 = Uv0[c] - Uv0[a];
				float det = d1.x * d2.y - d2.x * d1.y;
				if ( MathF.Abs( det ) < 1e-12f ) continue;

				float r = 1f / det;
				var t = (e1 * d2.y - e2 * d1.y) * r;
				var bt = (e2 * d1.x - e1 * d2.x) * r;
				tan[a] += t; tan[b] += t; tan[c] += t;
				bit[a] += bt; bit[b] += bt; bit[c] += bt;
			}

			Tangents.Clear();
			for ( int i = 0; i < Count; i++ )
			{
				var n = Normals[i];
				var t = tan[i] - n * Vector3.Dot( n, tan[i] );

				if ( t.IsNearZeroLength )
				{
					// Any direction perpendicular to the normal will do.
					t = Vector3.Cross( n, MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Forward );
				}

				t = t.Normal;
				float sign = Vector3.Dot( Vector3.Cross( n, t ), bit[i] ) < 0 ? -1 : 1;
				Tangents.Add( new Vector4( t.x, t.y, t.z, sign ) );
			}
		}

		/// <summary>Up to four bone influences per vertex, weights normalised to sum to 255.</summary>
		public (Color32 Indices, Color32 Weights)[] Blend( List<BoneAssignment> assignments, Dictionary<int, int> handleToIndex )
		{
			var influences = new List<(int Bone, float Weight)>[Count];
			var local = new Dictionary<int, int>( Count );
			for ( int i = 0; i < Count; i++ ) local[Source[i]] = i;

			foreach ( var a in assignments )
			{
				if ( !local.TryGetValue( a.Vertex, out var v ) ) continue;
				if ( !handleToIndex.TryGetValue( a.Bone, out var bone ) || a.Weight <= 0 ) continue;
				(influences[v] ??= new()).Add( (bone, a.Weight) );
			}

			var result = new (Color32, Color32)[Count];

			// Reused for every vertex: a stackalloc inside the loop would keep growing the stack
			// until the method returns and overflow it on meshes with tens of thousands of vertices.
			var bones = new byte[4];
			var weights = new byte[4];

			for ( int i = 0; i < Count; i++ )
			{
				var list = influences[i];
				if ( list is null || list.Count == 0 )
				{
					result[i] = (new Color32( 0, 0, 0, 0 ), new Color32( 255, 0, 0, 0 ));
					continue;
				}

				var top = list.OrderByDescending( x => x.Weight ).Take( 4 ).ToArray();
				float total = top.Sum( x => x.Weight );
				Array.Clear( bones );
				Array.Clear( weights );
				int sum = 0;

				for ( int k = 0; k < top.Length; k++ )
				{
					bones[k] = (byte)top[k].Bone;
					weights[k] = (byte)MathF.Round( top[k].Weight / total * 255f );
					sum += weights[k];
				}

				weights[0] = (byte)Math.Clamp( weights[0] + (255 - sum), 0, 255 );
				result[i] = (new Color32( bones[0], bones[1], bones[2], bones[3] ), new Color32( weights[0], weights[1], weights[2], weights[3] ));
			}

			return result;
		}
	}
}
