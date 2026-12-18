# Monstres, récompenses, quêtes Lua et titres

## Monstres

`MonsterSpawnService` envoie les états 505 immédiatement après ENTER, avec le handle du monstre
attribué au destinataire (`socle-etats-monstre-entree.md`, MR #80, dont l'implémentation a été retenue à la
fusion). Les temps sont les ticks serveur, comme pour tous les autres 505 : la première version de ce lot y
ajoutait `ClientClockOffset`, ce qu'aucun autre envoi ne fait. Les états échus sont omis ; une échéance nulle
est échue pour le tick d'expiration, il n'existe donc pas d'état de monstre permanent. Une nouvelle entrée en
vue rejoue les états encore actifs.

Les points et zones de population acceptent `Layer` et `IsDungeonRaidMonster`. Le mode raid transmet
`1` au septième argument des déclencheurs Lua, multiplie la vitesse par 1,5 et conserve cette couche
et ce mode sur les renforts. Les monstres ordinaires de raid ne donnent ni or ni objets ; les rangs
`MonsterType >= 13` les conservent. EXP, JP et chaos restent possibles.

Les 148 profils absents de la copie du script sont reconstruits avec l'accord de l'utilisateur :

- 105 profils réutilisent une branche officielle portant le même `monster_skill_link_id` ;
- 24 profils associent les déclencheurs aux compétences importées, en privilégiant les emplacements
  de probabilité nulle et en respectant la cible hostile ou personnelle ;
- 19 profils ne configurent aucune compétence. Ils sont reconnus et restent sans action : les
  ressources disponibles ne permettent pas de reconstruire une action exacte.

Il s'agit d'une reconstruction, pas d'une nouvelle copie officielle. Le générateur est
`tools/export_monster_trigger_profiles.py`. Un script Lua externe peut remplacer `trigger`.

## Récompenses

Le monde enregistre les dégâts réellement retirés aux PV, sans dégâts négatifs ou sur-dégâts. La mort
est revendiquée une seule fois. La contribution est répartie entre joueurs seuls et groupes :

- 50 % proportionnels aux dégâts ;
- 30 % pour le premier attaquant ;
- 10 % pour le groupe ayant fait le plus de dégâts ;
- 10 % pour le dernier attaquant.

Après une minute, les 30 % du premier attaquant rejoignent le groupe ayant fait le plus de dégâts.
Dans chaque groupe, le partage égal déjà choisi est conservé. Les règles de distance de 500, de
niveau, de capacité de chaos et d'immoralité continuent de s'appliquer. Le groupe ayant fait le
plus de dégâts réserve les objets et l'or au sol. Les arrondis à l'entier inférieur peuvent perdre
une unité par contribution. Le crédit de quête de chasse garde le fonctionnement précédent : le
groupe du joueur ayant terminé le monstre.

Le bonus de stamina ajoute par défaut 100 % d'EXP et de JP si la stamina couvre le coût officiel
`exp / ((int)(level*2.4 + level^1.46 + level²*0.1 + 2) * 0.00055)`.
Le niveau est borné de 1 à 300. La consommation est bornée à la stamina disponible. Un état 4003
actif donne le bonus et évite la consommation. La propriété `stamina` est envoyée et cette valeur
est sauvegardée au lobby, à la déconnexion et avec `/save`.

Options `GameRules` : `StaminaBonusRate` vaut 1 par défaut ; `DungeonRewardBonusRate` vaut 0.
Ce dernier ajoute une proportion configurable d'EXP/JP dans les 81 cellules de donjon importées
(par exemple 0,5 ajoute 50 %). Aucune proportion universelle de donjon n'est inventée : les valeurs
de base restent celles des monstres.

**Bonus PC bang** (`StructPlayer::getPCBangBonus`, livré le 2026-10-03) : le mode PC bang de la connexion — ou
`GameRules:DefaultPcBangMode`, le serveur d'authentification du dépôt n'en envoyant aucun — ajoute
`fAllyPCBangBonusRate` (0,1) ou `fPremiumPCBangBonusRate` (1,2) à l'EXP et aux JP d'un monstre, avant le bonus
d'endurance dont le coût reste celui du gain nu. `procDropChaos` ajoute le bonus de chaos (0,1) et le détaille
dans les champs bonus de la 213. Tous les taux sont des options `GameRules`.

## Les 52 quêtes 701

Les 52 quêtes de contrôle externe sont désormais éligibles aux offres PNJ, avec leurs liens,
prérequis et textes importés. Leur progression comprend six compteurs indépendants, sauvegardés
et comparés aux objectifs des colonnes `value2`, `value4`, …, `value12`.

Les scripts serveur utilisent `get_quest_progress(code)` et
`set_quest_status(code, index, valeur)`, avec un index de 1 à 6. Un quatrième argument peut nommer
le handle du joueur courant. Les quêtes non acceptées, expirées, déjà terminables, les index invalides
et un autre joueur sont refusés. Les monstres tués et les objets ordinaires ne changent pas ces
compteurs externes. La remise utilise la transaction et les récompenses du cycle de quête existant.

`IQuestService.RunScriptAsync` fournit le contexte joueur aux scripts serveur. Les actions
`set_quest_status` et `update_title_condition` d'un menu PNJ sont exécutées seulement si ce menu serveur
les a effectivement annoncées. Les déclencheurs de monstres reçoivent aussi le contexte de leur cible.
Le contexte est restauré après l'appel, même en cas d'erreur Lua. Les scénarios particuliers de donjon
et d'événement nécessitent toujours leurs propres événements et scripts ; l'ouverture des 52 offres
ne crée pas ces systèmes absents.

## Titres

Le catalogue embarque la table officielle **moins les 73 titres qu'aucun joueur 7.3 ne peut obtenir** (2026-12-16 :
185 titres, 217 types de condition, 431 conditions ; `tools/export_progression_resources.py --client-dir`, qui retire
un titre dont chaque groupe d'une phase demande une ressource absente du client 7.3 ou un titre retiré, et ajoute le nom
du client, `db_string.rdb` code `500000000 + id`, connu pour les titres 1-99 seulement).
Il respecte les groupes (ET à l'intérieur, OU entre groupes), l'ouverture, l'acquisition et les
périodes de validité. Les compteurs, titres ouverts/obtenus et titre principal sont persistants.

L'obtention fonctionne avec les morts de monstres, les quêtes acceptées/terminées, les compétences,
l'or (`valeur[0] <= or / 10000`, comme `StructTitleManager` : Millionaire demande 10000, soit 100 000 000 pièces ; Billionaire 10 milliards, le plafond d'or porté), le mode PK, l'immoralité
et la possession d'un autre titre. `update_title_condition(id, valeur)` (nom officiel, `CaptainHerlockServer.cpp:932` ;
le dépôt l'appelait `set_title_condition`)
alimente une condition définie : remplacement pour `is_set`, cumul sinon. Les événements propres aux
sièges et au PC bang restent à raccorder (invocations et artisanat : voir
`socle-titres-secondaires-evenements.md`) ; une condition inconnue ne donne aucun titre.

**Les titres sont un ajout de ce serveur** : ni le serveur officiel 2012 ni le client 7.3 n'en ont (ils arrivent avec
Epic 8), donc le chat est leur seule fenêtre. `/titles` liste les titres obtenus avec leur nom, leurs effets et ceux qui
sont portés ; `/titles progress` les titres ouverts et leurs compteurs (le groupe le plus avancé) ; `/titles <id>` un
titre en détail. `/title <id>` choisit un titre obtenu et disponible ; `/title 0` le retire. Une acquisition est
annoncée sur la ligne système (`0x1E`, nom et id) et **n'est jamais portée d'office**, comme `onTitleAchieved`. Les
ADMIN donnent et retirent un titre (`/granttitle`, `/revoketitle`) ; un titre retiré dont les conditions tiennent
toujours revient à l'évaluation suivante.

**Crochets officiels** (2026-12-18) :

- **9002001, niveau maximum atteint** (`on_login.lua:171`, `on_player_level_up.lua:380`) : le compteur prend le plus
  grand de sa valeur gardée et du niveau courant, à l'entrée en jeu et à chaque `ILevelingService.LevelChanged` ; une
  mort qui coûte un niveau ne le baisse pas. Ouvre les cinq Dungeon Explorer, Hero of Trainee Island, Masterful, 244 et
  245, puis la chaîne Grand Betrayer → Hero of the Labyrinth.
- **9002002, Vulcanus terminé** (`ETC_dungeon_prop.lua:1886`) : +1 à chaque joueur de l'instance au nettoyage de la
  **salle du boss** seule (groupe 20013), `VulcanusScenario.OnMonsterKilled`.
- **5101001, entrer dans Vulcanus**, ouverture de Slayer of Vulcanus : son type est commenté chez l'officiel
  (`TitleBase.h:89`, « fixé par script ») et aucun Lua connu ne le fixe ; **décision du dépôt** : posé à l'entrée dans
  l'instance (`VulcanusScenario.OnEntered`). Sans lui, Slayer of Vulcanus et ses quatre suites restaient fermés.
- **2001, objet tenu** (`UpdateTitleConditionByItemGet`, appelé par `onAdd`/`onRemove`/`onChangeCount`) : le compte
  porté (sac et objets équipés, pas l'entrepôt) lu en base à chaque évaluation. Après un changement d'inventaire
  (`IInventoryChangeFeed`), une requête sur les seuls objets surveillés ne relance l'évaluation que si leur compte a
  bougé (`ConnectionInfo.TitleHeldItems`).
- **3801, cartes d'une même créature sur la ceinture** (`UpdateTitleConditionBySummonPutOnBelt`) : lu en session
  (`BeltItemIds` et le `SummonCode` des cartes de créature ; un équipement de ceinture ne compte pour aucune créature).
  La ceinture de cartes (`Game/Services/Belt/`, `TM_CS_PUTON_CARD` 214, `TM_CS_PUTOFF_CARD` 215, `TM_SC_BELT_SLOT_INFO`
  216) remplace l'ancienne lecture « sertissage » de 214 : cartes de créature (bonus de ceinture `EF_BELT_ON_*`
  plafonnés à 30 % par stat + 1 % par carte dès deux cartes, jusqu'à 36 % à six cartes ; amélioration ≥ 1 et ≥ 2 aux
  emplacements 2 et 3) et une carte de boss (`GROUP_EQUIPMENT_ON_BELT`, effets et déclenchements au coup issus de
  `belt-equipment.json`), ce qui rend Pet Stacker déblocable en jeu.

- **9002003, lak échangés** (`ChipExchange_RP_num`, `NPC_ChipExchange.lua:1260`) : les lak d'**un seul** échange contre
  des rupees (condition « fixée », pas cumulée). Lak Trader en demande 5 000 d'un coup, après la quête 1032 ; Millionaire
  l'exige, puis Billionaire exige Millionaire.

Bilan : les 174 titres non-MJ sur 185 ont toutes leurs conditions comptées et atteignables en jeu. Restent au
staff (`/granttitle`) les 11 titres de MJ (9002004) : aucun script ni code officiel ne fixe leur condition, le client
décrit 96 à 99 comme « Event Reward » et ne nomme pas 100 à 106.

### Marchands de lak et capacité de lak (2026-12-18)

Une version précédente de cette fiche disait qu'aucun changeur n'existe en 7.3 : c'était faux. Huit PNJ de la table
Epic 7, tous connus du client 7.3, portent `NPC_ChipExchange_contact` (1015, 2015, 4015, 6015, 7015, 7039, 11130) ou
`NPC_ChipExchange_beginner_contact` (3023) ; leur menu était une page figée du catalogue.

- **Lua officiel** dans le bac à sable des PNJ (`tools/export_npc_runtime.py`) : les deux contacts,
  `ChipExchange_lak_to_RP` et `ChipExchange_RP_num`. Copie d'Epic 8 Part 1 (2012, la plus ancienne disponible), qui ne
  diffère de celle de 2015 que par le plafond d'or : 10 000 000 000, celui de ce serveur. 250 rupees par lak, +125 au PNJ
  7015 avec le laissez-passer, +25 avec Millionaire (69) et +50 avec Billionaire (70) en titre principal.
- **Or et lak en une sauvegarde** sous le verrou du personnage ; un échec rend les deux. Réponse : `TS_SC_GOLD_UPDATE`
  (1001). Un script ne peut que prendre des lak, jamais en donner.
- **Écart assumé** : si la quête 1032 est prête à être rendue quand l'échange arrive, l'officiel y voit un robot
  (`set_auto_user`, état 5997 pendant 24 h, changement de monde). Un joueur dont la quête se termine menu ouvert fait le
  même geste : l'échange est refusé en entier, sans punition.
- **Lak contre Luna Chips** (`ChipExchange_Exchange_Menu`, `ChipExchange_Do_Exchange`) : `lak × 250 / 104` jetons
  (375 au PNJ 7015 avec le laissez-passer), par sacs de 1 000 (690322) puis le reste en jetons (690303). Le script
  calcule le reste en flottants (`((n / 1000) - sacs) * 1000`) : `insert_item` arrondit au millionième, sinon un jeton
  se perdait, et un reste nul ne crée rien. Le sac s'ouvre par l'effet 94 (`253-use-item.md`, *Sacs*).
- **Pierres éthérées** : `etherealExchange_calculator` verse la charge d'une pierre (1100501-1100508) dans celle du
  personnage (`Characters.EtherealStoneDurability`, propriété `ethereal_stone`), plafonnée à 100 000 000, et vend la
  pierre descendue sous 10 000 ; `Exchange_ethereal_and_accelerator_to_RP` vend les pierres vides et tous les
  catalyseurs (1100601-1100603) aux prix du Lua. Pierre, or et objets partent en une sauvegarde, ou rien ne change
  (l'officiel retire l'objet même quand l'or dépasse le plafond).
- **Plusieurs piles** : `find_item` compte toutes les piles d'un objet alors que le script ne nomme que la première.
  `delete_item` prend donc aussi dans les autres piles d'un objet empilable, que l'officiel aurait réunies en une.
- `get_item_name` rend le nom anglais et non `@id` : le menu colle la charge derrière le nom. Rendu à voir en jeu.
- **Capacité de lak** (`StructPlayer::onItemWearEffect`, `CalculateStat.cpp:5338`) : effet passif 27 d'un objet porté,
  `var1 + var2 × (niveau + 10 × amélioration)`, sauf drapeau `ITEM_FLAG_NON_CHAOS_STONE` (bit 30). Les 516 colliers connus du client ont
  `var1 = 0` et `var2 = 500` ; seul `var1` était lu, la capacité restait donc à 500 pour tous.
  Le client dit la même chose : « by 5,000, up to a maximum of 50,000 » sur une pierre de niveau 10 (chaîne 23620137).
- **Sans collier, la capacité est 0** (`onBeforeCalculateStat`, et « you can't collect any until you have a Chaos
  Necklace », chaîne 90302313) : les 500 de base venaient de `rzgame`. La quête 1030 donne le premier collier, juste
  avant la quête 1032. Les lak déjà portés au-delà de la capacité ne sont pas retirés.
- `max_chaos` (507) portait les lak courants ; il porte la capacité, à l'entrée en jeu et à chaque changement
  d'équipement.

Les options du titre porté modifient les statistiques totales, sans apparaître
dans les statistiques des objets ; elles sont recalculées à la reconnexion. Aucun paquet de gestion
des titres propre à un client plus récent n'est inventé pour le client 7.3. Titres secondaires et
événements d'invocation et d'artisanat : `socle-titres-secondaires-evenements.md`.

Migration Telecaster : `Version0013_CharacterTitles`, exécutée au prochain démarrage du serveur.
Les tests PostgreSQL utilisent exclusivement des schémas temporaires, retirés ensuite.

## Sources locales et vérifications

Sources officielles : `StructMonster.cpp::calcPartyContribute`, `StructPlayer.cpp::getStaminaBonus`,
`GameRule.cpp::GetStaminaRatio`, `CalculateStat.cpp` (raid et titres), `StructTitleManager.cpp`,
`ScriptQuest.cpp::SCRIPT_SetQuestStatus`, `ScriptPlayer.cpp::SCRIPT_UpdateTitleCondition`.
Ressources : Epic 7 pour les compétences, monstres et quêtes ; export Arcadia disponible pour les
titres et les cellules de donjon. Générateur : `tools/export_progression_resources.py`.

Tests : `MonsterProgressionTests`, `MonsterRewardIntegrationTests`, `QuestLifecycleTests`,
`TitleProgressionTests`, `GmCommandRulesTests`, `tools/tests/test_monster_trigger_profiles.py`.
Résultats du 2 octobre 2026 : 3 115 tests .NET réussis, deux tests PostgreSQL explicites réussis
(migration/persistance des titres et transaction de récompense), dix tests Python réussis ; le test
Python PostgreSQL d'équipement reste explicite et n'a pas été rejoué dans ce lot. Compilation du
serveur réussie. La base temporaire a été arrêtée après les vérifications.
Vérification client encore nécessaire : icônes à l'entrée en vue, raid, concurrence de deux groupes,
stamina, offres Lua, obtention/changement de titre et reconnexion.

## Profils sans action : vérifiés (2026-12-15)

Les 19 profils « sans compétence configurée » ont été recherchés dans les 16 copies locales de
`ETC_run_monster_skill.lua` (Epic 7 à Epic 9, toutes régions, source officielle) : aucune branche pour les 13 monstres
qui ne sont pas des pièges. Leur déclencheur `trigger` n'y fait rien ; ils restent inertes, comme chez l'officiel. Les 6
pièges anti-bot (130041…150049) ne sont pas reconstruits, par décision (`docs/plan-contenu-73.md`, lot 5).
