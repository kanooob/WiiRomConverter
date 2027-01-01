# Wii ROM Converter

Application Windows tout-en-un (un seul `.exe`, rien a installer) qui remplace la chaine
manuelle fichier -> Dolphin -> rangement -> GameTDB pour Wii / vWii.

## Utilisation

1. Lance `WiiRomConverter.exe` (ou glisse des fichiers directement sur l'exe).
2. Glisse tes fichiers/dossiers dans la fenetre.
3. Choisis la destination (par defaut Bureau\Wii - Pret a copier, ou directement la racine SD/FAT32).
4. Clique « Tout convertir », puis copie le CONTENU de la destination a la racine de la SD / partition FAT32,
   ou envoie-le directement a la console en reseau local (voir ci-dessous).

## Envoi direct Wii / vWii en reseau local

Sur la console, deux voies, au choix :

- **Via la Homebrew Channel (wiiload)** : ouvre la Homebrew Channel sur la Wii/vWii
  (ecran principal), puis dans l'app clique « Lancer WiiXplorer via Homebrew Channel ».
  L'app telecharge WiiXplorer depuis l'Open Shop Channel la premiere fois, l'envoie a la
  console qui le lance, attend que tu demarres son serveur FTP (menu reseau de WiiXplorer),
  le detecte tout seul, et tu peux envoyer. « Installer WiiXplorer sur la SD via HBC »
  installe WiiXplorer dans SD:/apps/wiixplorer (confirmation a l'ecran) pour les prochaines fois.
- **WiiXplorer deja installe** : lance-le, demarre son serveur FTP, puis « Detecter la Wii »
  (scan du reseau local, ports FTP et Homebrew Channel) ou tape l'IP affichee, « Tester », « Envoyer maintenant ».

Dossier console : `/usb` pour le disque de jeux, `/sd` pour la carte SD.
Les fichiers deja presents a la bonne taille sont sautes, un envoi interrompu reprend
ou il s'etait arrete, et l'envoi peut etre automatique apres conversion.
Vitesse honnete : le Wi-Fi Wii/vWii fait environ 0,5 a 1,5 Mio/s, un gros jeu Wii peut
prendre une heure. Pour une grosse bibliotheque, brancher le disque au PC reste imbattable ;
le reseau est parfait pour ajouter un jeu ou des jaquettes sans rien debrancher.
Note vWii : lance WiiXplorer depuis la Homebrew Channel en mode vWii pour atteindre la
partition FAT32 du disque ; en mode Wii U, cette partition est invisible.

## Conversions

| Entree | Sortie |
|---|---|
| Wii ISO | `wbfs/Titre [ID]/ID.wbfs` scrubbe, decoupe FAT32 `.wbf1`... si > 4 Go |
| Wii RVZ/WIA/GCZ/CISO/NKit | ISO via DolphinTool detecte automatiquement, puis WBFS comme ci-dessus |
| Wii WBFS | range/renomme proprement, redecoupe FAT32 si besoin |
| GameCube ISO/GCM/RVZ/WBFS | `games/Titre [ID]/game.iso` (`disc2.iso` pour le 2e disque), format Nintendont |
| ZIP | extrait automatiquement, contenu converti |
| 7Z/RAR | extrait via 7-Zip installe sur le PC |
| WAD | `wad/` + jaquette GameTDB si ID reconnu |
| NES/FDS, SNES, GB/GBC/GBA, Mega Drive/Master System/Game Gear, N64, NDS, PCE... | dossiers des emulateurs Wii (`fceugx/roms`, `snes9xgx/roms`, `vbagx/roms`, `genplus/roms`, `wii64/roms`...) |
| ISO sans en-tete Wii/GC (PS1...) | `wiisx/isos/` |

Jaquettes GameTDB 2D/3D/full/disc (region deduite de l'ID, FR d'abord pour les PAL)
dans `apps/usbloader_gx/images/` + `wiitdb.xml` dans `apps/usbloader_gx/`.

## Limites honnetes

- RVZ/WIA/GCZ/CISO/NKit : il faut Dolphin installe (ou `DolphinTool.exe` copie a cote de
  l'exe). Apres ca, plus besoin d'ouvrir Dolphin : l'outil l'appelle tout seul.
- Pas d'injection Virtual Console depuis une ROM retro : il faudrait un WAD de base
  officiel. Les ROMs retro vont dans les dossiers des emulateurs Wii, ce qui marche mieux.
- Une ISO Wii tronquee/NKit sans partitions completes est refusee avec un message clair
  plutot que de produire un WBFS corrompu.
- Les WAD sont copies, pas installes : installation via WAD manager ou EmuNAND USB Loader GX.

## Build

.NET 8, WinForms, publie en exe autonome Windows x64 (aucun runtime a installer) :

```
dotnet publish src/WiiRomConverter -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Tests : `dotnet run --project tests/TestHarness -c Release`
(images synthetiques Wii/GameCube, verification WBFS par relecture independante,
tri retro, WAD, et telechargement GameTDB reel).
