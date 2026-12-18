# Inventaire des systèmes du client 7.3 (2026-10-04)

Objectif : savoir ce qui manque encore pour un émulateur 7.3 complet, à partir de ce que le client sait faire.
Rien n'est déduit de la seule absence d'un nom de paquet : la table id → nom du client est partielle.

## Méthode

Trois sources ont été croisées.

1. **Aiguillage entrant de `SFrame.exe`** (`tools/client73_packets.py`). L'entrée est en `0x67DF59` et l'aiguillage est
   un arbre `cmp`/`jg` avec des tables de saut MSVC aux feuilles. Chaque id de 1 à 11 000 y est routé par simulation :
   - `0x67EF21` est le cas « paquet non traité » ;
   - `0x67EF39` est le cas vide (traité, sans effet).

   Résultat : **131 ids traités** par le client, dont 4 sans effet (53, 55, 58, 504).
2. **Journaux du serveur** (`DevConsole/logs`). Tous les « Undefined packet ID » vus en jeu sont désormais déclarés.
3. **Serveur officiel** : `GameMessage.h` pour les ids, et la table des commandes de chat (`GameMessage.cpp:5500-5580`).
   Le groupe, les guildes et les amis y passent par des commandes `/…`, sans opcode.

## Paquets que le client traite et que le serveur n'émet jamais

| id | paquet | rôle chez l'officiel | priorité |
|---|---|---|---|
| 406 | `TS_SC_STATE_RESULT` | dégâts et soins périodiques d'un état (poison, régénération) affichés au tick, `StructCreature.cpp:872` | **livré le 2026-10-05** (`socle-etats-periodiques-energie.md`) |
| 515 | `TS_SC_ENERGY` | compte d'énergie diffusé (`StructPlayer::onEnergyChange`) | **livré le 2026-10-05** |
| 901 | `TS_SC_CHANGE_LOCATION` | réponse à `TM_CS_CHANGE_LOCATION` (900) : lieu précédent et lieu courant | **livré le 2026-10-04** avec la météo (`901-change-location.md`) |
| 102 | `TS_SC_CANT_ATTACK` | attaque impossible | **livré le 2026-10-05** |
| 30 | `TS_SC_CHANGE_NAME` | changement de nom (personnage, familier) | avec `/change_name` |
| 322 | `TS_SC_SHOW_SUMMON_NAME_CHANGE` | fenêtre de renommage d'une invocation | **livré le 2026-10-05** (`322-show-summon-name-change.md`) |
| 451 | `TS_SC_SKILL_LEVEL_LIST` | niveaux de compétences (réponse officielle à **452** ; 450 commenté) | **livré le 2026-10-05** (`451-skill-level-list.md`) |
| 512 / 514 | `TS_SC_TARGET` / `TS_SC_SP` | cible du joueur destinataire ; SP des invocations | **livré le 2026-10-05** (`512-target.md`, `514-sp.md`) |
| 3003 / 3004 | `TS_SC_SHOW_WINDOW` / `TS_SC_GENERAL_MESSAGE_BOX` | fenêtre ou boîte ouverte par un script | **livré le 2026-10-05** (`3003-show-window.md`, `3004-general-message-box.md`) |
| 650-652, 660 | fenêtres de guilde, icône de guilde | **lot de Codex** (emblème) | — |
| 9000 / 9001 | `TS_SC_OPEN_URL` / `TS_SC_URL_LIST` | ouverture d'URL (boutique web) | hors périmètre |
| 9002-9011 | numéro de sécurité | création, changement, effacement (le client envoie aussi 9006-9012) | **vérification livrée, fusionnée le 2026-12-15** (`socle-numero-securite.md`) ; gestion 9006-9012 refusée, code posé par l'outil local de l'AuthServer |
| 10001 | `TS_SC_OPEN_ITEM_SHOP` | ouverture de la boutique | **livré le 2026-10-11** (`10000-open-item-shop.md`, *Boutique livrée*) |
| 10002 | `TS_SC_OPEN_PAID_STORAGE` | sens non établi | non émis |
| 6003/6005/6007 | résultats de la ferme | dépôt, reprise et soin | **livrés le 2026-10-07** (`6002-foster-creature.md`, `6004-retrieve-creature.md`, `6006-nurse-creature.md`) |
| 103, 506 | sans nom (`TM_SC_HAVOC` pour 506) | non établi | — |
| 1004 | `TM_SC_BONUS_EXP_JP` | bonus d'EXP/JP affichés à la mort d'un monstre (officiel `StructMonster::onDead`, 13 o à vide, `socle-recompenses-monstres.md`) | **livré le 2026-12-15** (`1004-bonus-exp-jp.md`) |
| 10022 / 10024 / 10025 | sans nom | aiguillés par le client (`0x67edd9`, `0x67eecc`, `0x67ee9c`), absents d'`op_codes.md` | non établi |

## Systèmes absents

- **Amis et liste de blocage** : livrés le 2026-10-04 (`socle-amis.md`).
- **Énergie** (livrée le 2026-10-05, `socle-etats-periodiques-energie.md`). Quinze compétences jouables coûtent de l'énergie (`CostEnergy`, effets 301, 505 et 30001-30016), et
  d'autres en produisent (`StructSkill.cpp:6420`, `7023`). L'officiel refuse le lancement sans énergie
  (`RESULT_NOT_ENOUGH_ENERGY`). Ici, ces compétences partent gratuitement et le compteur n'existe pas.
- **Commandes de chat officielles** (livrées le 2026-10-05 : `/passist`, `/change_name` et les commandes MJ ci-dessous) :
  - `/passist` (assistance de groupe) et `/change_name` ;
  - côté MJ : `block_chat`, `check_auto_user`, `force_warp`, `invisible`, `kick`, `rebirth` et `lv`.
  - Les commandes de guilde `gicon`, `gupdateicon`, `gbanner`, `glist`, `change_guild_name` et
    `change_alliance_name` reviennent au lot de Codex.
- **Pas de courrier** dans ce client : aucune chaîne, aucun paquet, rien chez l'officiel.

## Ce qui n'est pas un manque

- **Arènes de bataille (4700-4719)** : elles datent de l'Epic 8.1 (`socle-arenes-bataille.md`), et le client ne les
  aiguille pas.
- **Recherche de groupe (7000-7002)** et **décomposition (265/266)** : le client 7.3 ne les aiguille pas.
- **Titres (625-636)** : le client ne les aiguille pas, ce qui confirme les commandes `/titles`, `/title` et
  `/subtitle`.
- `TS_SC_SKIN_INFO` (224) est émis alors que le client ne l'aiguille pas : sans effet, mais sans danger.

## Trous connus (état au 2026-10-05)

Ce qui reste pour un émulateur 7.3 complet, une fois tous les systèmes du client couverts. Chaque ligne dit où
regarder ; une ligne traitée se barre ici et se documente dans la fiche du système.

### Paquets que le client lit et que le serveur n'envoie jamais

Tous livrés le 2026-10-05 (lot de Codex relu) : ~~322~~, ~~451~~ (réponse à 452 ; 450 est commenté chez l'officiel),
~~512~~, ~~514~~, ~~3003 / 3004~~. Restent :

- ~~**Fenêtres de confirmation ouvertes par le C++ officiel**~~ (donjon secret, instance, raid, plume de rappel,
  canal) : livrées le 2026-10-05, rappels mesurés dans `SFrame.exe` (`socle-fenetres-script.md`).
- ~~La 451 d'une carte dont le propriétaire est hors ligne (vue aux enchères) répond `NotExist`~~ : lue en base depuis
  le 2026-10-05 (`451-skill-level-list.md`).
- ~~Le menu du gestionnaire de siège envoie des libellés français écrits en dur~~ : xHHwc9Z2,
  chaînes Lua officielles ; raccourcis sans identifiant établi retirés (`socle-donjons-instances-secrets.md`). Depuis,
  officiers de guilde et gestionnaires de siège exécutent leur Lua officiel (g2ZL9GqD, `socle-dialogues-guilde-siege.md`).

### Effets déclenchés au combat (`m_vProcBy*`, `CalculateStat.cpp`)

Les passifs d'énergie 32262/32263 et les **passifs qui posent un état au combat** sont branchés
(livrés le 2026-10-05, `socle-passifs-etats-combat.md`). Compétences `10048..10062`, états
`26`, `36..39`, `3201..3211` et `3311` : coup donné/reçu, critique, esquive, blocage, blocage parfait,
meurtre et mort. **32001 correspond à l'expérience des invocations**, pas à cette famille.

Manquent :
- ~~les temps de recharge modifiés sur attaque, coup reçu ou mort (`IncSkillCoolTimeOn*`, 10063-10065)~~ ;
- ~~la maîtrise du bouclier (`IncreaseExtensionAttribute`, 10009) et l'expertise d'esquive (10011)~~ ;
- ~~les passifs des invocations (`AmplifySummonHpMpSp` 10032, `HuntingTraining` 10013)~~ : les trois livrés le
  2026-10-05 (`socle-passifs-combat-recharge-bouclier.md`), ainsi que ~~`EF_INC_SKILL_COOL_TIME_ON_SKILL_OF_ID`
  (32281)~~ (§1 de la même fiche).

`Combat/AttackProcConditions.cs` porte maintenant les conditions communes aux états et à l'énergie
(`_ATTACK_TAG`, `CheckProcByAttack`) ; les événements de mort utilisent `_KILL_TAG`.
~~La résurrection différée 3321 produite par l'état de mort 314084 reste à porter~~ : portée le 2026-10-05
(`socle-passifs-etats-combat.md`).

### Compétences et états sans effet (audit du 2026-12-18)

Les 1 132 compétences apprenables de `skill-catalog.73.json` comparées, par type d'effet, à ce que `BuffCatalog`,
`SkillPassiveCatalog` et les effets de combat traitent : **201 des 607 compétences de joueurs** (126 de classe maître, 75
des autres classes) **et 134 des 525 de créatures** n'ont aucun effet. Elles s'apprennent et coûtent leurs JP ; le sort est
ensuite refusé, ou le passif ne change rien. À porter depuis `StructSkill.cpp` et `CalculateStat.cpp`.

- **Passifs de joueurs** : amélioration d'une autre compétence (32011, 44 compétences), caractéristique tirée d'une autre
  (32301-32304, 25), paramètres 3/4 (20), résistance aux malus (32183), expert d'arme (31001), coût, incantation et
  recharge (32171, 31003), dégâts selon la cible (32202, 32032), absorption (32211), soins amplifiés (32271).
- **Sorts de joueurs** : coups multiples (30009, 30015, 30017, 30018), charges et recul (151, 152, 30004, 30008), dégâts
  mixtes (32021), vol de PV/PM (30002, 235, 237, 511, 512), chaînes (32062, 32063), malus de zone (302 offensif), états
  composés (307, 311, 313), pièges (381, 382, 384), haine (900, 901, 903), dissipation (402, 30601), soin au sol (353),
  résurrection et rappel de créature (30501, 605), explosion de cadavre (1001).
- **Créatures** : création d'objets (9001, 58), armure (10010), caractéristiques (10015), coups multiples et charges.
- **États posés sans mécanique trouvée** (`effect_type`) : 4, 8, 24, 27, 34, 35, 40, 41, 46, 64, 73, 74, 83, 86, 87, 88, 92,
  93, 110, 111, 112, 115, 203, 3021, 3031, 3062, 3071, 3111. L'icône et la durée fonctionnent.

### Petits manques

- ~~`TS_SC_CANT_ATTACK` (102) n'est pas envoyé pour `NOT_ENOUGH_BULLET` (flèches) ni `ACCESS_DENIED` (`IsAttackable`)~~ :
  les deux depuis le 2026-10-05 (`102-cant-attack.md` §9-10).
- ~~Après `/change_name`, les guildes, alliances et enchères gardent l'ancien nom jusqu'à la reconnexion~~ : uscT2HaQ, noms persistés et registres rafraîchis (`socle-guildes-alliances-sieges.md`).
- ~~Le filtre de ramassage du familier (355) est lu et gardé, jamais appliqué.~~ Appliqué depuis le 2026-10-05
  (`socle-familier-pet.md` §19).
- ~~Les objets au sol ne s'ouvrent jamais aux autres joueurs~~ : ordre de ramassage officiel depuis le 2026-10-05
  (`socle-partage-objets-sol.md`). Restent la portée (officiel 20 + demi-taille, ici 300) et les emplacements 1-2
  (parties contributrices).
- ~~Les invocations n'ont pas de durée : 302 et 306 n'ont pas d'appelant~~ : double invocation et cartes qui
  quittent le sac, 2026-10-05 (`socle-duree-invocations.md`).
- ~~Une carte formée ou dont la créature est dehors peut encore être échangée, vendue ou rangée~~ : `IsErasable`
  porté le 2026-10-05 (`socle-duree-invocations.md` §6) ; l'équipement d'une créature cédée revient au sac de
  l'ancien maître à sa connexion, comme l'officiel.
- ~~Les groupes vivent en mémoire et disparaissent au redémarrage du serveur~~ : persistés depuis le 2026-10-05
  (`socle-groupe.md` §6) ; ~~les équipes d'attaque ne le sont pas encore~~ : types 1/2 et guilde restaurés (`socle-equipes-attaque-persistance.md`).
- ~~`EventAreaInfo` n'a que ses polygones pour les zones hors `EventAreaResources`~~ : 167 zones actives ; les polygones sans ligne (1000, 9000, 9001, 120101-120113) restent sans effet (`socle-zones-evenement-lua.md`, relecture du 2026-10-05).
- ~~`/passist` envoie aussi `TS_SC_TARGET` (512), que l'officiel n'envoie jamais~~ : retiré le 2026-10-07, seule la
  ligne ASSIST part (`512-target.md`).
- ~~`docs/gm-commands.md` (français) dépassé~~ : supprimé le 2026-10-05, la seule liste est `docs/gm-commands.en.md`.

### Relecture du 2026-12-15

Point d'avancement croisé avec les notes de patch officielles 7.1, 7.2 et 7.3 (archives Webzen) et l'outil
`tools/client73_packets.py` relancé sur `Epic_7_3/SFrame.exe` (131 ids aiguillés, 18 non déclarés). Trous qui ne
figuraient nulle part :

- ~~**Match à mort (Deathmatch)** : aucun service~~ : livré le 2026-12-18, `socle-match-a-mort.md` (le client 7.3 y
  donne accès par `deathmatchrankedenter`/`deathmatchfreedenter`) ; pas encore vu en jeu.
- **`TM_SC_BONUS_EXP_JP` (1004)** : voir le tableau ci-dessus.
- **Quêtes 701 de niveau 148 sans script** : 3601, 3603, 3606 et 3608 ne sont citées par aucun script embarqué
  (`Game/Scripting/Scripts/*.json`), alors que les 26 autres quêtes de l'épreuve des maîtres le sont
  (`master_region_level_*`, `quest_prop_warp_master*`).
- **« Gaia's Grace »** : nouveauté 7.3 citée par les sites de fans, pas par les notes officielles ; rien ne permet encore
  de dire ce que c'est ni si le dépôt la couvre.

### Données après le filtre 7.3 (`filtre-ressources-73.md`)

- ~~Les instances 50000, 60000 et 70000 n'ont plus aucun monstre (tous inconnus du client 7.3) ; 40000, 41001, 42001
  et 43001 en ont perdu une partie. Savoir si ces instances existent seulement en 7.3.~~ Elles n'existent pas en 7.3
  (absentes des tables Epic 7, libellés absents du client) : retirées le 2026-10-07 (`socle-donjons-instances-secrets.md`).
- ~~134 lignes hors du jeu 7.3 gardées par littéral, à revoir une à une~~ : RlwjZDsY, audit individuel, 99 supprimées et 35 références typées conservées (`audit-litteraux-73.md`).
- ~~`StringResources` (102 256 lignes) non filtrée~~ : RlwjZDsY, codes bornés à `db_string.rdb` ; les 102256 actuels sont déjà connus.
- ~~Un nouvel `import_epic7.py` réinsère les lignes Epic 7 hors client sans rejouer le filtre~~ : lbQQRm8S, filtrage final obligatoire ; `--plan` vérifié en lecture seule.

### Décisions de Killian (2026-10-06)

- ~~Numéro de sécurité (9002-9011) : stockage et vérification du code, transport vers l’authentification~~ : livré (branche `codex/securite-boutique-instances`, fusionnée le 2026-12-15, `socle-numero-securite.md`) ; gestion legacy non réactivée, provisionnement local masqué.
- ~~Boutique payante et coffre commercial (10001 et suivants, 9000/9001) : à faire.~~ Livré le 2026-10-11 : `/cshop`
  → 10001, page web servie par le serveur, points par compte (`/addcash`), achats dans le coffre ; 9000/9001 ne sont
  pas nécessaires (le client bâtit l'URL lui-même).
- Ferme de créatures (6000-6008) : **à porter** depuis le serveur officiel (cartes Trello `xyPQkALO`, 6002, 6004,
  6006 ; source dans `reference/official2015/` sur le VPS).
- ~~Instances 50000, 60000 et 70000 (voir ci-dessus) : à vérifier.~~ Vérifié : contenu 9.4, retiré.
- ~~Anti-triche 54, 57 et 59 : à prendre en charge si une utilité est trouvée.~~ Décision du 2026-12-15 : ignorés volontairement (`socle-anti-triche.md`).

### Avant d'ouvrir à de vrais joueurs

- **Anti-triche** : ~~le serveur croit les positions du client sans contrôle de vitesse ni d'obstacles~~ : porté le
  2026-10-05 (`socle-anti-triche-deplacement.md`) ; les paquets 54, 57 et 59 restent lus et ignorés.
- **Exploitation** : ~~PostgreSQL démarre à la main, aucune sauvegarde automatique des bases~~ : CkEncmJM, scripts de démarrage Automatic et sauvegarde quotidienne avec rotation livrés (`exploitation-postgresql.md`) et installés le 2026-10-05 (service Automatic, tâche quotidienne à 02:30). ~~Aucun test de charge à plusieurs dizaines de joueurs~~ : `tools/LoadTest` (`test-de-charge.md`), premier rapport à 50 et 100 clients.
- **Validation en jeu** : la plupart des systèmes à plusieurs joueurs (échange, étals, enchères, groupe, guildes,
  sièges, duel, PvP, buffs de groupe) et les contenus (artisanat, quêtes, HuntaHolic, donjons) ne sont validés que
  par les tests automatiques.
