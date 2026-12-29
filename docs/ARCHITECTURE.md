# CloudDisk — architecture, risques et étapes

## 1. Vue d'ensemble

```
PC client                                             PC hôte
Interface WPF ─┐                                 ┌─ Interface WPF (approbation, droits)
Lecteur Z: ────┴─ RemotePc ══ TLS mutuel ══ HostService ─ PathGuard ─ fichiers
(CloudDisk.Drive)              │
                  phase 1 : TCP direct sur le réseau local
                  phase 3 : même flux TLS, porté par une connexion directe ou un relais
```

Principe central : **le protocole de fichiers et le chiffrement ne dépendent pas du transport**. Le TLS va
d'un PC à l'autre. Un relais ne verra donc que des données chiffrées, et le lecteur `Z:` utilisera
exactement le même client que l'interface.

| Projet | Rôle |
|---|---|
| `src/CloudDisk.Core` | Sécurité, protocole, hôte, client, téléchargements. Une seule dépendance (Microsoft, pour DPAPI), aucune interface. |
| `src/CloudDisk.Drive` | Lecteur Windows, avec WinFsp. |
| `src/CloudDisk.App` | Application Windows (WPF), en français. |
| `tests/CloudDisk.Tests` | Tests automatisés, avec de vraies connexions TLS sur la boucle locale. |

## 2. Choix techniques

| Sujet | Choix | Comparé à | Raison |
|---|---|---|---|
| Plateforme | .NET 10 (LTS) | .NET 8 | Support plus long. |
| Interface | WPF, thème Fluent intégré | WinUI 3 | Fonctionne sur Windows 10 et 11 sans composant à déployer. L'API `ThemeMode` est encore marquée expérimentale. |
| Transport local | TCP + TLS (`SslStream`) | QUIC | QUIC dans .NET exige Windows 11. |
| Version de TLS | Choisie par Windows, 1.2 minimum | TLS 1.3 imposé | Schannel ne prend officiellement en charge TLS 1.3 qu'à partir de Windows 11. |
| Lecteur virtuel | WinFsp | Dokany, WebDAV, SMB | Piste prioritaire du cahier des charges, API .NET fournie. |
| Accès Internet | À trancher en phase 3 | voir § 5 | La licence de la principale bibliothèque WebRTC .NET pose question. |

## 3. Sécurité

**Identité.** Chaque PC crée un certificat (ECDSA P-256), protégé par DPAPI. Son empreinte SHA-256 identifie l'appareil.

**Code d'accès.** 12 caractères `XXXX-XXXX-XXXX` pris parmi 32 (sans I, L, O, U).
- Les 4 premiers servent à *trouver* le PC et circulent en clair sur le réseau local.
- Les 8 derniers (40 bits) sont secrets et ne circulent jamais. Ils sont renforcés par PBKDF2 (200 000 itérations).
- Le code expire (10 min par défaut), ne sert qu'une fois et peut être révoqué.
- 5 erreurs bloquent l'adresse pendant 5 min ; 20 erreurs au total annulent le code.

**Appairage.** Chaque PC prouve à l'autre qu'il connaît le code, par un HMAC qui couvre *les deux certificats*.
Un intermédiaire présenterait un autre certificat : la preuve échouerait. Le propriétaire doit ensuite accepter.

**Sessions.** Il n'y a pas de jeton à voler : l'autorisation est attachée au certificat du client (TLS mutuel).
Elle dure 30 jours et peut être révoquée ; la révocation coupe la connexion en cours.

**Permissions.** L'hôte les vérifie à chaque opération : `Lecture`, `Écriture`, `Suppression`, par appareil et par dossier.

**Chemins (`PathGuard`).** Les noms sont validés un par un (`..`, flux NTFS, noms réservés…). Le fichier ou le dossier
est ensuite ouvert, et c'est le chemin réel *du handle ouvert* qui est comparé au dossier partagé.
Un lien ou une jonction ne permet donc pas de sortir.

**Côté client.** Les noms reçus sont validés aussi : un hôte malveillant ne peut pas écrire ailleurs que dans le
dossier choisi. Les fichiers reçus portent la marque « provenant d'Internet », pour que Windows les contrôle.

**Lecteur `Z:`.** Windows applique les droits accordés, posés sur chaque élément, et l'hôte les revérifie à chaque opération. Les écritures ne passent pas par le cache de Windows : le succès n'est annoncé qu'après la réponse de l'hôte. Les fichiers n'y
sont pas exécutables, car Windows ne les signalerait pas comme venant d'un autre PC. Une lecture échoue plutôt que de
mélanger deux versions d'un fichier, et toute attente est limitée à 15 secondes.

## 4. Risques majeurs

| Risque | Conséquence | Réponse |
|---|---|---|
| **Licence WinFsp** | Gratuit seulement si CloudDisk est un logiciel libre, avec mention de WinFsp dans l'interface. Sinon, licence commerciale annoncée à partir de 3 000 USD pour 3 ans. | **Décidé le 29 décembre 2026 : CloudDisk est publié sous licence MIT**, avec son code source. |
| **Pare-feu Windows** | Sans autorisation, l'hôte est invisible. | Demande de Windows au premier partage ; règle posée par l'installateur, limitée aux réseaux privés et au réseau local. |
| **Wi-Fi « invité » ou public** | Les appareils y sont souvent isolés. | Saisie manuelle de l'adresse, puis relais en phase 3. |
| **NAT restrictif** | Pas de connexion directe. | Relais. |
| **Coupure avec lecteur monté** | L'Explorateur peut se figer. | Délais courts, erreurs explicites et démontage automatique (fait). |
| **Logiciel non signé** | Alerte SmartScreen à l'installation. | Certificat de signature avant diffusion. |

## 5. Accès Internet (phase 3) : ce qu'il faudra

Un serveur public, un nom de domaine et un certificat (Let's Encrypt est gratuit).
Un petit serveur suffit pour la mise en relation. Le poste variable est le **relais** : chaque Go relayé
entre puis sort du serveur. Un hébergeur au trafic inclus est donc préférable à une facturation au Go.
Les tarifs seront vérifiés au moment de choisir.

Deux options à départager par un prototype :
1. **WebRTC avec TURN (coturn)**, comme suggéré. La bibliothèque SIPSorcery ajoute à la licence BSD une restriction
   d'usage ; elle pourrait donc ne pas satisfaire l'exception « logiciel libre » de WinFsp.
2. **Relais dédié**, qui transporte le flux TLS existant, avec une tentative de connexion directe. Moins de
   dépendances, mais la traversée de NAT est à écrire.

## 6. Étapes

| Phase | Contenu |
|---|---|
| 1 — Socle | Interface, hôte, client, codes, réseau local, dossiers, lecture, téléchargement, permissions |
| 2 — Transferts | Envoi, copier-coller, conflits de noms, pause et reprise |
| 3 — Internet | Serveur de mise en relation, connexion directe, relais |
| 4 — Windows | Lecteur `Z:` avec WinFsp : lecture faite en avance, puis écriture |
| 5 — Finitions | Installateur, mises à jour, historique, démarrage automatique |

L'état réel d'avancement est tenu dans le [README](../README.md).

## Sources

- [WinFsp, licence commerciale](https://winfsp.dev/com/) et `License.txt` fourni avec WinFsp 2.1
- [.NET, prise en charge de QUIC](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/quic/quic-overview)
- [Schannel, versions de TLS](https://learn.microsoft.com/zh-cn/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-)
- [WPF, ThemeMode](https://learn.microsoft.com/dotnet/api/system.windows.application.thememode)
- [SIPSorcery](https://www.nuget.org/packages/SIPSorcery)
