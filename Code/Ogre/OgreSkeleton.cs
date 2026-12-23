namespace Kenshi.Ogre;

internal sealed class OgreBone
{
	public string Name;
	public int Handle;
	public int Parent = -1;
	public Vector3 Position; // OGRE space, relative to parent
	public Vector4 Orientation; // x, y, z, w
}

/// <summary>One keyframe of a bone track, relative to the bone's bind pose (OGRE space).</summary>
internal readonly record struct OgreKey( float Time, Vector4 Rotation, Vector3 Translation );

internal sealed class OgreAnimation
{
	public string Name;
	public float Length;
	public Dictionary<int, List<OgreKey>> Tracks = new();
}

/// <summary>
/// Reader for OGRE binary skeletons (Serializer v1.10 and v1.80): bones, their bind pose, and the
/// animations stored with them (Kenshi's animals carry walk / run / idle / attack...).
/// </summary>
internal sealed class OgreSkeleton
{
	const ushort SKELETON_BONE = 0x2000;
	const ushort SKELETON_BONE_PARENT = 0x3000;
	const ushort SKELETON_ANIMATION = 0x4000;
	const ushort SKELETON_ANIMATION_TRACK = 0x4100;
	const ushort SKELETON_ANIMATION_TRACK_KEYFRAME = 0x4110;

	public string Version;
	public Dictionary<int, OgreBone> Bones = new();
	public List<OgreAnimation> Animations = new();

	/// <summary>Reads only the names of the animations, without their keyframes.</summary>
	public static List<string> ReadAnimationNames( ReadOnlySpan<byte> bytes ) => Read( bytes, keyframes: false ).Animations.Select( a => a.Name ).ToList();

	public static OgreSkeleton Read( ReadOnlySpan<byte> bytes ) => Read( bytes, keyframes: true );

	public static OgreSkeleton Read( ReadOnlySpan<byte> bytes, bool keyframes )
	{
		var r = new OgreReader( bytes );
		var skeleton = new OgreSkeleton { Version = r.Header() };

		while ( r.TryChunk( out var id, out var length ) )
		{
			int start = r.Position - OgreReader.ChunkHeaderSize;

			if ( id == SKELETON_BONE )
			{
				var bone = new OgreBone
				{
					Name = r.String(),
					Handle = r.UShort(),
					Position = new Vector3( r.Float(), r.Float(), r.Float() ),
					Orientation = new Vector4( r.Float(), r.Float(), r.Float(), r.Float() ),
				};

				// An optional scale may follow. The skeleton writer leaves the bone's name out of the
				// chunk length (header + handle + position + orientation = 36, plus 12 with a scale),
				// so the length can't be used to skip the chunk. Accept the correct size as well.
				const int WithoutName = OgreReader.ChunkHeaderSize + 2 + 12 + 16;
				int read = r.Position - start;
				if ( length == WithoutName + 12 || (length != WithoutName && length == read + 12) )
					r.Skip( 12 );

				skeleton.Bones[bone.Handle] = bone;
			}
			else if ( id == SKELETON_BONE_PARENT )
			{
				int child = r.UShort();
				int parent = r.UShort();
				if ( skeleton.Bones.TryGetValue( child, out var bone ) ) bone.Parent = parent;
			}
			else if ( id == SKELETON_ANIMATION )
			{
				if ( length < OgreReader.ChunkHeaderSize || start + length > r.Length ) break;
				var animation = new OgreAnimation { Name = r.String(), Length = r.Float() };
				if ( keyframes ) ReadTracks( ref r, start + (int)length, animation );
				skeleton.Animations.Add( animation );
				r.Position = start + (int)length;
			}
			else
			{
				if ( length < OgreReader.ChunkHeaderSize ) break;
				r.Position = start + (int)length;
			}
		}

		return skeleton;
	}

	static void ReadTracks( ref OgreReader r, int end, OgreAnimation animation )
	{
		List<OgreKey> track = null;

		while ( r.Position + OgreReader.ChunkHeaderSize <= end && r.TryChunk( out var id, out var length ) )
		{
			int start = r.Position - OgreReader.ChunkHeaderSize;

			if ( id == SKELETON_ANIMATION_TRACK )
			{
				int bone = r.UShort();
				animation.Tracks[bone] = track = new List<OgreKey>();
				continue; // keyframes follow as the track's children
			}

			if ( id == SKELETON_ANIMATION_TRACK_KEYFRAME && track is not null )
			{
				float time = r.Float();
				var rotation = new Vector4( r.Float(), r.Float(), r.Float(), r.Float() );
				var translation = new Vector3( r.Float(), r.Float(), r.Float() );
				track.Add( new OgreKey( time, rotation, translation ) );
			}

			// Skips a keyframe's optional scale, base info chunks and anything unknown.
			if ( length < OgreReader.ChunkHeaderSize ) return;
			r.Position = start + (int)length;
		}
	}

	/// <summary>
	/// Samples an animation at a fixed rate into one array of parent-relative bone transforms per frame,
	/// in s&amp;box space and in the order of <paramref name="bones"/>.
	/// </summary>
	public static List<Transform[]> Sample( OgreAnimation animation, List<(OgreBone Bone, Transform Model)> bones, float frameRate )
	{
		// Kenshi stores stances as clips a frame or two long ("idle_stand_normal" is 0.03 s, with the
		// pose on its last key). Looping such a clip flips between two poses every frame, so hold the
		// final pose instead.
		bool holdPose = animation.Length < 0.1f;
		int frames = holdPose ? 2 : Math.Max( 2, (int)MathF.Ceiling( animation.Length * frameRate ) + 1 );
		var result = new List<Transform[]>( frames );

		for ( int f = 0; f < frames; f++ )
		{
			float time = holdPose ? animation.Length : Math.Min( animation.Length, f / frameRate );
			var pose = new Transform[bones.Count];

			for ( int b = 0; b < bones.Count; b++ )
			{
				var bone = bones[b].Bone;
				var position = bone.Position;
				var rotation = Space.Rotate( bone.Orientation.x, bone.Orientation.y, bone.Orientation.z, bone.Orientation.w );

				if ( animation.Tracks.TryGetValue( bone.Handle, out var keys ) && keys.Count > 0 )
				{
					var (translation, keyRotation) = Evaluate( keys, time );
					position += translation;
					rotation *= keyRotation; // OGRE: bind orientation * key rotation
				}

				pose[b] = new Transform( Space.Position( position.x, position.y, position.z ), rotation.Normal );
			}

			result.Add( pose );
		}

		return result;
	}

	static (Vector3 Translation, Rotation Rotation) Evaluate( List<OgreKey> keys, float time )
	{
		if ( time <= keys[0].Time ) return (keys[0].Translation, ToRotation( keys[0] ));
		if ( time >= keys[^1].Time ) return (keys[^1].Translation, ToRotation( keys[^1] ));

		int next = 1;
		while ( next < keys.Count - 1 && keys[next].Time < time ) next++;

		var a = keys[next - 1];
		var b = keys[next];
		float span = b.Time - a.Time;
		float t = span > 1e-6f ? (time - a.Time) / span : 0;

		return (Vector3.Lerp( a.Translation, b.Translation, t ), Rotation.Slerp( ToRotation( a ), ToRotation( b ), t ));
	}

	static Rotation ToRotation( OgreKey key ) => Space.Rotate( key.Rotation.x, key.Rotation.y, key.Rotation.z, key.Rotation.w );

	/// <summary>
	/// Bones ordered so every parent comes before its children, with each bone's model space transform
	/// in s&amp;box space. The returned map turns an OGRE bone handle into an index in that order.
	/// </summary>
	public List<(OgreBone Bone, Transform Model)> Flatten( out Dictionary<int, int> handleToIndex )
	{
		var result = new List<(OgreBone, Transform)>();
		handleToIndex = new Dictionary<int, int>();
		var children = Bones.Values.ToLookup( b => Bones.ContainsKey( b.Parent ) ? b.Parent : -1 );
		var stack = new Stack<(OgreBone Bone, Transform Parent)>();

		foreach ( var root in children[-1].OrderByDescending( b => b.Handle ) )
			stack.Push( (root, new Transform( Vector3.Zero, Rotation.Identity, 1 )) );

		while ( stack.Count > 0 )
		{
			var (bone, parent) = stack.Pop();
			if ( handleToIndex.ContainsKey( bone.Handle ) ) continue;

			var local = new Transform(
				Space.Position( bone.Position.x, bone.Position.y, bone.Position.z ),
				Space.Rotate( bone.Orientation.x, bone.Orientation.y, bone.Orientation.z, bone.Orientation.w ) );

			var model = parent.ToWorld( local );
			handleToIndex[bone.Handle] = result.Count;
			result.Add( (bone, model) );

			foreach ( var child in children[bone.Handle].OrderByDescending( b => b.Handle ) )
				stack.Push( (child, model) );
		}

		return result;
	}
}
