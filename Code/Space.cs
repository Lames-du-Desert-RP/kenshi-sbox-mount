namespace Kenshi;

/// <summary>
/// Converts from Kenshi's OGRE space (right-handed, Y up, 1 unit = 10 cm)
/// to s&amp;box space (right-handed, X forward, Z up, 1 unit = 1 inch).
/// The axis change is a pure rotation (z, x, y), so triangle winding is kept.
/// </summary>
internal static class Space
{
	/// <summary>Kenshi units are decimetres: 10 cm / 2.54 cm per inch.</summary>
	public const float Scale = 10f / 2.54f;

	public static Vector3 Direction( float x, float y, float z ) => new( z, x, y );
	public static Vector3 Position( float x, float y, float z ) => Direction( x, y, z ) * Scale;
	public static Rotation Rotate( float x, float y, float z, float w ) => new Rotation( z, x, y, w ).Normal;
}
