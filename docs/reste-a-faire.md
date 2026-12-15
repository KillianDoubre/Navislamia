# Reste à faire — état au 15 décembre 2026

Liste de ce qui n'est pas fini sur `master`, par priorité. Le détail de chaque point est dans la fiche citée
(`docs/packet-specs/`), dans `inventaire-client-73.md` (*Trous connus*) ou dans `CLAUDE.md` (*Current limitations*).
Les bugs constatés en jeu et les décisions de Killian vivent dans `Bug Noté.md` à la racine.

**Validation** : 4 222 tests ordinaires réussis (2 ignorés sans `NAVISLAMIA_TEST_POSTGRES`, réussis eux aussi sur
PostgreSQL 18 avec la variable), compilation Release sans erreur, après la fusion du numéro de sécurité.
**Couverture du protocole** : le client 7.3 aiguille 131 ids ; 18 ne sont pas déclarés côté serveur (voir §4).

## 0. Livré depuis le 4 octobre

- Numéro de sécurité 9004/9005, vérifié par l'AuthServer (40001/40000), fusionné le 2026-12-15, **désactivé par
  défaut** (`socle-numero-securite.md`).
- Ferme de créatures complète : 6000-6008, coût en tickets, dépôt, reprise, soin et cadeau, marché (`socle-ferme-creatures-officielle.md`).
- Boutique d'objets `/cshop` et coffre `/cstorage` (`10000-open-item-shop.md`).
- Changement de race, remise à zéro de la classe maître et compétences de talent (`socle-changement-metier.md` §8).
- Contrôle officiel des déplacements, marqueurs de quête, PNJ et props d'événement filtrés par période, spawns
  remis à l'échelle officielle, épouvantails d'entraînement, objets à sort incantés pour de vrai, monture par
  objet, ramassage officiel, persistance des groupes et équipes d'attaque, test de charge à 100 clients.

## 1. À vérifier en jeu (livré, jamais essayé avec le client)

C'est le plus gros chantier : presque tout ce qui suit n'est validé que par les tests automatiques.
La liste courte et à jour des essais à faire est dans `Bug Noté.md`, *À vérifier en jeu*.

- **Multijoueur, à deux clients au moins** : échange (280), étals (700-710), enchères et coffre, groupe et partage
  du butin, guildes, alliances, emblèmes et classement, sièges et raids, duel, PvP et immoralité, buffs et soins de
  groupe, diffusion des combats, des compagnons et des états.
- **Contenus** : quêtes (offre, objectifs, remise, faveur), épreuve des maîtres (26 quêtes Lua de niveau 148 et la
  classe maître au PNJ 11555), Vulcanus, donjons secrets et portails, HuntaHolic, artisanat (tous les types du
  `MixManager` officiel, cartes de compétence), zones d'événement Lua (zone 10101 avec la quête 3217).
- **Créatures** : apprivoisement, formation (Creature Control 3, cartes 170 + 173), marche et attaque de la
  créature, expérience, évolution, équipement, `/ride`, compétences actives et `/hold`, ferme chez Sonya (PNJ 11467).
- **Combat et progression** : combat réel des deux côtés, mécaniques (double attaque, arc, renvoi, bouclier de
  mana), résistances élémentaires, compétences de zone et multi-coups, haine, perte d'expérience, mort et
  résurrection, changement de métier, exigences d'équipement, équipement de rechange (223).
- **Divers** : titres (siège, PK, PC bang), classement des dons 5000/5001, usure éthérée, chute 9001, monture par
  objet, `/battle` et `/normal`, portraits des créatures, boutique, numéro de sécurité une fois activé.
- **Migrations jamais passées sur la vraie base** : celles de Telecaster, l'Arcadia `BackfillItemWearRestrictions`
  et la nouvelle migration auth `Version0001_SecurityNo` (l'AuthServer appelle désormais `Migrate()` au lieu de
  `EnsureCreated()` ; testée sur une base neuve et sur l'ancien schéma). Sauvegarder les trois bases avant le
  prochain démarrage (`tools/Backup-PostgreSql.ps1`).

## 2. Systèmes encore absents

- **Match à mort (Deathmatch)** : 160 lieux de type 11 dans `WorldLocations` (120500-120604), résurrection
  `RT_Deathmatch` (513 type 4) et compteurs de la 4253 prévus par le protocole, aucun service. À confirmer d'abord :
  le client 7.3 donne-t-il accès à ce mode ? (`inventaire-client-73.md`, relecture du 2026-12-15)
- **`TM_SC_BONUS_EXP_JP` (1004)** : le client l'affiche, l'officiel l'envoie à la mort d'un monstre ; ici les
  bonus PC bang et premium sont appliqués mais jamais affichés (`socle-recompenses-monstres.md`).
- **Rôles MOD / MJ / ADMIN** : un seul seuil (`Permission >= 100`) pour toutes les commandes privilégiées.
- **Gestion du numéro de sécurité par le joueur (9006-9012)** : refusée (`NotActable`), le code se pose avec l'outil
  de l'AuthServer. L'officiel 2012 n'a pas ces handlers ; à rouvrir seulement si une source les établit.
- **Titres** : restent l'objet obtenu (2001), la ceinture de cartes (3801) et l'amélioration des cartes de créature
  (3201/3202, à revoir : les mélanges 104/105 sont livrés depuis).

## 3. Contenu et données

Plan détaillé, instruit avec les tables du client : `docs/plan-contenu-73.md` (2026-12-15). **Ses six lots sont faits**
(Grâce de Gaïa et 1004, Cubric retiré, courbes du client et niveau 180, `raid_respawn` retirés, profils d'IA vérifiés
inertes comme chez l'officiel, audit des marqueurs) ; restent les vérifications en jeu listées dans chaque lot.

- **Épreuve des maîtres** : les quêtes 701 de niveau 148 3601, 3603, 3606 et 3608 ne sont citées par aucun script
  embarqué, contrairement aux 26 autres.
- **Monstres** : `raid_respawn` du Lua posés dans le monde ouvert, ce que l'officiel ne fait jamais (filtre à
  ajouter à l'import des spawns, `docs/world-spawning.md`) ; 19 des 148 profils Lua reconstruits n'ont aucune
  compétence configurée.
- **Courbe d'expérience** : `LevelResources` vient de la 9.4 et peut différer de la table du client 7.3.
- **Icônes d'états** : le lien état → icône du client n'est pas établi ; un état 9.4 s'applique mais reste
  invisible (41102536 observé).
- **Cubric (30000)** : instance et monstres présents dans les tables Epic 7 et dans le client, scénarios
  `cubric_*` non portés (postérieurs au client 7.3, Epic 7.4 selon les sources en ligne). Savoir si un joueur 7.3
  peut y entrer reste à vérifier (`socle-donjons-instances-secrets.md`).
- **« Gaia's Grace »** : nouveauté 7.3 citée par les sites de fans, pas par les notes officielles ; non identifiée.
- **Faveur** : aucun paquet connu ne l'affiche côté client.

## 4. Protocole : ids aiguillés par le client et non déclarés

`tools/client73_packets.py` sur `Epic_7_3/SFrame.exe` (2026-12-15) :

| ids | état |
|---|---|
| 53, 55, 58, 504 | cas vides du client, rien à envoyer |
| 1004 | à faire (§2) |
| 2004 | liste des personnages, envoyée par le chemin du lobby |
| 9000, 9001 | inutiles : le client bâtit l'URL de la boutique lui-même |
| 9002, 9004, 9009, 9011 | numéro de sécurité : 9004 émis depuis la fusion ; 9002/9009/9011 (gestion) non émis |
| 103, 506, 10002, 10022, 10024, 10025 | rôle non établi |

## 5. Décisions prises le 2026-12-15

- **Résistances élémentaires** : division entière officielle (`GetElementalResist / 300` sur un `int`), bug connu de
  l'officiel reproduit, son commentaire gardé dans `CombatFormulas.ResistedDamage` (`socle-resistances-elementaires.md`).
- **Échange d'équipement (223)** : comportement officiel, un objet de rechange refusé reste dans le sac et le reste de
  l'échange a lieu (`223-swap-equip.md` §12).
- **Objets perdus à la mort** : seulement sur un serveur PK ; ailleurs, non implémenté par décision (commentaire dans
  `DeathDropService`, `socle-mort-joueur.md`).
- **Anti-triche 54, 57, 59** : ignorés volontairement, commentaire à chaque bras de `GameClient` (`socle-anti-triche.md`).

Restent ouverts :

- **Codage de `JobResources.JobDepth`** (index ou bit) : `JobDepths` lit les deux, à confirmer par une requête.
- **Tri d'inventaire** : l'ordre est un choix du dépôt, le comparateur officiel est irrécupérable.
- **Numéro de sécurité** : l'activer ou non (désactivé par défaut).

## 5 bis. Performances (tests de charge du 2026-12-15, `test-de-charge.md`)

- **Envois réseau** : à 500 joueurs en foule, ≈ 60 % du CPU du serveur est dans la pile réseau du noyau, sous
  `Connection.cs:376` (un `WSASend` par lot et par connexion). Piste : regrouper davantage les envois par connexion
  (fenêtre de coalescence de quelques millisecondes, envoi vectorisé), à mesurer avec `heavy --etw`. Un regroupement
  sans délai (`Task.Yield`) a été essayé et retiré : aucun gain. Le coût mesuré est en partie celui de la boucle locale
  (le noyau traite la réception des bots au compte du serveur).
- ~~**Titres à chaque meurtre**~~ : fait le 2026-12-15 (signature de session, `test-de-charge.md`, v2) : −11 % de CPU
  en combat à 500.
- Points 1-3 du premier passage (diffusion des marches, verrou de l'index, alertes de refus) : faits, sans gain
  mesurable côté client.

## 6. Écarts connus, petits

- Entrepôt : un dépôt ne rejoint jamais une pile existante ; messages système `@575`/`@576` de l'officiel non envoyés.
- Quête refusée au plafond d'or : la 605 répond `TooMuchMoney`, code non relu chez l'officiel.
- `GetFirstAttackRange` (portée du ralliement de groupe) supposée égale à la portée de vue.
- Numéro de sécurité : opération en attente limitée à une minute (choix local) ; une réponse d'auth qui n'arrive
  jamais bloque le compte jusqu'au redémarrage du serveur de jeu (`socle-numero-securite.md`).
- Le déplacement applique encore `ClientClockOffset` à la main au lieu de se fier à la synchronisation d'horloge.

## 7. Avant d'ouvrir à de vrais joueurs

- La campagne de tests en jeu du §1.
- Un test de charge au-delà de 100 clients, avec compétences, groupes et plusieurs zones, sur une machine dédiée
  (`test-de-charge.md`).
- Activer le numéro de sécurité après avoir posé les codes des comptes concernés.
- ~~Ménage : une soixantaine de branches locales et distantes déjà fusionnées~~ : fait le 2026-12-15 (59 branches
  locales et 96 distantes supprimées, toutes fusionnées dans `master`). Restent six worktrees, voir `git worktree list`.
