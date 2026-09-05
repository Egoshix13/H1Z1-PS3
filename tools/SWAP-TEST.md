# Délai de visée après changement d'arme — 2026-09-05

État initial : branche `z1emu-proximite-3-octets`, HEAD `c47d60b`. Seul
`AGENTS.md` était non suivi. Journaux du client D: datés du 1er septembre,
copiés dans `logs/swap-20260905/client-before`. Aucun serveur en cours au début ;
un autre client, `C:\Games\ROTK\H1Z1.exe`, était ouvert et n'a pas été touché.
Les journaux serveur des 13 demandes citées dans la passation et les dossiers
`out/refsessions/20260821-193623` cités dans le code n'ont pas été retrouvés ici.

## Observation et hypothèses

Les entrées `First person arms actor ... ready` reviennent souvent par paires
dans le journal du 1er septembre. Elles ne mesurent ni le début d'un appui,
ni le moment où la visée devient possible.

Comparaison du code disponible, sans prétendre rejouer les captures absentes :

| Point | Ce serveur | h1emu local, ZoneServer2016 |
|---|---|---|
| RemoteWeapon.Reset | ajouté à la réponse du propriétaire par FollowLoadout | equipItem, basefullcharacter.ts:401–413 : sendRemoteWeaponDataToAllOthers ; zoneserver.ts:5287 exclut le propriétaire |
| SwitchFireMode 0,0 | deux GUID distincts, regroupés avant le premier loadout | un par equipItem, au propriétaire, après chaque ItemAdd |
| SetLoadoutSlots + gestionnaire | deux paires | une paire par equipItem |
| UninitAbility | avant le premier loadout / après le dernier, identifiant 0 pour les fusils | désactivation de l'ancien avant clearEquipmentSlot, du nouveau après les deux equipItem |
| ItemDelete/ItemAdd | les deux armes sont réannoncées | idem dans equipItem |
| Rechargement | TrySelectSlot ne termine pas explicitement le rechargement précédent | switchLoadoutSlot commence par reloadInterrupt |

Les vecteurs intégrés à ZoneAbilities/ZoneCombat vérifient des octets de capture,
mais pas le destinataire d'un Reset ni le délai d'application client. Z1Emu
fournit l'initialisation des poings (ZoneWorld/ZonePackets) ; aucun gestionnaire
SelectSlot utilisable comme oracle de ce délai n'a été trouvé dans son src.

`H1Z1_SWAP_RESET_OBSERVERS_ONLY=1` était la **variante expérimentale** : seul le
destinataire du Reset change, vers les observateurs ayant l'entité. Elle est
devenue le défaut après les essais ci-dessous ; `0`, `false`, `off` ou `no`
restaure la réponse antérieure. Le Reset actuel utilise l'identifiant transitoire
global ; avant la mesure, il n'était pas acquis que le propriétaire l'applique
à sa propre entité. Une différence de code n'établissait pas la cause.

## Essai court avec le joueur

1. `tools/Start-SwapTest.ps1 -Mode Baseline` archive les journaux existants,
   lance le serveur depuis la racine avec les ports 20042/60000, attend les deux
   lignes listening, puis lance la sonde d'appuis pendant 15 minutes.
   Le joueur lance lui-même le client D:. Aucun compte/config n'est modifié.
2. À pied, en première personne, deux armes chargées dans les emplacements 1/2,
   sans rechargement : essayer une visée sur l'arme déjà tenue comme témoin.
   Ensuite, changer d'arme puis maintenir immédiatement clic droit 4 secondes.
   Relâcher ; répéter trois fois en alternant 1/2, avec 5 secondes de repos.
3. Toujours sans recharger, faire `1, 2, 1, 2` à environ une demi-seconde
   d'intervalle. Signaler si un appui semble ignoré et si la visée bloque.
4. Conserver le verdict visuel du joueur. Après coordination de l'arrêt,
   répéter les mêmes gestes avec `-Mode Observers`, même équipement. Revenir
   au témoin si la différence n'est pas nette. Ne pas arrêter le jeu pendant
   un essai pour changer de variante.

Les touches relevées sont uniquement `1/2/3/4` et clic droit, quand le chemin
exact du client cible est au premier plan. Aucun texte libre, hook, injection
ou patch mémoire. Échantillonnage demandé à 4 ms, précision réelle dépendante
de Windows : un appui plus bref que l'intervalle effectif peut être manqué.
Une transition observée par Windows ne prouve pas sa consommation par le jeu.
La sonde suit les touches virtuelles par défaut ; des commandes réassignées
nécessitent d'adapter le protocole avant d'interpréter les absences.

## Lire la mesure

`input.log` et les lignes `[SWAP]` de `server.log` partagent `tick`, l'horloge
monotone Windows en ms, et UTC. Les identifiants `[SWAP]` sont par connexion.

- appui → `request` : absence/retard en amont du gestionnaire serveur,
  sans distinguer à lui seul input, client ou trajet réseau entrant ;
- `request` → `s2c-prepared` → `queued` : construction et mise en file ;
- `socket-sent` : fin du flush ayant envoyé toutes les séquences de la réponse ;
- `transport-acked` : ACK cumulatif couvrant toute la réponse, fragments inclus.
  **Ce n'est pas une preuve d'acceptation/application par le moteur du jeu.**
- `c2s` conserve posture et paquets d'arme durant 5 s après chaque demande.
  `0f20` avec posture 2 est un indice de visée, à corréler au verdict visuel.
  `AimBlockedNotify` n'est pas assimilé à un chronomètre de blocage.

Une trace ne couvre pas le retard avant l'arrivée du datagramme dans le
gestionnaire. Un timeout d'ACK n'est imprimé qu'au prochain passage du
transport. Ne pas conclure sur une fenêtre coupée, un changement de focus ou
une sonde terminée. Les lignes s2c des gros paquets sont limitées à 256 octets ;
elles ne remplacent pas une capture intégrale pour une comparaison d'octets.

## Vérifications effectuées

Build Release : zéro erreur, zéro avertissement. `--selftest-swap` vérifie les
deux variantes sur trois sessions SOE : propriétaire, observateur visible,
observateur sans entité. Le reste de la réponse conserve ses octets et son
ordre (horodatages Weapon normalisés), dont deux ItemAdd/Delete et deux
loadouts. Avec `H1Z1_SWAP_TRACE=1`, un essai fragmenté vérifie que la trace
attend l'ACK du dernier fragment. Tests combat exécutés OFF et ON : aucune
ligne FAIL/✗/FAILED relevée, sorties 0. Sonde d'appuis exécutée une seconde :
elle n'a pas relevé le client C: au premier plan.

**En attente : mesure en jeu du témoin, comparaison A/B et verdict du joueur.
Le délai de visée n'est pas annoncé corrigé.**

## Premier essai terminé — 19:44, 5 septembre

Verdict du joueur : délai de visée **et** changements apparemment ignorés présents.
Archive : `logs/swap-20260905-193247-589-Baseline`, avec journaux client finaux
dans `client-after-final`, et `measurements.csv` pour les 39 demandes reçues.
Les 39 réponses sont acquittées : 7,906–32,337 ms depuis la réception de la
demande (horodatages UTC), moyenne 18,214 ms. Aucun rechargement serveur actif
sur ces 39 demandes. Ce résultat exclut une attente de 2–3 s entre réception
de ces demandes et ACK de leurs réponses, pas un effet des paquets sur le jeu.

**Échec de la mesure des appuis :** la sonde initiale n'a enregistré que sa
ligne de lancement. `GetForegroundWindow()` renvoie 0 depuis le bureau isolé
de l'exécution sandboxée, mais un handle non nul et le PID 26820 du client D:
depuis une exécution hors de cette isolation. Aucun décompte d'appuis physiques
ni délai appui→requête ne peut être tiré de ce premier essai. Le smoke test
initial ne prouvait donc pas le filtrage d'un autre jeu au premier plan.

La sonde vérifie maintenant la visibilité du bureau, écrit un état de santé
toutes les 10 s et sort avec code 3 après 2 s sans bureau visible. Ce cas a été
reproduit et vérifié. Son lancement hors isolation est nécessaire. Les appuis
restent limités au client D: au premier plan, aux quatre chiffres et clic droit.

Fermeture **normale** du client enregistrée à 19:44:25, comptes sauvés et serveur
vide avant son arrêt. Variante Observers démarrée à 19:45:58, sans modification
supplémentaire des paquets : `logs/swap-20260905-194558-725-Observers`.
Sonde sur le bureau interactif : `desktopVisible=True` vérifié.

## Deuxième essai — Observers, terminé le 5 septembre

Verdict du joueur : « Le swap s'améliore mais pas la visée ». Le relevé d'appuis
fonctionne cette fois. Les 18 demandes finales ont toutes leurs réponses
acquittées en 10,458–22,006 ms (moyenne 17,484 ms ; `measurements.csv`).
Journaux client conservés dans `client-after-final` ; fermeture normale à
19:58:18. Aucun processus serveur/client restant à la reprise du 6 septembre.

Deux exemples mesurés en UTC, sans utiliser l'horloge interne des logs client :

| Demande | Réception | Clic droit maintenu | Posture client 2 | Clic → posture |
|---|---|---|---|---|
| 12 | 17:53:25.633056 | 17:53:25.863455 | 17:53:26.900489 | 1 037 ms |
| 14 | 17:53:44.052565 | 17:53:44.311139 | 17:53:45.313203 | 1 002 ms |

Les réponses étaient déjà acquittées avant ces clics. La posture 2 est un
observable réseau, pas une mesure vidéo ; elle accompagne le délai rapporté.
Les demandes alternées sont espacées d'environ 1 265 ms malgré des appuis
plus précoces relevés. Les répétitions sur une même touche empêchent d'attribuer
sans ambiguïté chaque demande à un appui précis.

Les armes ont changé entre A et B : .380/pompe dans le témoin, puis AR-15/AK-47.
L'amélioration ressentie du swap ne constitue donc pas une comparaison contrôlée
du Reset seul. On conserve le Reset vers les observateurs pour l'expérience
suivante, sans annoncer la résolution des appuis ignorés.

## Troisième variante préparée — une seule déclaration identique du loadout

Le paquet capturé de définitions a été relu avec **le parseur et les contrôles
d'identité/aller-retour du serveur**, via `tools/WeaponTableInspect`. Export :
`logs/swap-20260905/captured-weapon-table.json`. Aucun octet de cet asset modifié.
AR-15/AK-47/pompe : EQUIP_MS=550, UNEQUIP_MS=150. .380 : 250 et 150.
La cadence observée est compatible avec `2*EQUIP_MS+UNEQUIP_MS` : 1 250 ms
pour les fusils, 650 ms pour le .380. **Hypothèse de double application**,
pas une preuve de son mécanisme ni d'une durée normale de référence.

`H1Z1_SWAP_DEDUP_LOADOUT=1`, mode `ObserversSingleLoadout`, retire seulement
un 8704 identique au précédent pour ce personnage pendant un draw. La
comparaison porte sur tous les octets, après construction de la réponse
complète : les deux gestionnaires, les ItemAdd/Delete, SwitchFireMode,
UninitAbility et leur ordre restent conservés. Une seconde déclaration
différente reste toujours envoyée. OFF restaure la rafale précédente.

Tests `--selftest-swap` : variantes OFF/ON, destinataires, conservation des
autres octets, conservation d'un second loadout différent, ACK de tous les
fragments : PASS. Build Release sans avertissement/erreur. Tests combat avec
Reset-observateurs et dédoublonnage activés : sortie 0, aucun échec de contrôle
relevé. Binaire Release habituel reconstruit à la reprise pour garder le même
répertoire de comptes. À ce stade, la validation en jeu du dédoublonnage était
encore attendue ; elle est consignée ci-dessous.

## Troisième essai terminé — verdict accepté

Variante `ObserversSingleLoadout` jouée jusqu'à 00:56:49, puis fermeture normale
du client. Verdict du joueur : « je croit que c'est bon », interprété comme swap
et visée désormais acceptables. Les traces conservent un verrou de posture lié
à l'arme : environ 1,25 s pour AK-47/pompe, contre environ 0,65 s pour le Magnum.
Ce délai correspond aux durées envoyées dans la table d'armes et ne ressemble
plus au blocage anormal de 2–3 s visé par ce chantier.

Le dédoublonnage a aussi rendu visible la cadence propre à l'arme lors d'une
rafale alternée Magnum/AK : environ 0,65 s après le Magnum et 1,25 s après
l'AK, avec les demandes traitées dans l'ordre. Cela ne prouve pas chaque appui
physique consommé par le jeu, mais la sonde et le serveur ont bien observé les
deux directions. Toutes les réponses étudiées étaient préparées et acquittées
bien avant la fin des animations.

Les deux correctifs testés deviennent les valeurs par défaut : Reset aux
observateurs et suppression du second 8704 uniquement lorsqu'il est identique.
`H1Z1_SWAP_RESET_OBSERVERS_ONLY=0` et `H1Z1_SWAP_DEDUP_LOADOUT=0` restaurent
séparément les comportements précédents. Les valeurs 1 restent acceptées par
le lanceur de test pour rendre les variantes explicites. Les valeurs `false`,
`off` et `no` (sans tenir compte de la casse usuelle) servent aussi d'arrêt.
