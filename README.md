# CloudDisk

Partage les fichiers d'un PC Windows avec un autre, à l'aide d'un code. L'autre PC apparaît comme un lecteur dans « Ce PC ».

## Essayer sur deux PC du même réseau

1. Sur chaque PC, lancez `CloudDisk-Installation-0.1.10.exe` (Windows 10 21H2 ou plus récent, 64 bits). WinFsp est inclus.
2. PC qui partage : **Partager mon ordinateur**, cochez des dossiers, **Activer le partage**. Le réseau doit être réglé sur **privé** dans Windows : sinon, CloudDisk affiche une alerte avec un bouton vers ce réglage.
3. Autre PC : **Accéder à un autre ordinateur**, saisissez le code.
4. Premier PC : **Accepter**. Le lecteur `Z:` apparaît sur l'autre PC.

Si l'ordinateur n'est pas trouvé, ouvrez « L'ordinateur n'est pas trouvé ? » et recopiez l'adresse affichée sous le code.

## État réel

| Fonction | État |
|---|---|
| Code, accord du propriétaire, droits par appareil et par dossier, révocation | Fait, testé sur un seul PC |
| Explorateur intégré, recherche, téléchargement vérifié (SHA-256) | Fait, testé sur un seul PC |
| Renommer, supprimer, créer un dossier (dans la fenêtre CloudDisk) | Fait, testé côté moteur |
| Lecteur `Z:` : lire, écrire, renommer, déplacer, supprimer | Fait, testé sur un seul PC (Windows 10) |
| Entre deux vrais PC, sous Windows 11 | **Non testé** |
| Transfert rapide de fichiers et de dossiers vers ce PC, avec reprise | Fait, testé sur un seul PC (Windows 10) |
| Envoi depuis la fenêtre de CloudDisk | À faire (l'envoi passe par `Z:`) |
| Accès par Internet | À faire |
| Reconnexion automatique, historique affiché, démarrage avec Windows, limite de débit | À faire |
| Installateur et désinstallation, sans droits d'administrateur | Fait, testé |
| Installateur en mode normal (administrateur : pare-feu et WinFsp) | Fait, **non testé** |
| Mises à jour automatiques signées | Fait, testé avec un serveur local ; recherche et téléchargement vérifiés avec GitHub |
| Certificat Windows (avertissement au lancement) | À faire |

## Aller le plus vite possible

La vitesse est celle du plus lent entre la liaison et les deux disques. Durées estimées pour 300 Go, si les disques suivent :

| Liaison entre les deux PC | Vitesse | 300 Go |
|---|---|---|
| Les deux en Wi-Fi, par la box | environ 40 Mo/s, très variable | environ 2 h |
| Câble réseau 1 Gb/s, direct ou par la box | environ 110 Mo/s | environ 45 min |
| Câble direct et prise ou adaptateur USB 2,5 Gb/s **sur chaque PC** | jusqu'à 270 Mo/s | environ 20 min |

Sur une liaison de 1 Gb/s ou moins, CloudDisk compresse les données pendant le transfert. Mesuré sur un réseau simulé : 1,07 à 2,5 fois plus rapide selon les fichiers. Les jeux déjà compressés y gagnent peu. Les deux PC doivent avoir la version 0.1.7.

Un dossier déjà copié a changé sur l'autre PC ? « Mettre à jour un dossier copié » n'envoie que les morceaux de 1 Mo différents, si les deux PC ont la version 0.1.7. Vos fichiers plus récents, comme les sauvegardes, sont gardés, et rien n'est supprimé. Si un jeu décale ses données dans un gros fichier, ce fichier est renvoyé en grande partie ou en entier.

Le bouton « Tester la vitesse » montre ce qui limite entre vos deux PC.

Câble direct : reliez les deux PC, attendez une minute, puis connectez-vous avec un code. Aucun réglage, aucune box. CloudDisk préfère le câble au Wi-Fi, et passe dessus tout seul si vous le branchez pendant une connexion ou une copie.

## Limites connues

- **Vitesse d'un transfert rapide** : celle du plus lent entre le réseau et les deux disques. CloudDisk lui-même atteint environ 550 Mo/s (mesuré sans réseau, les deux côtés sur un même PC).
- Un transfert ne copie pas les fichiers cachés de l'autre PC.
- **Les deux PC doivent être sur le même réseau local.** L'accès par Internet n'existe pas encore.
- L'installateur n'est pas signé : Windows affiche un avertissement au lancement.
- La désinstallation laisse WinFsp et les réglages (`%LOCALAPPDATA%\CloudDisk`).

- **Écrire sur `Z:` demande la version 0.1.4 sur les deux PC**, et le droit « Lecture et écriture » ou « Gestion complète » accordé sur le PC qui partage.
- Chaque écriture attend la réponse de l'autre PC : une coupure est signalée au programme, mais beaucoup de petites écritures sont plus lentes que sur un disque local.
- Les fichiers supprimés vont dans la corbeille de l'autre PC : la place n'est libérée qu'en la vidant. Un fichier **remplacé** ne va pas dans la corbeille.
- Les attributs « caché » et « lecture seule » ne sont pas conservés.
- Un programme ne se lance depuis `Z:` que si le réglage « Autoriser le lancement de jeux et de programmes » est coché. Il s'applique tout de suite.
- Un jeu qui enregistre dans son propre dossier, ou qui demande les droits d'administrateur, peut échouer depuis `Z:`.
- Un programme copié depuis `Z:` ne porte pas la marque « provenant d'Internet », contrairement à un téléchargement dans CloudDisk.
- Les éléments cachés ne sont pas montrés.
- Si les dossiers partagés sont sur plusieurs disques, la taille affichée pour `Z:` est celle du premier.
- Après une coupure ou une mise en veille, il faut cliquer sur « Se reconnecter ».

## Développer

SDK .NET 10 et WinFsp sont nécessaires.

```powershell
.\test.ps1
```
Compile et lance tous les tests (108), sur la boucle locale. Certains montent un vrai lecteur.

```powershell
.\tests\ui-smoke.ps1 -Out "$env:TEMP\clouddisk-ui"
```
Pilote deux instances de l'application, fait des captures et ouvre brièvement l'Explorateur.

```powershell
dotnet publish src/CloudDisk.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist
```
Produit la version autonome, sans .NET à installer.

```powershell
.\build-installer.ps1 -WinFspMsi C:\chemin\winfsp-2.1.25156.msi
```
Fabrique l'installateur et `mise-a-jour.txt` (sa description signée) dans `dist`. Inno Setup 6 est nécessaire, ainsi que le [fichier .msi officiel de WinFsp](https://github.com/winfsp/winfsp/releases/tag/v2.1).

Variables utiles : `CLOUDDISK_DATA` (dossier des données, `%LOCALAPPDATA%\CloudDisk` par défaut) et `CLOUDDISK_DEV=1` (écoute sur ce PC seulement).

Réseau : TCP 47821 (ou un port libre) et UDP 47820.

## Publier une version

1. Pour une copie de ce projet : changez `UpdateRepository` (`compte/projet`) dans `src/CloudDisk.App/CloudDisk.App.csproj`.
2. Augmentez `Version` dans ce même fichier, puis lancez `build-installer.ps1`.
3. Sur GitHub, créez une version nommée `v` suivi du numéro, par exemple `v0.1.9`, et joignez-y les **deux** fichiers de `dist` : l'installateur et `mise-a-jour.txt`.

La clé de signature est dans `%USERPROFILE%\.clouddisk`, chiffrée pour votre compte Windows. **Sans elle, plus aucune mise à jour ne sera acceptée par les CloudDisk déjà installés.** Sauvegardez-la dans un fichier protégé par mot de passe, avec `CloudDisk.Signer sauvegarder <fichier>`. Ne la publiez jamais.
## Composants tiers

| Composant | Version | Licence |
|---|---|---|
| WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, [dépôt](https://github.com/winfsp/winfsp) | 2.1.25156 | GPLv3 avec exception pour les logiciels libres, ou commerciale |
| System.Security.Cryptography.ProtectedData | 10.0.0 | MIT |
| xUnit (tests) | 2.9.3 | Apache 2.0 |

## Licence

CloudDisk est sous [licence MIT](LICENSE). L'exception de WinFsp pour les logiciels libres en dépend : le code source doit rester public, et CloudDisk ne doit pas être mêlé à du code propriétaire.

Voir aussi [l'architecture et les risques](docs/ARCHITECTURE.md).
