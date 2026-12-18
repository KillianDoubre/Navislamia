# Test de charge (`tools/LoadTest`)

Carte Trello `lBAK61Tg`. Des clients sans affichage jouent le protocole Epic 7.3 de bout en bout contre l'AuthServer
et le serveur de jeu, pendant que l'outil mesure ce qu'ils vivent et ce que vit le serveur.

## Lancer

AuthServer et DevConsole doivent tourner (`.\start-server.ps1 -Configuration Release`). Depuis la racine du dépôt :

```powershell
# Une fois : les comptes load001…load100 (mot de passe « load ») dans la base auth.
dotnet run --project tools/LoadTest -c Release -- seed --count 100

# Monter à 50 clients, tenir 120 s, monter à 100, tenir 120 s, écrire loadtest-AAAAMMJJ-HHMM.md.
dotnet run --project tools/LoadTest -c Release -- run --stages 50,100 --hold 120
```

Les adresses, les clés XRC4 et les bases sont lues dans `AuthServer/appsettings.json` et `DevConsole/appsettings.json`
(l'outil remonte jusqu'à `Navislamia.sln`). Options : `--auth ip:port`, `--game ip:port`, `--auth-key`, `--game-key`,
`--server-index`, `--ramp` (clients par seconde, 5), `--no-combat`, `--move-interval`, `--chat-interval`,
`--walk-radius`, `--hunt-range`, `--attack-seconds`, `--server-pid` (si plusieurs `DevConsole` tournent), `--report`.
`Ctrl+C` arrête la montée et écrit le rapport des étapes déjà jouées.

## Ce que fait un bot

- **Connexion** : `TS_CA_VERSION`, `TS_CA_ACCOUNT` (mot de passe DES `MERONG`), liste des serveurs, sélection, clé à
  usage unique ; puis au jeu `TM_CS_VERSION`, `TM_CS_ACCOUNT_WITH_AUTH`, liste des personnages, création au premier
  passage (`Load001`… — l'apparence est copiée d'un personnage existant de chaque race, les races tournent, donc les
  bots se répartissent sur les trois points de départ de l'île des apprentis), `TM_CS_LOGIN`.
- **En jeu** : répond aux `TS_TIMESYNC` ; marche en ligne droite vers un point tiré dans un rayon de 120 autour de
  son point d'apparition (≈ 50 unités/s, sous l'estimation du serveur pour ne pas déclencher l'anti-triche) ; parle
  en chat local ; attaque le monstre le plus proche à moins de 250 unités, après avoir marché jusqu'à lui, 15 s par
  cible ; ressuscite en ville (513 type 0) 3 s après sa mort. Sa position suit les échos `TS_SC_MOVE` du serveur et
  les téléportations.
- La couche réseau est le `CipherConnection` du serveur, utilisé côté client : le XRC4 a un flot par sens, la même
  classe parle des deux bouts. `Tests/Tools/LoadTestFramesTests.cs` vérifie chaque trame contre la structure ou les
  offsets que le serveur lit.

## Ce qui est mesuré

**Côté bots** (millisecondes, p50/p95/p99/max) : connexion auth, entrée en jeu, écho de marche, écho de chat, premier
coup après l'arrivée au contact ; trafic reçu ; marches sans écho en 5 s ; refus (`TS_SC_RESULT` non nul,
`TM_SC_CANT_ATTACK`) et déconnexions.

**Côté serveur**, si `DevConsole` tourne sur la même machine (aucun réglage : l'outil s'attache par EventPipe) :

- CPU (part de la machine), mémoire, threads du processus ;
- compteurs du runtime : pool de threads, GC, allocations, exceptions ;
- **attente de verrous** : les évènements de contention du runtime portent leur durée ; le rapport donne le nombre
  d'attentes et les millisecondes perdues par seconde ;
- le compteur `Navislamia` (`Game/Network/ServerMetrics.cs`), inerte sans auditeur :
  - durée d'un tick de chaque boucle (`combat`, `monster-ai`, `monster-movement`, `casts`, `buffs`, `creatures`,
    `pets`, `regeneration`, `ground-items`, `skill-effects`), comparée à son intervalle ;
  - traitement synchrone de chaque trame reçue, par identifiant (la partie asynchrone d'un gestionnaire n'y est pas) ;
  - passes de visibilité : objets (`SyncVisibleObjects`) et joueurs (`PlayerVisibilityService.OnMove`) ;
  - délai d'envoi : du moment où le plus ancien message d'un lot est mis en file à son écriture sur la socket ;
  - octets envoyés, trames reçues.

Les histogrammes du serveur sont publiés seconde par seconde : le rapport donne le p50 typique (médiane des médianes)
et les p95/p99 **de la pire seconde**. `dotnet-counters monitor -n DevConsole --counters Navislamia` montre les mêmes
mesures en direct.

## Lire le rapport

La section « Goulets détectés » liste les seuils franchis : une boucle dont le pire p99 dépasse son intervalle, un
écho de marche ou de chat p95 > 100 ms, une entrée en jeu p95 > 2 s, un délai d'envoi p99 > 50 ms, plus de 50 ms
d'attente de verrous par seconde, une file du pool de threads > 100 (des pointes de quelques dizaines au réveil simultané des minuteries sont normales), un CPU > 80 %, des bots hors jeu, plus de 1 %
de marches perdues. Chaque goulet confirmé devient une carte.

Limites : les bots tournent sur la machine du serveur et lui prennent du CPU ; le journal `Debug` de `DevConsole`
écrit une ligne par trame, ce qui pèse aussi (le rapport mesure la configuration réelle) ; les bots ne lancent ni
compétences, ni échanges, ni groupes.

## Premier passage (2026-10-06)

Machine de développement (12 cœurs), serveur et bots sur la même machine, journal `Debug`. Rapports :
[`load-tests/2026-10-06-50-100.md`](load-tests/2026-10-06-50-100.md) et, avant le correctif ci-dessous,
[`load-tests/2026-10-06-50-100-avant-correctif.md`](load-tests/2026-10-06-50-100-avant-correctif.md).

- **50 puis 100 clients sont tous entrés en jeu et y sont restés.** À 100 : écho de marche p95 0,9 ms (max 3,4),
  écho de chat p95 0,8 ms, entrée en jeu p95 4,3 ms, connexion auth p95 15 ms ; CPU du serveur 6 % de la machine au
  plus, 674 Mo ; 0,4 ms d'attente de verrous par seconde ; aucune boucle ne dépasse 3 ms dans sa pire seconde (le
  combat a 100 ms) ; délai d'envoi p99 de quelques millisecondes. **Aucun goulet à cette charge.**
- **Bug trouvé et corrigé** : `Client.Dispose` remettait `Connection` et `ConnectionInfo` à `null` à la déconnexion,
  alors que le registre de dégâts d'un monstre, son dernier attaquant, un cadavre en attente et le propriétaire d'un
  objet au sol gardent le client. Le tick suivant levait une `NullReferenceException` : **le tick de combat entier
  était abandonné pour tous les joueurs**, l'expiration des objets au sol aussi, et le coup fatal sur un monstre
  frappé par un joueur parti échouait — le monstre ne mourait plus (19 exceptions au premier passage, 0 au second).
  `Dispose` garde désormais les deux objets (drapeau `Client.Released`), une connexion fermée ignore les envois, et un
  joueur parti ne prend plus de part de récompense (`MonsterContribution`).
- **Écarts propres aux bots, pas au serveur** : 7 à 16 % des marches sont refusées par l'anti-triche (verdict
  « Correct ») parce que les bots marchent en ligne droite à travers les obstacles `.nfa`, là où un vrai client
  contourne ; et 60 à 70 % des attaques n'aboutissent à aucun coup en 15 s, le monstre ayant bougé depuis
  la position visée (les bots ne poursuivent pas).
- Ce que ce passage ne couvre pas : compétences, groupes, échanges, plusieurs zones, une machine dédiée, plus de
  100 clients.

## Test lourd et profil CPU (2026-12-15)

```powershell
# Une fois : les comptes heavy001…heavy500.
dotnet run --project tools/LoadTest -c Release -- seed --prefix heavy --count 500
# 100, 250 puis 500 clients ; rapport et traces dans artifacts/loadtest/ (ignoré par git).
dotnet run --project tools/LoadTest -c Release -- heavy --report artifacts/loadtest/heavy.md
```

`heavy` est un préréglage de `run` (toute option le surcharge) : comptes `heavy…`, étapes 100/250/500 tenues 90 s,
montée de 20 clients/s, marche toutes les ~1,5 s dans un rayon de 200, chat toutes les ~8 s, chasse à 500 unités, et :

- **`--crowd`** : tous les personnages sont créés de la même race, donc sur le même point de départ de l'île des
  apprentis. Chacun voit tous les autres : c'est le pire cas de la diffusion entre joueurs (chaque marche, chaque
  ligne de chat locale part à N observateurs). Ne joue qu'à la création : les personnages existants gardent leur race.
- **`--parties 8`** : le premier bot de chaque tranche de 8 envoie `/pcreate`, invite les sept suivants (`/pinvite`),
  qui répondent à la ligne `INVITE` par `/pjoin` ; chaque membre parle ensuite en chat de groupe (type 10) toutes les
  ~10 s (`--party-chat-interval`), dont l'écho est mesuré. Le chef dissout le groupe en partant (`/pdestroy`), sinon
  le groupe survivrait au test (les groupes sont persistés).
- **`--profile`** (`--profile-seconds 20`) : pendant chaque étape, une fenêtre de 20 s au milieu du palier est
  échantillonnée par EventPipe (`Microsoft-DotNETCore-SampleProfiler`, une pile par milliseconde et par thread, plus
  les évènements JIT/chargeur et le rundown pour nommer les méthodes et lire leurs cartes IL). La trace est écrite en
  `<rapport>-traces/<N>-clients.nettrace` ; **l'analyse ne tourne qu'après le test**, jamais pendant un palier mesuré.

### Ce que donne le profil

Seuls les échantillons de type *Managed* comptent (un thread bloqué ou en code natif n'est pas du CPU, la même
approximation que PerfView) : un échantillon ≈ 1 ms de CPU. Le rapport ajoute à chaque étape :

- **Lignes chaudes** : pour chaque pile, la première frame du code du serveur en partant de la feuille, résolue en
  `fichier:ligne` par les PDB du serveur (dossier de l'exécutable observé), avec les méthodes appelées où le temps passe
  vraiment (une ligne qui appelle `Dictionary.TryGetValue` y montre ce coût).
- **Chemins chauds** : les frames du serveur de la racine à la feuille (`CombatService.Tick → ProcessSwing → …`),
  récursion repliée.
- Temps inclusif par méthode du serveur, et temps propre par méthode tous modules confondus.
- Un fichier `.folded` (piles repliées) à ouvrir dans https://www.speedscope.app ou `flamegraph.pl` ; le
  `.nettrace` s'ouvre dans PerfView ou Visual Studio.

Sans PDB (build sans symboles), une ligne retombe sur `Type.Méthode +IL_xxxx`.

### Premier passage lourd (2026-12-15)

Rapport : [`load-tests/2026-12-15-heavy-100-250-500.md`](load-tests/2026-12-15-heavy-100-250-500.md). Même machine
(12 cœurs) pour le serveur et les bots, journaux du serveur en `Information`.

- **500 clients en foule, tous entrés et restés en jeu.** Écho de marche p95 9,5 ms (p99 13,6, max 120), chat local
  p95 8,6 ms, chat de groupe p95 9,6 ms ; 88 000 trames/s et 3,6 Mio/s écrites par le serveur ; CPU du serveur 8 % de la
  machine en moyenne, 38 % au plus ; 1,1 Go.
- **Goulets franchis à 500** : attente de verrous 80 ms/s (seuil 50) et file du pool de threads jusqu'à 501 (241 à 250
  clients). La diffusion d'une marche (`PlayerVisibilityService.OnMove`) a un p99 de 104 ms dans sa pire seconde.
- **Ce que le profil désigne** : la diffusion entre joueurs, en O(N) par marche et par ligne de chat. Lignes chaudes :
  `GameClient.cs:1448` (l'envoi du chat local à chaque pair en vue), `PlayerVisibilityService.cs:191` (un verrou de
  visibilité pris par pair, d'où l'attente de verrous), `PlayerVisibilityService.cs:466`, `:256`, `:346`, puis
  `Connection.cs:376` (`WSASend`, un appel système par lot et par connexion).
- **Limite de la mesure** : le profil ne compte que le code managé en cours d'exécution (≈ 63 ms/s à 500 clients),
  alors que le processus consomme bien plus (le noyau dans `WSASend`/`WSARecv`, le GC, l'attente active des
  verrous). Il classe les lignes du serveur entre elles ; il ne dit pas tout le CPU.
- Côté bots, sans incidence sur le serveur : 2 719 marches refusées (`ACCESS_DENIED`, des lignes droites à travers les
  obstacles), et presque aucun combat (le point de départ de l'île n'a pas de monstres à portée).

## Combat simulé et profil CPU complet (2026-12-15, suite)

```powershell
# Combat : 250 puis 500 bots répartis par groupe sur 25 terrains de monstres, CPU complet (administrateur).
dotnet run --project tools/LoadTest -c Release -- combat --etw --report artifacts/loadtest/combat.md
# Foule de 100/250/500 avec le profil complet (administrateur).
dotnet run --project tools/LoadTest -c Release -- heavy --etw --report artifacts/loadtest/heavy.md
# Relire une capture ETW après coup (sans droits) : fichier, pid du serveur, dossier des PDB, rapport.
dotnet run --project tools/LoadTest -c Release -- analyze-etw artifacts/loadtest/x-traces/500-clients.etl <pid> DevConsole/bin/x64/Release/net11.0 profil.md
```

**Combat (`combat`, `--hunt N`)** : les terrains sont les zones les plus denses du catalogue du serveur
(`monster-spawns.73.json`), au niveau moyen de monstres demandé (`--hunt-monster-levels 1-60`, lu dans Arcadia),
espacées d'au moins 1 000 unités ; un groupe de 8 par terrain. Chaque bot tape ce qu'un testeur taperait :
`/immortal on`, `/level 60` (`--hunt-level`) et `/warp` vers son terrain, puis chasse ce qu'il voit à 400 unités et
**poursuit** sa cible (il remarche vers la destination de chaque `TS_SC_MOVE` du monstre, comme le client). Les
commandes MJ demandent la permission 100 : l'outil la donne aux personnages du préfixe (`heavy001`…, trois chiffres
exactement) au début et **la retire à la fin**, même sur une erreur. **À ne lancer que sur un serveur de test** : pendant
le test, ces comptes au mot de passe connu sont MJ. `/level` est persistant (les personnages restent niveau 60) ;
`/immortal` ne l'est pas.

**Placement (`--place x,y`)** : une position est sauvegardée, donc après un test de combat les personnages restent sur
les terrains. Le préréglage `heavy` les remet au point de départ Gaïa de l'île des apprentis (164335, 49510) avant
de jouer, pour que la foule soit la même d'un passage à l'autre.

**Profil complet (`--etw`)** : une session ETW échantillonne le noyau chaque milliseconde avec la pile entière —
noyau, runtime natif (GC, JIT, attente active des verrous) et code managé —, limitée aux évènements CLR du serveur,
puis une seconde session fait le *rundown* CLR ; `TraceEventSession.Merge` (KernelTraceControl, fourni avec
TraceEvent) les réunit avec l'identité des images, et les modules natifs qui pèsent sont nommés depuis le serveur de
symboles Microsoft (cache `%TEMP%\NavislamiaSymbols`). Le rapport ajoute le temps par module. **Il faut un
processus élevé** (administrateur) ; sans, l'outil le dit et n'enregistre rien. EventPipe reste le défaut (`--profile`).

**Piège de mesure** : l'arrêt d'une capture, EventPipe comme ETW, déclenche le *rundown* du CLR dans le serveur, qui
énumère toutes les méthodes chargées et bloque brièvement le runtime. La seconde qui suit montre alors des boucles à
~500 ms et des attentes de verrous de plus d'une seconde (vu sur un essai à 24 clients) : un artefact de la mesure,
pas du serveur. Les pires secondes d'un palier profilé sont à lire avec cette réserve.

### Passages du 2026-12-15 après les points 1-3, profil complet

Rapports : [`2026-12-15-heavy-etw-100-250-500.md`](load-tests/2026-12-15-heavy-etw-100-250-500.md) (foule) et
[`2026-12-15-combat-etw-250-500.md`](load-tests/2026-12-15-combat-etw-250-500.md) (combat). Même machine, capture ETW.

- **Foule à 500, après les points 1-3** (une seule interrogation de l'index et un verrou par pair à chaque marche,
  index en lecteurs/écrivains, alertes de refus limitées) : écho de marche p95 10,2 ms (9,5 avant), chat p95 9,2 ms,
  attente de verrous 113 ms/s (80 avant), CPU 9 % de la machine. **Aucun gain visible côté client** : la diffusion
  n'était pas le vrai coût, et la mesure diffère (capture ETW, personnages niveau 60).
- **Ce que le profil complet montre enfin** : à 500 en foule, ≈ 860 ms de CPU par seconde pour le serveur, dont
  **≈ 60 % dans la pile réseau du noyau** (`ntoskrnl`, `tcpip.sys`, `netio.sys`, `afd.sys`) et **68 % sous une seule
  ligne, `Connection.cs:376`** (`WSASend`, un appel système par lot et par connexion, ≈ 88 000 trames/s) ; le code du
  serveur lui-même pèse ≈ 8 %. Le goulet est le **nombre d'envois**, pas la logique de visibilité.
- **Combat à 500** (25 terrains, groupes de 8) : 500/500 en jeu, 16 785 coups portés, 286 monstres tués, 2 433
  attaques ; écho de marche p95 4,1 ms, CPU 4 % de la machine (≈ 410 ms/s pour le serveur, 49 % sous `WSASend`),
  attente de verrous 5 ms/s, boucles sous leur intervalle (combat 87 ms au pire pour 100). Le premier coup reste lent
  côté bots (p50 93 ms, p95 16,5 s) : les bots marchent vers un monstre qui bouge et le serveur retient le coup tant
  qu'il n'est pas à portée. Ligne chaude propre au combat : `TitleService.UpdateAsync` (`TitleService.cs:105-120`),
  qui relit le personnage, ses compétences, ses quêtes et ses quêtes finies **en base à chaque monstre tué**.
- Un bot sur 500 n'est pas entré au premier palier de la foule : `TS_AC_RESULT` jamais reçu en 30 s de l'AuthServer
  (une fois sur 500 connexions simultanées ; à suivre si cela se répète).

### Titres et regroupement des envois (2026-12-15, v2)

Rapports : [`2026-12-15-heavy-etw-v2.md`](load-tests/2026-12-15-heavy-etw-v2.md),
[`2026-12-15-combat-etw-v2.md`](load-tests/2026-12-15-combat-etw-v2.md).

- **Titres à chaque meurtre (gardé)** : un monstre qu'aucune condition ne compte ne relance plus l'évaluation tant que
  la session n'a pas changé (`TitleService.RecordMonsterKillAsync`, signature de session). Combat à 500 :
  `TitleService` disparaît du profil, CPU du serveur 410 → 364 ms/s, écho de marche p95 4,1 → 2,7 ms, chat p95
  3,4 → 2,7 ms, même volume de combat (16 461 coups, 279 morts).
- **Regroupement par `Task.Yield` dans la boucle d'envoi (retiré)** : 19 713 écritures/s contre ≈ 18 400 avant,
  médiane 2 trames par écriture, écho de marche p95 10,2 → 13,1 ms en foule. Aucun gain, un léger coût : retiré. La
  mesure `navislamia.send.frames` (trames par écriture) reste. Réduire vraiment les appels système demanderait de
  retenir les envois quelques dizaines de millisecondes, donc de la latence : non fait.
