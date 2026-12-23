namespace Kenshi;

/// <summary>DDS textures (DXT1/3/5), decoded by the engine.</summary>
public sealed class DdsTextureLoader( string file ) : ResourceLoader<KenshiMount>
{
	protected override object Load() => TextureLoader.FromDds( Host.FileSystem, file );
}

/// <summary>PNG and TGA images, such as item icons and masks.</summary>
public sealed class ImageTextureLoader( string file ) : ResourceLoader<KenshiMount>
{
	protected override object Load()
	{
		var bytes = Host.FileSystem.ReadAllBytes( file ).ToArray();
		using var bitmap = file.EndsWith( ".tga", StringComparison.OrdinalIgnoreCase )
			? Bitmap.CreateFromTgaBytes( bytes )
			: Bitmap.CreateFromBytes( bytes );

		if ( bitmap is null ) throw new InvalidDataException( $"Invalid Kenshi image: {file}" );
		return bitmap.ToTexture();
	}
}
