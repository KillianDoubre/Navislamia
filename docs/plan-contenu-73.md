# Plan d'implémentation — contenu et données propres à l'Epic 7.3 (2026-12-15)

Ce plan reprend la section *Contenu et données* de `reste-a-faire.md`. Chaque point a été instruit avec les sources du
dépôt et la table du client lui-même : les 50 `db_*.rdb` extraits de `Epic_7_3/data.000`
(`tools/provision-navislamia/extract_client.py`, sortie dans `artifacts/client73/`, non suivie par git), son
`db_string.rdb` (127 840 chaînes, dont les marqueurs `<(version:x.y)>` de Gala Lab), et le serveur officiel
(`Rappelz/program/server/GameServer`, source 2015 ; `CaptainHerlockServer.exe` 2012-11 et sa PDB).

Ordre conseillé : lot 1 (Grâce de Gaïa, le seul vrai contenu 7.3 manquant), lot 2 (contenu 7.4 à retirer), lot 3
(courbes du client), lot 4 (apparitions), lot 5 (déclencheurs d'IA), lot 6 (audit des étiquettes de version).

---

## Lot 1 — La Grâce de Gaïa (« Grace »), compétence commune 7.3

**Fait le 2026-12-15** (`docs/packet-specs/1004-bonus-exp-jp.md`).

### Constat

- **Ce n'est pas un système à part : c'est la compétence 50401, « Grace<Common Skill(version:7.3)> »** (texte
  `50050401`, infobulle `40050401` : « Increases the amount of experience points earned for your pet and yourself as
  well as the chance monsters will drop items. Grace Slivers are required to use this skill; the higher the rank of the
  skill, the more slivers are required »). Elle est dans `db_skill.rdb` du client (enregistrement 1381) et dans Arcadia.
- **Données (Epic 7, `SkillResource`)** : `effect_type` 314 (`EF_ADD_STATE_BY_USING_ITEM`), état 314101, niveau
  d'état 1, durée `1800 + 22,5 × niveau` s (`state_second_per_enhance` 33,8), incantation 3 s, recharge 18 000 s,
  coût 1 PM, cible soi. `var1 = 690304` est l'objet payé, **« Grace Sliver »** (nom `10690304`), et `var2…var20` le
  nombre d'éclats par niveau : 1, 1, 1, 1, 1, 2, 2, 2, 8, 12, 23, 37, 55, 76, 107, 129, 206, 330, 500.
- **Elle s'apprend par carte** : dix objets « Grace card<Common Skill(version:7.3)> » (`ItemResources.SkillId = 50401`),
  par la reliure de carte (284) déjà en place.
- **L'état 314101** a l'effet 201, `EF_AMP_AND_INC_ITEM_CHANCE`, valeurs `{0,5 ; 0 ; 0,5 ; 0 ; 0,25 ; 0}`, et
  l'infobulle `60314101` « Drop Rate, Character EXP, Creature EXP increased ». Le serveur officiel
  (`CalculateStat.cpp:2803-2809`, `3107-3110`, `4624-4634`) en tire :
  - chance d'objet `fItemChance += (v0 + v1 × niveau) × 100` → **+50** ;
  - `m_fEXPMod += v2 + v3 × niveau` → **+50 % d'EXP et de JP** pour le joueur ;
  - `m_fActiveSummonExpAmp += v4 + v5 × niveau` → **+25 % d'EXP pour la créature invoquée** (et non +50 % : la donnée
    Epic 7 dit 0,25).
- **Ce que le dépôt fait aujourd'hui** :
  - le type 314 n'est lancé que depuis un objet ; **une compétence 314 apprise est refusée** (`SkillCastService`,
    « Its price is judged on the bag, which only the item use reads » → `AccessDenied`). La Grâce est donc inutilisable ;
  - l'effet d'état 201 n'est pas modélisé : même posé, il ne donnerait rien ;
  - **la chance d'objet n'est appliquée nulle part au butin** : `StatBlock.ItemChance` est calculé (chance/5) mais
    `DropRoll` ne le lit pas, alors que l'officiel multiplie chaque tirage par `1 + ItemChance × 0,01`
    (`StructMonster.cpp:1794`, `checkDrop`). C'est un écart de fidélité général, pas seulement pour la Grâce ;
  - le bonus d'EXP d'un état n'est pas envoyé au client : l'officiel l'annonce par `setBonusMsg(BONUS_IN_GAME, …)`
    (`StructPlayer.cpp:8222-8227`), c'est-à-dire `TM_SC_BONUS_EXP_JP` (1004), le paquet que le client lit et que le
    serveur n'émet jamais (voir `inventaire-client-73.md`).

### Travail

1. **Lancer une compétence 314 apprise** (`StructSkill.cpp:1852-1867` puis `3404-3420`) : niveau demandé 1 à 19 ; au
   lancement, refus `NOT_ENOUGH_ITEM` si le sac n'a pas `var(niveau)` unités de l'objet `var0` ; au tir, effacement
   de ces unités (254/255), puis l'état. Même chemin pour l'objet et pour la compétence apprise, sans recharge doublée.
2. **Effet d'état 201** dans les statistiques : `ItemChance += (v0 + v1 × niv) × 100`, `ExpMod += v2 + v3 × niv`,
   `ActiveSummonExpAmp += v4 + v5 × niv`, sur le joueur seulement (`StructPlayer::applyState`).
3. **Chance d'objet au butin** : `DropRoll` multiplie la chance de chaque emplacement par
   `1 + ItemChance × 0,01` du tueur (du maître pour une invocation), avant le facteur des cartes de créature, comme
   `checkDrop`. Couvre la chance (`Luck / 5`, déjà calculée) et la Grâce.
4. **EXP** : `bonus.exp = ExpMod × exp`, `bonus.jp = ExpMod × jp` ajoutés au gain de monstre ; la créature reçoit
   `exp × ActiveSummonExpAmp` (1 par défaut). Lire `StructPlayer::procEXP`/`addEXP` (`StructPlayer.cpp:8200-8270`)
   pour l'ordre exact face aux bonus PC bang, stamina et donjon déjà en place.
5. **Paquet 1004** `TM_SC_BONUS_EXP_JP` : poser sa disposition 7.3 (rzu `TS_SC_BONUS_EXP_JP.h`, 13 octets à vide +
   une entrée par bonus) et l'émettre comme `setBonusMsg` (type `BONUS_IN_GAME` pour la Grâce, et les types PC bang /
   stamina déjà appliqués). Fiche `docs/packet-specs/1004-bonus-exp-jp.md`.

### Tests et vérification

- Tests : lancement refusé sans éclats, coût par niveau (1 → 1, 9 → 8, 19 → 500), éclats retirés au tir seulement ;
  état 201 → +50 % EXP/JP, +25 % EXP de créature, chance d'objet +50 ; `DropRoll` avec chance ; trame 1004 aux bons
  offsets.
- En jeu : `/item` d'une carte Grâce et d'éclats, reliure, lancement, icône et compte à rebours (l'infobulle 60314101
  existe), comparer l'EXP d'un même monstre avec et sans l'état, affichage du bonus.

---

## Lot 2 — Le Labyrinthe de Cubric est du contenu 7.4 : le retirer

**Fait le 2026-12-15** : `ClientLaterContent`, `tools/export_client_later_content.py` (`socle-donjons-instances-secrets.md`, fin).

### Constat

- **Les quêtes 3601, 3603, 3606 et 3608 ne manquent pas de script : elles appartiennent à la chaîne 3600-3609,
  « The Labyrinth »**, dont **chaque titre porte `<(version:7.4)>` dans la table de chaînes du client** (ce sont les dix
  seules quêtes d'Arcadia ainsi marquées). Ce sont des quêtes 701 dont l'objectif est posé par le Lua
  (`Value1` = 90605020 « Exio Located », 90605021, 90605054, 90605056) ; leurs PNJ ont les contacts
  `npc_quest_cubric_mullog/livedy/into_livedy/romeo/juliet` (11690, 11691, 11698, 11699, 11700).
- **Le client 7.3 ne peut pas afficher Cubric** :
  - l'instance 30000 est en (97273, 30230), soit la tuile `m006_001`, **absente de l'archive du client** (ni `.nfm`,
    ni `.nfa`, ni `.qpf`) ; les PNJ 11691, 11698-11700 y sont aussi ;
  - le modèle du portail `warp_gate(60101)`, `dungeon_cubrick_warpgate01`, **n'existe pas dans l'archive**, et aucun
    `.qpf` du client ne pose le prop 60101 ;
  - les sources en ligne datent Cubric de l'Epic 7.4 (2012).
- **Mais le PNJ 11690 (Mollok, `npc_quest_cubric_mullog`) est posé en ville** (98841, 129203, tuile `m006_008` qui
  existe, `LocalFlag` 0) et offre la quête 3600 : un joueur 7.3 peut entrer dans une chaîne qui mène à une zone
  qu'il ne verra jamais.

### Travail

1. Retirer la chaîne de quêtes 3600-3609 de l'offre (règle de données, pas un cas codé en dur : une quête dont le titre
   client est marqué `version` > 7.3 n'est pas proposée), et les PNJ 11690, 11691, 11698, 11699, 11700 du monde (même
   règle sur le nom de PNJ, sinon une liste documentée).
2. Retirer l'instance 30000 du catalogue de donjons (`tools/export_dungeon_resources.py`, comme 40000-70000) et les
   props 60101/60102/60154 qui y mènent ou en sortent ; corriger `socle-donjons-instances-secrets.md` (« 7.3 n'a que
   Vulcanus »).
3. Garder les données en base (le filtre ne supprime rien qui soit référencé) ; noter la décision dans
   `filtre-ressources-73.md`.

### Tests et vérification

Le catalogue n'offre aucune quête marquée 7.4 ; les PNJ 11690-11700 ne sont pas posés ; l'instance 30000 est absente ;
en jeu, plus de Mollok en ville.

---

## Lot 3 — Les courbes d'EXP et de JP du client 7.3 (`db_exp.rdb`)

**Fait le 2026-12-15** : `tools/export_client_exp.py` → `DevConsole/level-curve.73.json` (lu par `LevelingService`, prioritaire sur `LevelResources`) et `job-level-costs.73.json` (la classe maître s'arrête à JLv 50) ; niveau maximum 180. Reste : vérifier en jeu que le client grise le bouton JLv au coût 0.

### Constat

- `db_exp.rdb` du client : 300 enregistrements de 24 octets, `exp` int64 puis les coûts JLv `jp_0…jp_3` int32.
- **EXP** : identique à `LevelResources` (9.4) de 1 à 172, **différente de 173 à 300** (128 niveaux, jusqu'à 2,9 fois).
- **JP** : identique à `job-level-costs.73.json` sauf **la classe maître de JLv 50 à 59, à 0 dans le client** : en 7.3 le
  plafond de la classe maître serait **JLv 50**, contre 60 implémenté (l'export 9.4 y a des coûts gigantesques).
- **Niveau maximum** : le dépôt prend le nombre de lignes (300). La source officielle 2015 dit `GameRule::nMaxLevel =
  180` (« Epic 9.1 ») ; la valeur 7.3 n'est pas établie (170 selon l'histoire du jeu, depuis l'Epic 5.1).

### Travail

1. Exporter `db_exp.rdb` (`tools/export_client_exp.py`, même lecteur que `client73_ids.py`) vers
   `DevConsole/level-curve.73.json` ; `LevelingService` et les coûts JLv le lisent à la place de `LevelResources` et
   de l'export 9.4. Garder `LevelResources` pour les autres usages.
2. ~~**Niveau maximum**~~ : **fait le 2026-12-15, décision de Killian : 180** (`GameRules:MaxLevel`, la valeur de
   `GameRule::nMaxLevel` de la source officielle 2015). `LevelingService` plafonne au plus petit de la table et de la
   règle, lue en direct ; l'expérience au-delà est gardée. Test : `The_level_cap_is_the_game_rule_not_the_length_of_the_table`.
3. **Plafond JLv de la classe maître à 50** si le client le confirme : vérifier dans `SFrame.exe` que le bouton JLv
   se grise quand le coût lu vaut 0.

### Tests et vérification

Courbe = table du client octet pour octet ; montée de niveau plafonnée ; coût JLv 50 de la classe maître → `LimitMax`.

---

## Lot 4 — Les apparitions `raid_respawn`

**Fait le 2026-12-15** : `Import-MonsterSpawns.ps1` les laisse de côté (`-IncludeRaidRespawn` pour les garder) ; 3 630 instances retirées, 36 936 restent (`docs/world-spawning.md`).

### Constat

- `monster_respawn.lua` (Epic 7) le dit en commentaire : la fonction de réapparition de terrain est ignorée dans les
  donjons de raid, et `raid_respawn` est ignorée sur les terrains et dans les donjons ordinaires.
- Le serveur officiel range ces populations dans `g_vRaidMonsterRespawnInfo` (`ScriptNPC.cpp:658`, `:699`) et
  **ne les lit jamais** (seul `RegisterRaidMonsterRespawnInfo` y touche, `GameContent.cpp:2401`). Les salles de raid du
  dépôt ont leurs propres apparitions (`dungeon-resources.json`).
- `tools/Import-MonsterSpawns.ps1` les ajoute pourtant au monde ouvert (lignes 113-116, 268-269 : `Raidmob_ID`,
  `Raid_Raremob_ID`).

### Travail

1. Ne plus ajouter `Raid`/`RaidRare` aux populations (une option de l'outil pour les garder étiquetées, sans les poser).
2. Régénérer `monster-spawns.73.json` et mesurer l'écart (instances retirées par carte) ; mettre à jour
   `docs/world-spawning.md` (*Not modelled* → fait) et `MonsterSpawnCatalogTests`.

### Tests et vérification

Aucun identifiant des colonnes `Raidmob_ID`/`Raid_Raremob_ID` dans le catalogue ; nombre total d'instances avant/après
noté dans la fiche.

---

## Lot 5 — Les 19 profils d'IA sans action

**Fait le 2026-12-15 (conclusion : rien à ajouter).** Les 16 copies de `ETC_run_monster_skill.lua` présentes en local
(Epic 7 Part 4, Epic 8 Part 1-2, Epic 9 Part 1 et ses huit variantes régionales, la source officielle
`program/server/GameServer` et `ServerRelease`), ainsi que les 1 235 fichiers Lua de `A:\Rappelz Kiff\Rappelz`,
n'ont **aucune branche** pour les 13 monstres restants (31, 32, 84, 85, 251, 252, 255, 256, 917, 937, 941, 942, 946).
Leur déclencheur appelle `trigger`, qui ne fait alors rien chez l'officiel : les laisser inertes **est** le comportement
officiel. Les 6 pièges anti-bot ne sont pas reconstruits (décision du 2026-12-15).

### Constat

| Monstres | Nature | Source |
|---|---|---|
| 130041, 150041, 150043, 150044, 150046, 150049 | **Pièges anti-bot** (« Auto Trap ») | `ETC_run_monster_skill.lua` (Epic 7) écrit ce comportement pour les pièges 5041, 5043… : état 5997 niveau 9 au déclencheur 0 ; 13005, 5997 niveau 11 pendant 24 h et `set_auto_user` au déclencheur 1 |
| 31, 32 (Windsong) | Déclencheur type 3, valeur 1 | aucune branche dans les Lua disponibles |
| 84, 85 (Stonehenge, Crazy Mountain, rang 13) | Types 3 (5) et 4 (30) | idem |
| 251, 252, 255, 256 (suivants de chefs de groupe) | Types 4 (10) et 4 (11) | idem |
| 917, 937, 941, 942, 946 (Marduka de terrain) | Type 4 (7 ou 9) | idem |

Aucun de ces liens n'a de compétence dans `MonsterSkillResource` (Epic 7 ni 9.4) : leurs déclencheurs font autre
chose que `monster_skill_cast` (états, renforts, messages).

### Travail

1. ~~**Pièges 130041…150049**~~ : **décision du 2026-12-15 : pas de pièges anti-bot.** Ils ne sont pas reconstruits et
   restent hors du monde (`MonsterSpawns:UseAutoTrap` = false partout).
2. **Les 13 autres** : chercher la branche dans d'autres copies du Lua (VPS `reference/official2015/Resource/Script`,
   copies Epic 8/9) ; à défaut, les laisser inertes et l'écrire dans la fiche. Ne rien inventer.
3. Documenter la sémantique des types de déclencheur 3 et 4 (lecture de `MonsterSkillBase`/`StructMonster` officiel).

---

## Lot 6 — Icônes d'états et contenu marqué « version » postérieur à 7.3

**Fait le 2026-12-15** : `tools/audit_client_versions.py`, résultat dans `filtre-ressources-73.md` (seul l'arbre du Chaton Lydian, gardé, est atteignable). Reste à vérifier en jeu : l'icône de quelques états, dont 314101.

### Constat

- **Les icônes d'états sont probablement réglées par le filtre 7.3** : le client nomme un état par la chaîne
  `60000000 + id` ; **les 1 569 états d'Arcadia en ont une**, ainsi que tous ceux que posent les compétences (505),
  les objets (203) et le Lua (37). L'état 41102536, invisible en jeu en septembre, a été retiré par le filtre.
- **Mais `db_string.rdb` contient des chaînes d'épopées plus récentes** (marqueurs jusqu'à `version:8.2`) : la table du
  client est une reconstruction. **77 états d'Arcadia sont marqués > 7.3**, dont 32 posés par des compétences (45629,
  et les 48001-48070 sans texte, 147101…) et 1 par un objet (4103).

### Résultat de l'audit et décisions (2026-12-15)

Un marqueur `version` date le **texte** (la table de chaînes du client est une reconstruction tardive), pas forcément
le contenu. Atteignable par un joueur :

| Ressource | Marqueur | Décision |
|---|---|---|
| Labyrinthe de Cubric (quêtes 3600-3609, PNJ 11690-11700, instance 30000) | 7.4 ; tuile `m006_001` et modèle du portail absents de l'archive | **retiré** (lot 2) |
| Chaton Lydian (créatures 4601-4603, carte 540079, compétence 45629 « Unity: Lydian ») | état 145629 en 7.4 ; créature, monstres et carte présents dans le client | **gardé** : le client l'affiche |
| PNJ 11857 Harok, capitaine des Vanguards | nom 8.2, titre 8.1 ; PNJ présent dans le client | gardé, rien à faire |

Inatteignables, donc sans effet : les 31 compétences 48001-48140 (états 8.1, aucun arbre, carte, objet ni monstre) et
l'état 4103 (seul l'objet 691128, absent d'Arcadia, le posait).

### Travail

1. Outil d'audit `tools/audit_client_versions.py` : pour chaque ressource que le serveur peut atteindre (compétence,
   objet, état, quête, PNJ, monstre), le marqueur de version de sa chaîne client ; rapport dans
   `filtre-ressources-73.md`.
2. Décider ressource par ressource : retirer de l'offre ce qui est marqué > 7.3 et atteignable par un joueur (même
   règle que le lot 2), garder ce que rien n'atteint.
3. Vérification en jeu : `/buff` de quelques états (dont 314101), icône et compte à rebours.

---

## Synthèse

| Lot | Contenu | Nature | Effort |
|---|---|---|---|
| 1 | Grâce de Gaïa : compétence 314 apprise, état 201, chance d'objet au butin, EXP, paquet 1004 | **contenu 7.3 manquant** + écart de fidélité général (la chance n'agit pas sur le butin) | moyen |
| 2 | Cubric / Labyrinthe (quêtes 3600-3609, PNJ 11690-11700, instance 30000) | contenu 7.4 à retirer | faible |
| 3 | Courbes `db_exp.rdb`, niveau maximum, plafond JLv maître | données du client | faible à moyen |
| 4 | `raid_respawn` | filtre d'import | faible |
| 5 | 19 profils d'IA | 6 pièges reconstruits, 13 à sourcer ou laisser inertes | faible |
| 6 | Audit des marqueurs de version | données | moyen |

**Décisions du 2026-12-15** : niveau maximum 180 (fait) ; pas de pièges anti-bot ; ressources marquées > 7.3 :
Cubric retiré (lot 2), **le Chaton Lydian gardé** (voir lot 6). Plus rien à trancher dans ce plan.
