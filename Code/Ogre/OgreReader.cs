using System.Buffers.Binary;
using System.Text;

namespace Kenshi.Ogre;

/// <summary>
/// Little-endian reader for OGRE's binary serializer formats (.mesh, .skeleton).
/// Files are a 0x1000 header with a version string, then chunks of
/// (ushort id, uint length including the 6 byte header).
/// </summary>
internal ref struct OgreReader
{
	public const int ChunkHeaderSize = 6;

	readonly ReadOnlySpan<byte> data;
	public int Position;

	public OgreReader( ReadOnlySpan<byte> data )
	{
		this.data = data;
		Position = 0;
	}

	public readonly int Length => data.Length;
	public readonly bool AtEnd => Position >= data.Length;
	public readonly ReadOnlySpan<byte> Data => data;

	public ushort UShort()
	{
		var v = BinaryPrimitives.ReadUInt16LittleEndian( data[Position..] );
		Position += 2;
		return v;
	}

	public uint UInt()
	{
		var v = BinaryPrimitives.ReadUInt32LittleEndian( data[Position..] );
		Position += 4;
		return v;
	}

	public float Float()
	{
		var v = BinaryPrimitives.ReadSingleLittleEndian( data[Position..] );
		Position += 4;
		return v;
	}

	public bool Bool() => data[Position++] != 0;

	/// <summary>OGRE strings are terminated by a newline.</summary>
	public string String()
	{
		var rest = data[Position..];
		int end = rest.IndexOf( (byte)'\n' );
		if ( end < 0 ) end = rest.Length;
		var s = Encoding.Latin1.GetString( rest[..end] );
		Position += Math.Min( rest.Length, end + 1 );
		return s;
	}

	public ReadOnlySpan<byte> Bytes( int count )
	{
		var s = data.Slice( Position, count );
		Position += count;
		return s;
	}

	public void Skip( int count ) => Position += count;

	/// <summary>Reads a chunk header, or returns false at the end of the data.</summary>
	public bool TryChunk( out ushort id, out uint length )
	{
		if ( Position + ChunkHeaderSize > data.Length )
		{
			id = 0;
			length = 0;
			return false;
		}

		id = UShort();
		length = UInt();
		return true;
	}

	/// <summary>Moves back over a chunk header that belongs to the parent.</summary>
	public void Rewind() => Position -= ChunkHeaderSize;

	/// <summary>Reads the file header and returns the serializer version string.</summary>
	public string Header()
	{
		if ( UShort() != 0x1000 ) throw new InvalidDataException( "Not an OGRE serialized file." );
		return String();
	}
}
