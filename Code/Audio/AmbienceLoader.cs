namespace Kenshi;

/// <summary>
/// One region's ambient loop (SFX_Amb_&lt;Region&gt;.bnk): its longest sound, the "bed" that Kenshi
/// plays in a loop, converted from Wwise Vorbis to Ogg the first time it is played.
/// </summary>
public sealed class AmbienceLoader( string bankFile, string name, uint soundId = 0 ) : ResourceLoader<KenshiMount>
{
	static WwiseVorbis.CodebookLibrary codebooks;
	static readonly object codebookLock = new();

	/// <summary>The game's executable: kenshi_x64.exe on Steam, another name in other stores (kenshi_GOG_x64.exe).</summary>
	static string Executable( BaseFileSystem fileSystem ) => fileSystem.FileExists( "kenshi_x64.exe" )
		? "kenshi_x64.exe" : fileSystem.FindFile( "/", "kenshi*x64.exe" ).FirstOrDefault() ?? "kenshi_x64.exe";

	/// <summary>The codebook library, read once from the user's own game executable.</summary>
	static WwiseVorbis.CodebookLibrary Codebooks( BaseFileSystem fileSystem )
	{
		lock ( codebookLock )
		{
			return codebooks ??= WwiseVorbis.LoadCodebooks( fileSystem.ReadAllBytes( Executable( fileSystem ) ).ToArray() );
		}
	}

	protected override object Load()
	{
		var bank = Host.FileSystem.ReadAllBytes( bankFile ).ToArray();
		var sounds = WwiseVorbis.BankSounds( bank );

		// A given sound of the bank (the weather bank: wind, rain, thunder...).
		if ( soundId != 0 )
		{
			if ( !sounds.TryGetValue( soundId, out var wem ) ) throw new InvalidDataException( $"Kenshi: no sound {soundId} in {bankFile}" );
			return SoundFile.FromOgg( $"kenshi/ambience/{name}.ogg", WwiseVorbis.ToOgg( wem, Codebooks( Host.FileSystem ) ), new SoundFile.LoadOptions { Loop = true } );
		}

		// The bed is the longest sound in the bank; the others are short one-shots.
		var bed = sounds.Values
			.Select( wem => (Wem: wem, Info: WwiseVorbis.Info( wem )) )
			.Where( x => x.Info is not null )
			.OrderByDescending( x => x.Info.Samples )
			.FirstOrDefault();
		if ( bed.Wem is null ) throw new InvalidDataException( $"Kenshi: no Wwise Vorbis sound in {bankFile}" );

		var ogg = WwiseVorbis.ToOgg( bed.Wem, Codebooks( Host.FileSystem ) );
		return SoundFile.FromOgg( $"kenshi/ambience/{name}.ogg", ogg, new SoundFile.LoadOptions { Loop = true } );
	}
}
