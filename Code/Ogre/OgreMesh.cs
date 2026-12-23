using System.Buffers.Binary;

namespace Kenshi.Ogre;

/// <summary>OGRE vertex element semantics (VertexElementSemantic).</summary>
internal enum VertexSemantic : ushort
{
	Position = 1,
	BlendWeights = 2,
	BlendIndices = 3,
	Normal = 4,
	Diffuse = 5,
	Specular = 6,
	TexCoord = 7,
	Binormal = 8,
	Tangent = 9,
}

/// <summary>OGRE vertex element types (VertexElementType), the subset Kenshi and its tools write.</summary>
internal enum VertexType : ushort
{
	Float1 = 0,
	Float2 = 1,
	Float3 = 2,
	Float4 = 3,
	Colour = 4,
	Short1 = 5,
	Short2 = 6,
	Short3 = 7,
	Short4 = 8,
	UByte4 = 9,
	ColourArgb = 10,
	ColourAbgr = 11,
}

internal readonly record struct VertexElement( ushort Source, VertexType Type, VertexSemantic Semantic, ushort Offset, ushort Index );

internal readonly record struct BoneAssignment( int Vertex, int Bone, float Weight );

internal sealed class VertexData
{
	public int Count;
	public List<VertexElement> Elements = new();
	public Dictionary<int, (int Stride, byte[] Data)> Buffers = new();

	public VertexElement? Find( VertexSemantic semantic, int index = 0 )
	{
		foreach ( var e in Elements )
			if ( e.Semantic == semantic && e.Index == index ) return e;
		return null;
	}

	/// <summary>Reads up to four components of an element as floats.</summary>
	public Vector4 Read( VertexElement e, int vertex )
	{
		if ( !Buffers.TryGetValue( e.Source, out var buffer ) ) return default;
		var s = buffer.Data.AsSpan( vertex * buffer.Stride + e.Offset );

		switch ( e.Type )
		{
			case VertexType.Float1: return new Vector4( F( s, 0 ), 0, 0, 0 );
			case VertexType.Float2: return new Vector4( F( s, 0 ), F( s, 1 ), 0, 0 );
			case VertexType.Float3: return new Vector4( F( s, 0 ), F( s, 1 ), F( s, 2 ), 0 );
			case VertexType.Float4: return new Vector4( F( s, 0 ), F( s, 1 ), F( s, 2 ), F( s, 3 ) );
			case VertexType.Short1: return new Vector4( S( s, 0 ), 0, 0, 0 );
			case VertexType.Short2: return new Vector4( S( s, 0 ), S( s, 1 ), 0, 0 );
			case VertexType.Short3: return new Vector4( S( s, 0 ), S( s, 1 ), S( s, 2 ), 0 );
			case VertexType.Short4: return new Vector4( S( s, 0 ), S( s, 1 ), S( s, 2 ), S( s, 3 ) );
			case VertexType.UByte4: return new Vector4( s[0], s[1], s[2], s[3] );
			// Colours are returned as RGBA in 0..1.
			case VertexType.Colour:
			case VertexType.ColourArgb: return new Vector4( s[2], s[1], s[0], s[3] ) / 255f; // 0xAARRGGBB little-endian
			case VertexType.ColourAbgr: return new Vector4( s[0], s[1], s[2], s[3] ) / 255f;
			default: return default;
		}

		static float F( ReadOnlySpan<byte> s, int i ) => BinaryPrimitives.ReadSingleLittleEndian( s[(i * 4)..] );
		static float S( ReadOnlySpan<byte> s, int i ) => BinaryPrimitives.ReadInt16LittleEndian( s[(i * 2)..] );
	}

	public static int Components( VertexType type ) => type switch
	{
		VertexType.Float1 or VertexType.Short1 => 1,
		VertexType.Float2 or VertexType.Short2 => 2,
		VertexType.Float3 or VertexType.Short3 => 3,
		_ => 4,
	};
}

internal sealed class SubMesh
{
	public string Material;
	public bool UseSharedVertices;
	public int[] Indices = [];
	public int OperationType = 4; // triangle list
	public VertexData Vertices;
	public List<BoneAssignment> BoneAssignments = new();
}

/// <summary>
/// Reader for OGRE binary meshes. Kenshi ships MeshSerializer v1.41, v1.8 and v1.100 files;
/// the chunks we need (geometry, submeshes, bone assignments, skeleton link) are identical
/// across those versions, everything else is skipped by its length.
/// </summary>
internal sealed class OgreMesh
{
	const ushort M_MESH = 0x3000;
	const ushort M_SUBMESH = 0x4000;
	const ushort M_SUBMESH_OPERATION = 0x4010;
	const ushort M_SUBMESH_BONE_ASSIGNMENT = 0x4100;
	const ushort M_SUBMESH_TEXTURE_ALIAS = 0x4200;
	const ushort M_GEOMETRY = 0x5000;
	const ushort M_GEOMETRY_VERTEX_DECLARATION = 0x5100;
	const ushort M_GEOMETRY_VERTEX_ELEMENT = 0x5110;
	const ushort M_GEOMETRY_VERTEX_BUFFER = 0x5200;
	const ushort M_GEOMETRY_VERTEX_BUFFER_DATA = 0x5210;
	const ushort M_MESH_SKELETON_LINK = 0x6000;
	const ushort M_MESH_BONE_ASSIGNMENT = 0x7000;

	public string Version;
	public VertexData SharedVertices;
	public List<SubMesh> SubMeshes = new();
	public List<BoneAssignment> BoneAssignments = new();
	public string SkeletonName;

	public static OgreMesh Read( ReadOnlySpan<byte> bytes )
	{
		var r = new OgreReader( bytes );
		var mesh = new OgreMesh { Version = r.Header() };

		while ( r.TryChunk( out var id, out var length ) )
		{
			if ( id == M_MESH )
			{
				mesh.ReadMesh( ref r );
				break;
			}

			r.Position += (int)length - OgreReader.ChunkHeaderSize;
		}

		return mesh;
	}

	void ReadMesh( ref OgreReader r )
	{
		r.Bool(); // skeletally animated

		while ( r.TryChunk( out var id, out var length ) )
		{
			int start = r.Position - OgreReader.ChunkHeaderSize;

			switch ( id )
			{
				case M_GEOMETRY:
					SharedVertices = ReadGeometry( ref r );
					break;
				case M_SUBMESH:
					SubMeshes.Add( ReadSubMesh( ref r ) );
					break;
				case M_MESH_SKELETON_LINK:
					SkeletonName = r.String();
					break;
				case M_MESH_BONE_ASSIGNMENT:
					BoneAssignments.Add( ReadBoneAssignment( ref r ) );
					break;
				default:
					// Bounds, LODs, name tables, edge lists, poses, animations, extremes...
					if ( length < OgreReader.ChunkHeaderSize ) return;
					r.Position = start + (int)length;
					break;
			}
		}
	}

	static BoneAssignment ReadBoneAssignment( ref OgreReader r )
	{
		int vertex = (int)r.UInt();
		int bone = r.UShort();
		float weight = r.Float();
		return new BoneAssignment( vertex, bone, weight );
	}

	static SubMesh ReadSubMesh( ref OgreReader r )
	{
		var sub = new SubMesh
		{
			Material = r.String(),
			UseSharedVertices = r.Bool(),
		};

		int indexCount = (int)r.UInt();
		bool wide = r.Bool();
		sub.Indices = new int[indexCount];

		for ( int i = 0; i < indexCount; i++ )
			sub.Indices[i] = wide ? (int)r.UInt() : r.UShort();

		if ( !sub.UseSharedVertices )
		{
			if ( !r.TryChunk( out var id, out _ ) || id != M_GEOMETRY )
				throw new InvalidDataException( "Submesh without its own geometry." );

			sub.Vertices = ReadGeometry( ref r );
		}

		while ( r.TryChunk( out var id, out var length ) )
		{
			switch ( id )
			{
				case M_SUBMESH_OPERATION:
					sub.OperationType = r.UShort();
					break;
				case M_SUBMESH_BONE_ASSIGNMENT:
					sub.BoneAssignments.Add( ReadBoneAssignment( ref r ) );
					break;
				case M_SUBMESH_TEXTURE_ALIAS:
					r.String();
					r.String();
					break;
				default:
					r.Rewind();
					return sub;
			}
		}

		return sub;
	}

	static VertexData ReadGeometry( ref OgreReader r )
	{
		var data = new VertexData { Count = (int)r.UInt() };

		while ( r.TryChunk( out var id, out var length ) )
		{
			if ( id == M_GEOMETRY_VERTEX_DECLARATION )
			{
				while ( r.TryChunk( out var elementId, out _ ) )
				{
					if ( elementId != M_GEOMETRY_VERTEX_ELEMENT )
					{
						r.Rewind();
						break;
					}

					data.Elements.Add( new VertexElement( r.UShort(), (VertexType)r.UShort(), (VertexSemantic)r.UShort(), r.UShort(), r.UShort() ) );
				}
			}
			else if ( id == M_GEOMETRY_VERTEX_BUFFER )
			{
				int bind = r.UShort();
				int stride = r.UShort();

				if ( !r.TryChunk( out var dataId, out _ ) || dataId != M_GEOMETRY_VERTEX_BUFFER_DATA )
					throw new InvalidDataException( "Vertex buffer without data." );

				data.Buffers[bind] = (stride, r.Bytes( stride * data.Count ).ToArray());
			}
			else
			{
				r.Rewind();
				break;
			}
		}

		return data;
	}
}
