# Cree un lien vers une installation de Kenshi hors Steam (GOG...) dans le dossier de donnees de KenshiRP.
# Rien n'est copie ni modifie dans Kenshi. Pour l'annuler : supprimer le lien "kenshi" cree ici.
param(
	[string] $Kenshi,   # dossier de Kenshi (demande sinon)
	[string] $Sbox      # dossier de s&box (cherche dans Steam sinon)
)
$ErrorActionPreference = 'Stop'

function Select-Folder( [string] $text ) {
	Add-Type -AssemblyName System.Windows.Forms
	$dialog = New-Object System.Windows.Forms.FolderBrowserDialog
	$dialog.Description = $text
	$dialog.ShowNewFolderButton = $false
	if ( $dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK ) { return $dialog.SelectedPath }
	return $null
}

function Test-Kenshi( [string] $path ) {
	return $path -and (Test-Path -LiteralPath (Join-Path $path 'data\gamedata.base')) -and [bool](Get-ChildItem -LiteralPath $path -Filter 'kenshi*x64.exe' -File)
}

function Find-Sbox {
	$steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
	if ( -not $steam ) { return $null }
	$libraries = @( $steam )
	$list = Join-Path $steam 'steamapps\libraryfolders.vdf'
	if ( Test-Path -LiteralPath $list ) {
		$libraries += Select-String -LiteralPath $list -Pattern '"path"\s+"([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value -replace '\\\\', '\' }
	}
	foreach ( $library in $libraries ) {
		$folder = Join-Path $library 'steamapps\common\sbox'
		if ( Test-Path -LiteralPath (Join-Path $folder 'sbox.exe') ) { return $folder }
	}
	return $null
}

function Find-Gog {
	# Les jeux installes par GOG Galaxy, ou par l'installeur GOG, sont inscrits ici.
	foreach ( $key in Get-ChildItem 'HKLM:\SOFTWARE\WOW6432Node\GOG.com\Games' -ErrorAction SilentlyContinue ) {
		$path = (Get-ItemProperty $key.PSPath).path
		if ( Test-Kenshi $path ) { return $path }
	}
	return $null
}

try {
	if ( -not $Sbox ) { $Sbox = Find-Sbox }
	if ( -not $Sbox ) { $Sbox = Select-Folder 'Choisis le dossier de s&box' }
	if ( -not $Sbox -or -not (Test-Path -LiteralPath (Join-Path $Sbox 'data')) ) { throw 's&box est introuvable. Lance-le une fois, puis recommence.' }

	if ( -not $Kenshi ) { $Kenshi = Find-Gog }
	if ( -not $Kenshi ) { $Kenshi = Select-Folder 'Choisis le dossier de Kenshi (celui qui contient le dossier data)' }
	if ( -not (Test-Kenshi $Kenshi) ) { throw 'Ce dossier ne contient pas Kenshi (il doit contenir le jeu et data\gamedata.base).' }

	# Le jeu range ses donnees dans data\<editeur>\kenshirp : ce dossier existe apres une premiere connexion.
	$games = @( Get-ChildItem -LiteralPath (Join-Path $Sbox 'data') -Directory | ForEach-Object { Join-Path $_.FullName 'kenshirp' } | Where-Object { Test-Path -LiteralPath $_ } )
	if ( $games.Count -eq 0 ) { throw 'Rejoins une fois le serveur KenshiRP, quitte s&box, puis recommence.' }

	foreach ( $game in $games ) {
		$link = Join-Path $game 'kenshi'
		$existing = Get-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue
		if ( $existing -and $existing.LinkType -ne 'Junction' ) { throw "Un vrai dossier existe deja ici, je n'y touche pas : $link" }
		# Supprime le lien seulement, jamais ce qu'il contient.
		if ( $existing ) { [IO.Directory]::Delete( $link, $false ) }
		New-Item -ItemType Junction -Path $link -Target $Kenshi | Out-Null
		Write-Host "Lien cree : $link -> $Kenshi" -ForegroundColor Green
	}
	Write-Host 'Termine. Relance s&box et rejoins le serveur.'
}
catch {
	Write-Host $_.Exception.Message -ForegroundColor Red
	exit 1
}
