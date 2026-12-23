# kenshi-sbox-mount

Mount [s&box](https://sbox.game) pour **Kenshi**, utilisé par le serveur KenshiRP.

Il lit les modèles, textures et sons directement dans l'installation de Kenshi du joueur. Aucun fichier de
Kenshi n'est inclus dans ce dépôt, ni copié, ni modifié : il faut posséder le jeu.

## Installation

Il faut s&box (Steam) et Kenshi (Steam, GOG ou autre) sur le même ordinateur.

1. Ferme s&box.
2. Dans Steam : clic droit sur s&box > Gérer > Parcourir les fichiers locaux.
3. Place ce dépôt dans le dossier `mounts` de s&box, sous le nom `KenshiRP` (le fichier `.sbproj` doit être
   dans `sbox\mounts\KenshiRP`). Avec git, depuis le dossier de s&box :

   ```powershell
   git clone https://github.com/Lames-du-Desert-RP/kenshi-sbox-mount.git mounts/KenshiRP
   ```

4. Lance s&box et rejoins la partie.

Avec Kenshi sur Steam, c'est tout.

### Kenshi hors Steam (GOG...)

À la première connexion, le jeu affiche que Kenshi est introuvable : c'est normal.

1. Quitte s&box.
2. Lance `tools\Lier Kenshi GOG.bat` et choisis le dossier de Kenshi s'il le demande.
3. Relance s&box et rejoins la partie.

Le script crée seulement un lien vers ton installation de Kenshi.

## Contenu

| Dossier | Rôle |
|---|---|
| `Code/KenshiMount.cs` | Point d'entrée : enregistre les ressources et publie les catalogues |
| `Code/Data/` | Lecture des données du jeu et recherche des textures |
| `Code/Ogre/` | Lecture des modèles et squelettes OGRE |
| `Code/Loaders/` | Conversion en modèles et textures s&box |
| `Code/Audio/` | Conversion des sons Wwise en Ogg Vorbis |
| `Assets/shaders/` | Shader des matériaux de Kenshi |
| `tools/` | Lien vers une installation de Kenshi hors Steam |

L'identifiant du mount est `kenshi` : n'active pas en même temps un autre mount avec le même identifiant.

## Crédits

Kenshi est un jeu de Lo-Fi Games ; ce projet n'y est pas affilié. La conversion audio suit l'approche de
ww2ogg (Adam Gashlin) et de revorb.
