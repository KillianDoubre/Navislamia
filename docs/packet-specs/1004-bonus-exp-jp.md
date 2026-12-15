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
premium, 3 stamina de créature, 4 potion de croissance, 5 bonus « en jeu » (états). Les types 3 et 4 ne sont pas
modélisés ici.

Moment : `onExpChange` envoie la 1003 puis la 1004 ; le dépôt l'envoie juste après la 1003 d'un monstre tué
(`CombatService`), avec les lignes que `MonsterRewardBonuses.Apply` a calculées (`BonusLine`). Le bonus de donjon du
dépôt (`DungeonRewardBonusRate`) n'est pas officiel et n'a pas de ligne.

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

## Tests

`GraceTests` (état 201, bonus en jeu, lignes de bonus, trame 1004, facteur de chance), `ItemSkillTests` (Grâce
apprise : refus sans éclats, refus non apprise, état sur le lanceur et éclats dépensés). **À vérifier en jeu** :
reliure d'une carte Grâce, lancement avec des éclats, icône 314101, EXP doublée de moitié et affichage du bonus.
