# Socle match à mort (Deathmatch)

Code : `Game/Services/Deathmatch/`. Tests : `Tests/Game/DeathmatchTests.cs`, `Tests/Game/PvpTests.cs` (usure).
Référence : source officielle (`GameServer/Game`), relue le 2026-12-18. Trames : `socle-instances-jeu.md`
(4250-4253), `socle-mort-respawn.md` (513 type 4).

## 1. Entrée (4250, types 1 et 2)

`onInstanceGameEnter` (`GameMessage.cpp:10515`) refuse dans cet ordre ; le sort d'entrée rejuge à son lancement et à son
départ (`DeathmatchRules.CheckEnter`).

| Situation | Code |
|---|---|
| hors du monde | `NotExist` (1) |
| déjà dans l'arène | `NotActableInDeathmatch` |
| HuntaHolic | `NotActableInHuntaholic` |
| donjon secret (lieu de type 12) | `NotActableInSecretDungeon` (78) |
| donjon d'instance (lieu de type 14, ou salle d'instance) | `NotActableInInstanceDungeon` (84) |
| siège ou raid, ou un membre de son **équipe d'attaque** y est (groupe de type 1 ou 2) | `NotActableInSiegeOrRaid` (44) |
| Abaddon (lieu 110900) | `PKLimit` (29) |
| type inconnu, puis mort, puis aucune zone pour le niveau | `InvalidArgument`, `NotActable`, `NotEnoughLevel` |

Le mode PK **ne refuse pas** : l'entrée est acceptée et le mode se coupe à l'arrivée (`PlayerLocationService` →
`IPkModeService.LeavePkField`). Écart : un mort est refusé **avant** de quitter son groupe, l'officiel après.

Au départ du sort (64816 classé, 64817 libre), la position courante est gardée : `ConnectionInfo.DeathmatchEntry` et les
drapeaux officiels `hx`/`hy` de `Characters.FlagList`. Puis, dans l'arène (`StructPlayer.cpp:6809`) :

- les états sans le bit 10 (`NOT_ERASABLE_ON_ENTER_DEATHMATCH`) partent **pour de bon**, sauf les auras
  (`StructCreature::RemoveStateByEnteringDeathmatch`, `StructCreature.cpp:1973`) ;
- PV et PM pleins, état 201085 pendant 20 s.

## 2. Sortie (4251, sort 64827)

Retour à la position d'entrée, couche 0 ; sans position connue (arène atteinte par un warp du staff), au point de
retour `rx`/`ry` (`GetPositionOnEnterInstanceGame`). Toute sortie retire les états du bit 9 et les objets du bit 25,
rend **seulement** les PV et PM d'avant (`RestoreStatesOnLeaveInstanceGame`, `StructPlayer.cpp:7264`) et efface `hx`/`hy`.

**Connexion** (`DB_Login.cpp:802`) : un personnage sauvé dans l'arène revient à `hx`/`hy`, sinon au point de retour.
Ailleurs, le placement des étapes précédentes (couche du lobby HuntaHolic, point de retour d'une position inconnue) est
gardé tel quel : la première version le relisait en base et l'écrasait. Des `hx`/`hy` périmés sont effacés.

## 3. Combat

Tout joueur est ennemi, sauf sous 201085. Une mort ne coûte ni expérience, ni butin, ni moralité ; le tueur reprend 30 %
de ses PV/PM. L'usure éthérée est au taux réduit de la compétition pour l'attaquant (coup, compétence simple, multi-coups
et zone) comme pour la cible. L'annonce `@9244` est une ligne `CHAT_NOTICE` (0x14) lue par le perdant et les joueurs qui
le voient, pas par toute l'arène.

## 4. Écarts et `NON ÉTABLI`

- ~~L'officiel retire aussi les états des invocations à l'entrée et leurs états du bit 9 à la sortie~~ : porté (`SkillCastService.RemoveStatesForDeathmatchEnter` / `RemoveStatesWithTimeFlag`).
- ~~L'entrée HuntaHolic (4250 type 0) ne refusait pas depuis le match à mort~~ : porté (`HuntaholicService.InstanceGameEnter` / `CheckLobbyEnterable` renvoient `NotActableInDeathmatch`).
- ~~Une seule couche par zone, sans débordement~~ : porté via `ChannelManager` (débordement sur 2 couches de 64 joueurs par arène).
- PV/PM d'entrée (`hhp`/`hmp`) en session seulement : la connexion remet les PV/PM au maximum.
- Rien n'a encore été vu avec le client 7.3.
