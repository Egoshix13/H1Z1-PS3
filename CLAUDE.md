# Serveur H1Z1 KotK 2017 — projet principal depuis le 2026-09-01

Serveur C# / .NET 10 pour **H1Z1: King of the Kill, PreSeason 3**, protocole
`1087`. Repris de `Mixcria/H1Z1-C-Server-for-29-March-2017`, dont l'auteur a
arrêté (« I am no longer going to work on it ») — **tu en es le mainteneur**.

## Chemins

| Quoi | Où |
|---|---|
| **Ce serveur** (projet principal) | `D:\clazude\REVIVE H1\Mixcria-ref` |
| Client H1Z1 | `D:\H1Z1_KotK_2017` |
| **Base de connaissance** — la mémoire technique du client | `..\Z1Emu\knowledge\` |
| Sondes mémoire, décodeur de captures | `..\Z1Emu\tools\` |
| Z1Emu — notre serveur, second oracle | `..\Z1Emu` |
| h1emu — l'amont (Just Survive, protocole 1080) | `..\h1emu-ref` |

⚠️ **`..\Z1Emu` n'est pas abandonné : c'est le SECOND ORACLE.** C'est lui qui a
débloqué ce serveur (voir plus bas). Quand quelque chose ne marche pas ici,
comparer avec ce qu'il envoie est la méthode qui a le mieux payé.

## ⚠️ LANCER LE SERVEUR — les trois pièges, tous vécus

```powershell
cd "D:\clazude\REVIVE H1\Mixcria-ref"
dotnet build .\H1Z1.Server.csproj -c Release
$env:H1Z1_MIN_PLAYERS='1'; $env:H1Z1_LOGIN_PORT='20042'
$env:H1Z1_ZONE_PORT='60000'; $env:H1Z1_ZONE_ADDRESS='127.0.0.1:60000'
.\bin\Release\net10.0\H1Z1.Server.exe
```

Attendre **`[login] listening on UDP 20042`** ET **`[zone] listening on UDP 60000`**.

Puis la config client (une fois) et le jeu :
```powershell
Copy-Item '.\ClientConfig.example.ini' 'D:\H1Z1_KotK_2017\ClientConfig.ini' -Force
Start-Process 'D:\H1Z1_KotK_2017\H1Z1.exe' -WorkingDirectory 'D:\H1Z1_KotK_2017'
```

1. **Release, pas Debug.** Leur README ne supporte que la release.
2. **Les variables d'environnement comptent** — `Start-H1Z1.cmd` les pose, et il
   lance l'exe **depuis la racine du paquet**, pas depuis le dossier du binaire.
3. **Un compte résiduel bloque.** Un personnage créé lors d'une tentative ratée
   reste coincé : `Remove-Item .\bin\Release\net10.0\accounts -Recurse`. Leur
   dépannage le dit (« Want a fresh start? »).

Le client doit être **exactement** le build `0.23.4.161178`,
SHA-256 `a03e8f6d7d5db772ea2b94aa17f8d2849b1127c5c249cc8cb3bb6bd2df98a112`,
54 908 352 octets. Vérifié : c'est bien celui-là.

## ⚠️ LE CORRECTIF QUI REND CE SERVEUR JOUABLE — ne pas le perdre

Branche **`z1emu-proximite-3-octets`**, commit `7a5c6b0`.

`ProximityCompleteHasFlag` est mis à **`false`** dans
`Zone/ZoneCaptureParity.cs`. Sans ça, **chargement infini** :

| forme | résultat sur ce client |
|---|---|
| `11 34 00 01` — 4 octets (leur d'origine) | ❌ `NetworkProximityUpdateComplete=0`, bloqué |
| `11 34 00` — 3 octets | ✅ `ClientIsReady #1 — releasing the loading screen` |

Leur commentaire affirme pourtant « **PROVEN, 7/7 + reference** ». C'est vrai
pour *leur* capture ; ça ne passe pas sur *ce* client. La cause est leur propre
loi d'**exact-consume** : un octet EN TROP est aussi fatal qu'un manquant, et le
rejet est **silencieux**.

Ce qui a tranché : Z1Emu envoie 3 octets et franchit ce verrou depuis le
2026-08-25. **Un oracle qui marche vaut mieux qu'un raisonnement.**

Détail complet : `..\Z1Emu\knowledge\protocol\proximite-un-octet.md`.

⚠️ Leur contrôle de parité signale maintenant l'écart au démarrage
(`[PARITY] ⚠️ … ours 113400 vs captured 11340001`). **C'est voulu**, pas un bug.

## LES LOIS DE CE CLIENT — apprises à la dure, ne pas les re-transgresser

1. **EXACT-CONSUME.** Un octet en trop est aussi fatal qu'un manquant, et le
   paquet est jeté **sans un mot**. → *« Le silence n'a jamais été une preuve
   d'acceptation ; c'est la preuve d'un opcode qui n'existe pas. Un résultat
   négatif n'est une preuve que si le paquet a été LIVRÉ. »*
2. **La largeur du sous-opcode est PAR FAMILLE**, jamais par analogie.
   `0x0f`, `0x87`, `0x89`, `0x95`, `0xad`, `0xf9` → **u8** (en-tête 2 o).
   `0x09`, `0x11`, `0xc9`, `0xcf`, `0xf1`, `0xea` → **u16 LE** (3 o).
3. **`Equipment.SetCharacterEquipment` (`95 01`) coûte 76 à 534 ms de corps nu** :
   il démonte le groupe d'attachements avant de le reconstruire. Pour un
   changement, employer la **série de `95 02`**, un par slot, **slot 7 sauté**.
4. **`Loadout.SetLoadoutSlots` porte les 22 slots d'un coup** : omettre un
   occupant le **retire**.
5. **`flags2` bit 4 = COLLIDABLE.** Le rayon d'interaction du client est
   **physique** : sans ce bit, l'entité rend mais rien ne peut la viser — ni
   prompt, ni ramassage, ni collision. (`useCollision` n'est PAS de la
   collision : c'est l'id de définition `Doors.txt`.)
6. **Lire `PASSIVE_EQUIP_SLOT_ID` pour un portable, `ACTIVE` pour une arme.**
   `ACTIVE` vaut **zéro** pour tous les portables du feuillet 2017.

## LES DIAGNOSTICS GRATUITS — les regarder AVANT de supposer

| fichier | ce qu'il dit |
|---|---|
| `D:\H1Z1_KotK_2017\Logs\H1Z1 PlayClient (Live).log` | **où le client en est**, toutes les 5 s (`WaitForWorldReady Status`) |
| `…\Logs\AttachmentProcessor.log` | ce qui s'attache vraiment. `Chest_Bra` + `Pants_Underwear` = **aucun équipement n'est arrivé** |
| `…\Logs\EquipmentSlotDefinitionManager.log` | le client **imprime sa propre table de slots** à chaque lancement |
| `…\Logs\GameMessages.log` | `Invalid Attachment Group load`, `has no entries` |

⚠️ La config client doit garder la section `[Logging]` (`LocalLogLevel=6`,
`FileLogLevel=6`, `Directory=.\Logs`) — l'ajouter à `ClientConfig.example.ini`
après l'avoir copiée.

## MÉTHODE — ce qui a marché, et ce qui a coûté cher

**La règle qui prime** : on ne conclut jamais sans une mesure. Un
désassemblage n'est pas une mesure. **Un observable choisi par hypothèse n'en
est pas une non plus.**

**Une variable à la fois, une mesure entre chaque.** Les deux régressions les
plus coûteuses de la séance précédente venaient d'avoir enchaîné plusieurs
changements sans vérifier entre les deux.

**Le code de ce dépôt est une mine.** Ses commentaires ne sont pas décoratifs :
ce sont des rapports de mesure, avec adresses Ghidra, sessions de capture
datées et tests cliqués. `grep -rn "<symptôme>" Zone/` avant toute analyse.

⚠️ **Mais ce dépôt peut se tromper** — le correctif ci-dessus en est la preuve.
Quand ses octets ne passent pas, comparer avec `..\Z1Emu`.

**Chaque comportement derrière un interrupteur nommé**, dont la position OFF
restaure exactement l'ancien comportement. C'est leur pratique, elle est bonne,
et elle nous a permis de corriger le blocage en une ligne.

## CE QUI MARCHE ICI (annoncé par leur README, à vérifier au fur et à mesure)

Login, création de personnage, streaming Z2 · largage aléatoire et parachute ·
loot au sol, panneau de proximité, équipement, fabrication · tir, rechargement,
dégâts, soins · portes · voitures, pickups, ATV, off-roaders avec carburant et
état · vêtements, sacs, armure, garde-robe · gaz, fin de partie, retour au
lobby · console développeur **F8** (`/help`, `/give`, `/tp`, `/spawncar`,
`/godmode`, `/heal`, `/gas`, `/startmatch`, `/lobby`).

Non terminés, de son propre aveu : airdrops, mode spectateur, duo/fives, défis
quotidiens, service vocal réel.

## LICENCE

**GPL v3.** Se déclenche à la **distribution**, pas à l'usage privé. Tant que ça
tourne sur cette machine, aucune obligation. Au premier partage, il faudra
publier les sources.

## ÉTAT AU 2026-09-01

Le client **entre en jeu** sur ce serveur. C'est le point de départ.

Rien n'a encore été exploré au-delà : la prochaine séance devrait **jouer et
observer** pour mesurer l'écart réel avec ce qu'on veut, avant de toucher au
code.

Question technique restée ouverte côté Z1Emu, et que ce serveur peut trancher
en servant d'oracle : **pourquoi un `95 02` sur le slot 1 est-il ignoré quand
l'objet CHANGE** (casquette → casque), alors que les slots 3, 4 et 5
ré-affirmant le même objet passent ?
Voir `..\Z1Emu\knowledge\packets\Equipement-chaine-complete.md`.
