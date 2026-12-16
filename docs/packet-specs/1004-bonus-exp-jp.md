# 1004 — `TM_SC_BONUS_EXP_JP` et la Grâce de Gaïa (2026-12-15)

Lot 1 de `docs/plan-contenu-73.md`.

## Le paquet

Serveur → client seulement. `StructPlayer::sendBonusExpJpMsg` (source officielle 2015, `StructPlayer.cpp:13067-13100`),
structure `TS_SC_BONUS_EXP_JP` (`GameMessage.h:2134-2151`, `#pragma pack(1)`) :

| offset | type | champ |
|---|---|---|
| 0 | en-tête 7 | `Length`, `ID` = 1004, `Checksum` |
| 7 | `uint32` | `handle` du joueur |
| 11 | `uint16` | `count` |
| 13 + 20 × i | `int32` | `type` (`StructPlayer::BONUS_TYPE`) |
| 17 + 20 × i | `int32` | `rate`, en pour cent, pour l'affichage |
| 21 + 20 × i | `int64` | EXP ajoutée par ce bonus |
| 29 + 20 × i | `int32` | JP ajoutés par ce bonus |

**Taille : 13 + 20 × n.** Rien n'est envoyé sans ligne (`if( !pMsg->count ) return;`). Le client 7.3 aiguille 1004
(`tools/client73_packets.py`, `0x67e653`). Types (`StructPlayer.h:1464-1471`) : 0 PC bang allié, 1 stamina, 2 PC bang
premium, 3 stamina de créature, 4 potion de croissance, 5 bonus « en jeu » (états). La PDB 2012-11 donne le même ordre
(0 à 5, `MAX_BONUS_TYPE` = 6).

Moment : `onExpChange` envoie la 1003 puis la 1004 ; le dépôt l'envoie juste après la 1003 d'un monstre tué
(`CombatService`), avec les lignes que `MonsterRewardBonuses.Apply` a calculées (`BonusLine`). Le bonus de donjon du
dépôt (`DungeonRewardBonusRate`) n'est pas officiel et n'a pas de ligne.

## Ce que lit le client 7.3 (`SFrame.exe`)

- **Lecture** (`0x67e653` → `0x673b60`) : `count` (u16 @11) puis `count` entrées de 20 octets dès l'offset 13, copiées dans
  un message interne `0x65`. Le `handle` n'est pas lu.
- **Mise en file** (`0x496961`) : les entrées vont au joueur local, pas au handle reçu. Chaque type devient un « genre »
  d'affichage ; **un type ≥ 5 est rejeté** (`cmp eax,4` / `ja`).
- **Affichage différé** (`0x4a3c40`) : « You have gained X EXP and Y JP » (texte 203) environ 2 s après la réception, les
  lignes de bonus de 2,3 à 3,5 s selon leur genre, par le message `0x406` (`0x54fbdb`, contrôle du seul handle local) puis
  le formatage `0x5520b0`. Aucune autre condition : ni option du client, ni propriété PC bang, ni ordre des trames.

| type | bonus officiel | texte client |
|---|---|---|
| 0 | PC bang allié | 225 `smsg_bonus01` « PC Room Bonus N % » |
| 1 | stamina | 226 `smsg_bonus02` « Stamina Bonus 100% » (taux écrit en dur) |
| 2 | PC bang premium | 231 `smsg_bonus_double` |
| 3 | stamina des créatures (Animal Cracker) | 240 `smsg_bonus_ogok` |
| 4 | potion de croissance (super save) | 244 `smsg_bonus04` « Growth Potion Effect 200% » |
| 5 | bonus « en jeu » (états, dont la Grâce) | **aucun : ignoré** |

**Le type 5 n'est jamais affiché par ce client.** Le serveur l'envoie quand même : l'officiel 2012-11 fait de même
(`setBonusMsg( BONUS_IN_GAME, … )`), et l'EXP est bien créditée. Ce n'est pas un défaut du serveur.

## Types 3 et 4, règle stamina / PC bang premium (2026-12-16)

Port de `StructPlayer::AddExp`, `getStaminaBonus`, `getSuperSaveBonus`, `distributeExpToSummons` (source 2015,
`StructPlayer.cpp:8171-8378`), recoupé avec le binaire 2012-11 : sa PDB porte `BONUS_SUMMON_STAMINA`, `BONUS_SUPER_SAVE`,
`SUPER_SAVE_0..4`, `SUMMON_GROWING_CRACKER_WITH(OUT)_PENALTY`, `bApplyStaminaBonusInPremiumPCBang` et
`distributeExpToSummons(const Experience&, __int64)` ; son `.data` (`CaptainHerlockServer.exe`, 0x4f63d0) contient
`fSuperSaveBonusRate` = 2.0, `fSummonStatminaSaveBonusRate` = 0.5, puis `anSuperSaveLevelMinLimit` = `{1, 121, 131, 141, 121}`
et `anSuperSaveLevelMaxLimit` = `{130, 140, 150, 160, 160}`.

- **Ordre des lignes** (celui des `setBonusMsg`) : PC bang (0 ou 2), stamina (1), potion (4), en jeu (5), créatures (3).
- **Potion de croissance (4)** : un état `EF_MISC` 4102 (niveaux 1-130), 4110 (121-140), 4111 (131-150), 4112 (141-160)
  ou 4113 (121-160) pose `m_bSuperSave` si le niveau est dans la tranche. Bonus `2,0 ×` le gain **après** PC bang, ligne
  `rate` 200, indépendant de la stamina et du PC bang. 4116 et 4119 (151-180) n'existent ni en 2012 ni en Epic 7.
- **Animal Cracker (3)** : 9923 (sans pénalité) ou 9924 (avec pénalité ; même `duplicate_group_1` 26, jamais les deux).
  Bonus = `0,5 ×` le gain **avant** tout bonus (après immoralité et plafond d'invocation), tronqué. Chaque créature active
  (sortie, vivante, à portée de vue, sous son plafond d'EXP) le reçoit en plus de sa part ordinaire ; avec pénalité,
  seulement une créature de niveau inférieur au maître. Sans pénalité, une créature au niveau du maître ou au-dessus, qui
  ne prend aucune EXP de chasse, reçoit quand même le bonus. Ligne 3 (`rate` 50, EXP = le bonus, JP 0) si au moins une
  créature l'a reçu.
- **Stamina en PC bang premium** : sans `GameRules:ApplyStaminaBonusInPremiumPcBang` (faux par défaut), un joueur en PC
  bang premium saute **toute** l'étape stamina : ni bonus, ni consommation, économiseur 4003 compris.
- Options : `GameRules:SuperSaveBonusRate` (2), `SummonStaminaSaveBonusRate` (0,5), `ApplyStaminaBonusInPremiumPcBang`
  (false). Les tranches de niveau sont en dur (`ExpSavers`), valeurs du binaire 2012.
- Code : `Progression/ExpSavers` (états lus en direct), `MonsterRewardBonuses.Apply` (`superSave`, `staminaInPremiumPcBang`),
  `CreatureService.OnExperienceGained` (renvoie `bBonusSupplied`), `CombatService.AwardReward` (ajoute la ligne 3).

**Objets connus du client 7.3** (`artifacts/client73/db_item.rdb`, recoupé avec `DevConsole/item-use.73.json`) :

| état | objets que le client connaît | objets absents du client |
|---|---|---|
| 4102 | 900005, 900006, 2012234, 2012240, 2012430, 9000113 | — |
| 4110 / 4111 / 4112 / 4113 | — | 900007, 900008, 900009, 900014 |
| 9923 | 2902161, 2902162, 2902163, 9000097 | — |
| 9924 | 2902166, 2902167 | — |

Seule la tranche 4102 est donc atteignable en jeu ; les quatre autres états restent modélisés pour un `/buff`.

## La Grâce

- **Compétence 50401** (`EF_ADD_STATE_BY_USING_ITEM`, 314), apprise par carte. **Lancement apprise** : niveau demandé
  dans 1..appris, puis `NOT_ENOUGH_ITEM` (34) si le sac n'a pas `var(niveau)` Grace Slivers (objet 690304) ; les
  éclats partent quand le sort se déclenche (`StructSkill.cpp:1852-1867`, `3404-3420`). Le sac est lu avant le lancement
  (`SkillCastService.CastPaidAsync`, `IItemCostLedger`) ; une 314 bénéfique se pose sur le lanceur, une nuisible (la
  puce lunaire 6010) sur sa cible. Recharge 18 000 s armée comme pour toute compétence apprise.
- **État 314101**, effet 201 `EF_AMP_AND_INC_ITEM_CHANCE` (`CalculateStat.cpp:2803-2809`, `3107-3110`) :
  - chance d'objet `+(v0 + v1 × niveau) × 100` = **+50** (`StateCatalog`, stat `ItemChance`) ;
  - `m_fEXPMod += v2 + v3 × niveau` = **+50 %** d'EXP et de JP, ligne type 5 (`InGameBonus`, `getInGameBonus`) ;
  - `m_fActiveSummonExpAmp += v4 + v5 × niveau` = **+25 %** pour la créature active (`distributeExpToSummons`,
    arrondi au hasard).
- **Chance d'objet au butin** (écart général corrigé) : `checkDrop` multiplie chaque emplacement par
  `1 + ItemChance × 0,01` du tueur (`StructMonster.cpp:1794`, `:1820`). Elle n'était appliquée nulle part : la chance
  (`Luck / 5`) ne changeait pas le butin. `GroundItemService.ItemChanceFactor`, passé par `CombatService`.

## Écarts et NON ÉTABLI

- Le second contrôle des éclats au déclenchement (l'officiel échoue si le sac n'en a plus) est approché : le dépôt
  retire ce qu'il trouve et journalise un manque.
- Le PC bang de butin (`fPCBangDropRateBonus`) n'est pas modélisé.
- Les objets 900005… posent leur état par l'effet `AddState` (6) déjà servi ; leur `opt_type` 80 n'est pas interprété.
- **NON ÉTABLI** : la règle « premium sans stamina » et l'ordre exact des lignes viennent de la source 2015 ; le binaire
  2012 en a les symboles et les constantes mais son code n'a pas été désassemblé. L'affichage réel des lignes 3 et 4 dans
  le client 7.3 n'est pas encore observé.

## Tests

`GraceTests` (état 201, bonus en jeu, lignes de bonus, trame 1004, facteur de chance), `ItemSkillTests` (Grâce
apprise : refus sans éclats, refus non apprise, état sur le lanceur et éclats dépensés). `ExpSaverBonusTests` (tranches de la potion, ligne 4 et
ordre des lignes, PC bang premium avec et sans la règle, potion en PC bang premium, cracker, lecture des états vivants),
`SummonProgressionTests` (bonus du cracker avec et sans pénalité, créature rangée). **À vérifier en jeu** : `GameRules:DefaultPcBangMode` à 1 puis 2 (lu en direct)
(lignes 0 ou 2, et plus de ligne 1 en premium), `/item 900005` puis un monstre (ligne « Growth Potion Effect 200% »),
`/item 2902161` avec une créature sortie (ligne 240). **À vérifier en jeu** :
reliure d'une carte Grâce, lancement avec des éclats, icône 314101, EXP doublée de moitié et affichage du bonus.
