namespace Kenshi;

/// <summary>
/// Converts Kenshi's Wwise Vorbis sounds (.wem embedded in .bnk banks, Wwise bank v112, fmt size 0x42)
/// into standard Ogg Vorbis that the engine can decode.
///
/// The packets are kept as they are; only the Vorbis headers are rebuilt and the stream is re-paged,
/// following the approach of ww2ogg (Adam Gashlin, BSD licence) and revorb. Wwise strips the codebooks
/// from the setup header and keeps 10-bit ids into a library compiled into the game: we read that
/// library from the user's own kenshi_x64.exe, so nothing of Kenshi is shipped with this addon.
/// </summary>
public static class WwiseVorbis
{
	// ---------------- Bit I/O (Vorbis order: least significant bit first) ----------------

	sealed class BitReader( byte[] data, long bytePosition )
	{
		public long Bit = bytePosition * 8;

		public uint Read( int count )
		{
			uint value = 0;
			for ( int i = 0; i < count; i++ )
			{
				uint b = (uint)(data[Bit >> 3] >> (int)(Bit & 7)) & 1;
				value |= b << i;
				Bit++;
			}
			return value;
		}
	}

	sealed class BitWriter
	{
		readonly List<byte> output = new();
		long bit;

		public long Bits => bit;

		public void Write( uint value, int count )
		{
			for ( int i = 0; i < count; i++ )
			{
				if ( (bit & 7) == 0 ) output.Add( 0 );
				if ( ((value >> i) & 1) != 0 ) output[^1] |= (byte)(1 << (int)(bit & 7));
				bit++;
			}
		}

		public void WriteBytes( ReadOnlySpan<byte> bytes )
		{
			foreach ( var b in bytes ) Write( b, 8 );
		}

		public byte[] ToArray() => output.ToArray();
	}

	static int ILog( uint v )
	{
		int r = 0;
		while ( v != 0 ) { r++; v >>= 1; }
		return r;
	}

	static uint QuantValues( uint entries, uint dimensions )
	{
		int bits = ILog( entries );
		uint values = entries >> (int)((bits - 1) * (dimensions - 1) / dimensions);
		while ( true )
		{
			ulong acc = 1, acc1 = 1;
			for ( uint i = 0; i < dimensions; i++ ) { acc *= values; acc1 *= values + 1; }
			if ( acc <= entries && acc1 > entries ) return values;
			values = acc > entries ? values - 1 : values + 1;
		}
	}

	// ---------------- Codebook library, read from the game executable ----------------

	/// <summary>The executable's bytes and the file offset of each of its packed codebooks.</summary>
	public sealed record CodebookLibrary( byte[] Data, long[] Offsets );

	/// <summary>
	/// Finds Wwise's codebook table in the executable: 599 pointers in increasing order with small gaps,
	/// pointing to the packed codebooks. Found by a scan rather than fixed offsets, so a patch that moves
	/// it does not break anything.
	/// </summary>
	public static CodebookLibrary LoadCodebooks( byte[] exe )
	{
		int pe = BitConverter.ToInt32( exe, 0x3C );
		int sectionCount = BitConverter.ToUInt16( exe, pe + 6 );
		int optionalSize = BitConverter.ToUInt16( exe, pe + 20 );
		ulong imageBase = BitConverter.ToUInt64( exe, pe + 24 + 24 );

		var sections = new List<(uint VirtualSize, uint VirtualAddress, uint RawSize, uint RawPointer)>();
		for ( int i = 0; i < sectionCount; i++ )
		{
			int s = pe + 24 + optionalSize + 40 * i;
			sections.Add( (BitConverter.ToUInt32( exe, s + 8 ), BitConverter.ToUInt32( exe, s + 12 ), BitConverter.ToUInt32( exe, s + 16 ), BitConverter.ToUInt32( exe, s + 20 )) );
		}

		long ToFile( ulong address )
		{
			if ( address < imageBase ) return -1;
			ulong rva = address - imageBase;
			foreach ( var (vs, va, rs, rp) in sections )
				if ( rva >= va && rva < va + Math.Max( vs, rs ) ) return (long)(rva - va + rp);
			return -1;
		}

		const int TableSize = 599;
		int count = exe.Length / 8;
		int run = 0;
		for ( int i = 1; i < count; i++ )
		{
			long diff = (long)BitConverter.ToUInt64( exe, i * 8 ) - (long)BitConverter.ToUInt64( exe, (i - 1) * 8 );
			if ( diff > 0 && diff < 4000 ) { run++; continue; }

			if ( run == TableSize - 1 )
			{
				int start = i - TableSize;
				var offsets = new long[TableSize];
				bool valid = true;
				for ( int k = 0; k < TableSize && valid; k++ )
				{
					offsets[k] = ToFile( BitConverter.ToUInt64( exe, (start + k) * 8 ) );
					valid = offsets[k] >= 0;
				}
				// Keep the codebooks only, not the whole 35 MB executable. The last one has no end marker: 4000 bytes is
				// the largest gap the scan above accepts.
				if ( valid && offsets[^1] > offsets[0] )
				{
					long first = offsets[0], end = Math.Min( exe.Length, offsets[^1] + 4000 );
					return new CodebookLibrary( exe[(int)first..(int)end], offsets.Select( o => o - first ).ToArray() );
				}
				if ( valid ) return new CodebookLibrary( exe, offsets );
			}
			run = 0;
		}

		throw new InvalidDataException( "Kenshi: Wwise codebook table not found in kenshi_x64.exe" );
	}

	/// <summary>Unpacks one Wwise codebook into a full Vorbis codebook.</summary>
	static void RebuildCodebook( byte[] source, long offset, BitWriter w )
	{
		var r = new BitReader( source, offset );
		uint dimensions = r.Read( 4 ), entries = r.Read( 14 );
		w.Write( 0x564342, 24 ); w.Write( dimensions, 16 ); w.Write( entries, 24 );

		uint ordered = r.Read( 1 ); w.Write( ordered, 1 );
		if ( ordered != 0 )
		{
			w.Write( r.Read( 5 ), 5 );
			uint current = 0;
			while ( current < entries )
			{
				int bits = ILog( entries - current );
				uint number = r.Read( bits ); w.Write( number, bits );
				current += number;
			}
		}
		else
		{
			int lengthLength = (int)r.Read( 3 );
			uint sparse = r.Read( 1 ); w.Write( sparse, 1 );
			if ( lengthLength == 0 || lengthLength > 5 ) throw new InvalidDataException( "Kenshi: bad Wwise codebook" );
			for ( uint i = 0; i < entries; i++ )
			{
				uint present = 1;
				if ( sparse != 0 ) { present = r.Read( 1 ); w.Write( present, 1 ); }
				if ( present != 0 ) w.Write( r.Read( lengthLength ), 5 );
			}
		}

		uint lookup = r.Read( 1 ); w.Write( lookup, 4 );
		if ( lookup == 1 )
		{
			w.Write( r.Read( 32 ), 32 ); w.Write( r.Read( 32 ), 32 );
			int valueLength = (int)r.Read( 4 ); w.Write( (uint)valueLength, 4 ); w.Write( r.Read( 1 ), 1 );
			uint values = QuantValues( entries, dimensions );
			for ( uint i = 0; i < values; i++ ) w.Write( r.Read( valueLength + 1 ), valueLength + 1 );
		}
	}

	// ---------------- Ogg pages ----------------

	static readonly uint[] Crc = BuildCrc();

	static uint[] BuildCrc()
	{
		var table = new uint[256];
		for ( uint i = 0; i < 256; i++ )
		{
			uint r = i << 24;
			for ( int k = 0; k < 8; k++ ) r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
			table[i] = r;
		}
		return table;
	}

	sealed class OggWriter( uint serial )
	{
		public readonly MemoryStream Output = new();
		readonly List<(byte[] Packet, long Granule)> pending = new();
		uint sequence;
		bool first = true;

		public void Add( byte[] packet, long granule ) => pending.Add( (packet, granule) );

		void Page( List<byte> segments, List<byte> body, long granule, bool continued, bool last )
		{
			var page = new List<byte>( 27 + segments.Count + body.Count );
			page.AddRange( "OggS"u8.ToArray() );
			page.Add( 0 );
			page.Add( (byte)((continued ? 1 : 0) | (first ? 2 : 0) | (last ? 4 : 0)) );
			page.AddRange( BitConverter.GetBytes( granule ) );
			page.AddRange( BitConverter.GetBytes( serial ) );
			page.AddRange( BitConverter.GetBytes( sequence ) );
			page.AddRange( BitConverter.GetBytes( 0u ) );
			page.Add( (byte)segments.Count );
			page.AddRange( segments );
			page.AddRange( body );

			var bytes = page.ToArray();
			uint crc = 0;
			foreach ( var b in bytes ) crc = (crc << 8) ^ Crc[((crc >> 24) ^ b) & 0xFF];
			BitConverter.GetBytes( crc ).CopyTo( bytes, 22 );

			Output.Write( bytes );
			sequence++;
			first = false;
		}

		/// <summary>Writes the pending packets as pages of at most 255 segments.</summary>
		public void Flush( bool last = false )
		{
			var segments = new List<byte>();
			var body = new List<byte>();
			long granule = -1;
			bool continued = false;

			foreach ( var (packet, packetGranule) in pending )
			{
				int laces = packet.Length / 255 + 1;
				int position = 0;
				for ( int k = 0; k < laces; k++ )
				{
					if ( segments.Count == 255 )
					{
						Page( segments, body, granule, continued, false );
						continued = k > 0;
						segments.Clear(); body.Clear(); granule = -1;
					}

					int length = k < laces - 1 ? 255 : packet.Length % 255;
					segments.Add( (byte)length );
					for ( int b = 0; b < length; b++ ) body.Add( packet[position + b] );
					position += length;
				}
				granule = packetGranule;
			}

			pending.Clear();
			if ( segments.Count > 0 ) Page( segments, body, granule, continued, last );
		}
	}

	// ---------------- Conversion ----------------

	/// <summary>Channels, sample rate and length of a Wwise Vorbis sound.</summary>
	public sealed record WemInfo( int Channels, int Rate, int Samples );

	/// <summary>Reads the format of an embedded .wem (null if it isn't Wwise Vorbis in the known layout).</summary>
	public static WemInfo Info( byte[] wem )
	{
		if ( !TryChunks( wem, out var fmt, out _ ) || fmt.Size != 0x42 || BitConverter.ToUInt16( wem, fmt.Offset ) != 0xFFFF ) return null;
		return new WemInfo( BitConverter.ToUInt16( wem, fmt.Offset + 2 ), BitConverter.ToInt32( wem, fmt.Offset + 4 ), BitConverter.ToInt32( wem, fmt.Offset + 0x18 ) );
	}

	static bool TryChunks( byte[] wem, out (int Offset, int Size) fmt, out (int Offset, int Size) data )
	{
		fmt = default; data = default;
		if ( wem.Length < 12 || wem[0] != 'R' || wem[1] != 'I' || wem[2] != 'F' || wem[3] != 'F' ) return false;
		int o = 12;
		while ( o + 8 <= wem.Length )
		{
			string tag = System.Text.Encoding.ASCII.GetString( wem, o, 4 );
			int size = BitConverter.ToInt32( wem, o + 4 );
			if ( tag == "fmt " ) fmt = (o + 8, size);
			else if ( tag == "data" ) data = (o + 8, size);
			o += 8 + size + (size & 1);
		}
		return fmt.Size > 0 && data.Size > 0;
	}

	/// <summary>Converts one embedded .wem (Wwise Vorbis) to a complete Ogg Vorbis file.</summary>
	public static byte[] ToOgg( byte[] wem, CodebookLibrary codebooks )
	{
		if ( !TryChunks( wem, out var fmt, out var data ) || fmt.Size != 0x42 ) throw new InvalidDataException( "Kenshi: unsupported Wwise sound" );

		int channels = BitConverter.ToUInt16( wem, fmt.Offset + 2 );
		int rate = BitConverter.ToInt32( wem, fmt.Offset + 4 );
		int averageBytes = BitConverter.ToInt32( wem, fmt.Offset + 8 );
		int vorb = fmt.Offset + 0x18;
		int samples = BitConverter.ToInt32( wem, vorb );
		int setupOffset = BitConverter.ToInt32( wem, vorb + 0x10 );
		int audioOffset = BitConverter.ToInt32( wem, vorb + 0x14 );
		uint uid = BitConverter.ToUInt32( wem, vorb + 0x24 );
		int blocksize0 = wem[vorb + 0x28], blocksize1 = wem[vorb + 0x29];
		int dataStart = data.Offset, dataEnd = data.Offset + data.Size;

		var ogg = new OggWriter( uid == 0 ? 1 : uid );

		// Identification header.
		var w = new BitWriter();
		w.Write( 1, 8 ); w.WriteBytes( "vorbis"u8 );
		w.Write( 0, 32 ); w.Write( (uint)channels, 8 ); w.Write( (uint)rate, 32 );
		w.Write( 0, 32 ); w.Write( (uint)(averageBytes * 8), 32 ); w.Write( 0, 32 );
		w.Write( (uint)blocksize0, 4 ); w.Write( (uint)blocksize1, 4 ); w.Write( 1, 1 );
		ogg.Add( w.ToArray(), 0 );
		ogg.Flush();

		// Comment header.
		var vendor = "kenshirp wwise"u8;
		w = new BitWriter();
		w.Write( 3, 8 ); w.WriteBytes( "vorbis"u8 );
		w.Write( (uint)vendor.Length, 32 ); w.WriteBytes( vendor ); w.Write( 0, 32 ); w.Write( 1, 1 );
		ogg.Add( w.ToArray(), 0 );

		// Setup header: codebooks from the library, the rest copied with Wwise's shortened fields widened.
		int setup = dataStart + setupOffset;
		var r = new BitReader( wem, setup + 2 );
		var o = new BitWriter();
		o.Write( 5, 8 ); o.WriteBytes( "vorbis"u8 );

		uint Copy( int bits ) { uint v = r.Read( bits ); o.Write( v, bits ); return v; }

		uint codebookCount = r.Read( 8 ) + 1;
		o.Write( codebookCount - 1, 8 );
		for ( uint i = 0; i < codebookCount; i++ )
		{
			uint id = r.Read( 10 );
			RebuildCodebook( codebooks.Data, codebooks.Offsets[id], o );
		}

		o.Write( 0, 6 ); o.Write( 0, 16 ); // time domain transforms

		uint floors = Copy( 6 ) + 1;
		for ( uint f = 0; f < floors; f++ )
		{
			o.Write( 1, 16 ); // floor type 1
			uint partitions = Copy( 5 );
			var classes = new uint[partitions];
			uint maxClass = 0;
			for ( int p = 0; p < partitions; p++ ) { classes[p] = Copy( 4 ); maxClass = Math.Max( maxClass, classes[p] ); }

			var dimensions = new uint[partitions > 0 ? maxClass + 1 : 0];
			for ( uint c = 0; c < dimensions.Length; c++ )
			{
				dimensions[c] = Copy( 3 ) + 1;
				uint subclasses = Copy( 2 );
				if ( subclasses != 0 ) Copy( 8 );
				for ( int k = 0; k < (1 << (int)subclasses); k++ ) Copy( 8 );
			}

			Copy( 2 );
			int rangeBits = (int)Copy( 4 );
			foreach ( var c in classes )
				for ( uint k = 0; k < dimensions[c]; k++ ) Copy( rangeBits );
		}

		uint residues = Copy( 6 ) + 1;
		for ( uint i = 0; i < residues; i++ )
		{
			o.Write( r.Read( 2 ), 16 );
			Copy( 24 ); Copy( 24 ); Copy( 24 );
			uint classifications = Copy( 6 ) + 1;
			Copy( 8 );
			var cascade = new uint[classifications];
			for ( int c = 0; c < classifications; c++ )
			{
				uint low = Copy( 3 );
				uint high = Copy( 1 ) != 0 ? Copy( 5 ) : 0;
				cascade[c] = high << 3 | low;
			}
			foreach ( var c in cascade )
				for ( int k = 0; k < 8; k++ )
					if ( (c & (1 << k)) != 0 ) Copy( 8 );
		}

		uint mappings = Copy( 6 ) + 1;
		for ( uint i = 0; i < mappings; i++ )
		{
			o.Write( 0, 16 );
			uint submaps = 1;
			if ( Copy( 1 ) != 0 ) submaps = Copy( 4 ) + 1;
			if ( Copy( 1 ) != 0 )
			{
				uint steps = Copy( 8 ) + 1;
				int bits = ILog( (uint)channels - 1 );
				for ( uint s = 0; s < steps; s++ ) { Copy( bits ); Copy( bits ); }
			}
			if ( Copy( 2 ) != 0 ) throw new InvalidDataException( "Kenshi: bad Wwise mapping" );
			if ( submaps > 1 )
				for ( int c = 0; c < channels; c++ ) Copy( 4 );
			for ( uint s = 0; s < submaps; s++ ) { Copy( 8 ); Copy( 8 ); Copy( 8 ); }
		}

		uint modes = Copy( 6 ) + 1;
		var blockFlag = new uint[modes];
		for ( uint i = 0; i < modes; i++ )
		{
			blockFlag[i] = Copy( 1 );
			o.Write( 0, 16 ); o.Write( 0, 16 );
			Copy( 8 );
		}
		o.Write( 1, 1 ); // framing

		ogg.Add( o.ToArray(), 0 );
		ogg.Flush();

		// Audio packets: Wwise drops the packet type bit and the window flags; put them back, then
		// shift the rest of the packet (it now starts in the middle of a byte).
		int modeBits = ILog( modes - 1 );
		int[] blockSizes = [1 << blocksize0, 1 << blocksize1];
		int position = dataStart + audioOffset;
		int? previousFlag = null;
		int? previousSize = null;
		long granule = 0;
		var packets = new List<(byte[] Packet, long Granule)>();

		while ( position + 2 <= dataEnd )
		{
			int size = BitConverter.ToUInt16( wem, position );
			int payload = position + 2;
			int next = payload + size;
			if ( size == 0 || next > dataEnd ) break;

			var pr = new BitReader( wem, payload );
			var pw = new BitWriter();
			pw.Write( 0, 1 );
			uint mode = pr.Read( modeBits ); pw.Write( mode, modeBits );
			uint remainder = pr.Read( 8 - modeBits );
			int flag = (int)blockFlag[mode];
			if ( flag != 0 )
			{
				uint nextFlag = 0;
				if ( next + 2 < dataEnd && BitConverter.ToUInt16( wem, next ) != 0 )
					nextFlag = blockFlag[new BitReader( wem, next + 2 ).Read( modeBits )];
				pw.Write( (uint)(previousFlag ?? 0), 1 );
				pw.Write( nextFlag, 1 );
			}
			pw.Write( remainder, 8 - modeBits );

			var head = pw.ToArray();
			int headBits = (int)pw.Bits;
			int rest = size - 1;
			var packet = new byte[(headBits + 8 * rest + 7) / 8];
			Array.Copy( head, packet, head.Length );
			int shift = headBits & 7, at = headBits >> 3;
			for ( int b = 0; b < rest; b++ )
			{
				int value = wem[payload + 1 + b] << shift;
				packet[at + b] |= (byte)value;
				if ( shift != 0 && at + b + 1 < packet.Length ) packet[at + b + 1] |= (byte)(value >> 8);
			}

			int blockSize = blockSizes[flag];
			if ( previousSize is int ps ) granule += ps / 4 + blockSize / 4;
			previousSize = blockSize;
			previousFlag = flag;
			packets.Add( (packet, granule) );
			position = next;
		}

		if ( packets.Count == 0 ) throw new InvalidDataException( "Kenshi: empty Wwise sound" );
		packets[^1] = (packets[^1].Packet, Math.Min( packets[^1].Granule, samples ));

		int pageBytes = 0;
		for ( int i = 0; i < packets.Count; i++ )
		{
			ogg.Add( packets[i].Packet, packets[i].Granule );
			pageBytes += packets[i].Packet.Length;
			if ( pageBytes >= 4096 && i != packets.Count - 1 ) { ogg.Flush(); pageBytes = 0; }
		}
		ogg.Flush( last: true );

		return ogg.Output.ToArray();
	}

	// ---------------- Banks ----------------

	/// <summary>The sounds embedded in a Wwise bank (.bnk), by id.</summary>
	public static Dictionary<uint, byte[]> BankSounds( byte[] bank )
	{
		var result = new Dictionary<uint, byte[]>();
		int index = -1, indexSize = 0, data = -1;
		int o = 0;
		while ( o + 8 <= bank.Length )
		{
			string tag = System.Text.Encoding.ASCII.GetString( bank, o, 4 );
			int size = BitConverter.ToInt32( bank, o + 4 );
			if ( tag == "DIDX" ) { index = o + 8; indexSize = size; }
			else if ( tag == "DATA" ) data = o + 8;
			o += 8 + size;
		}

		if ( index < 0 || data < 0 ) return result;
		for ( int i = 0; i + 12 <= indexSize; i += 12 )
		{
			uint id = BitConverter.ToUInt32( bank, index + i );
			int offset = BitConverter.ToInt32( bank, index + i + 4 );
			int size = BitConverter.ToInt32( bank, index + i + 8 );
			result[id] = bank.AsSpan( data + offset, size ).ToArray();
		}
		return result;
	}
}
