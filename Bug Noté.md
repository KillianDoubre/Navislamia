- ~~Trouver comment load les maps plus rapidement au lancement du serveur pour DBG MapService~~ — corrigé le 2026-10-06 : 78 ms au lieu de ~30 s, démarrage en ~10 s
- ~~Filtrer les PNJ en villes, surtout les evenements ou date based ou avec des ??????? en name~~ — corrigé le 2026-10-06 (docs/packet-specs/socle-pnj-pays-periodes.md)
- ~~Parfois déplacement continu meme après mort~~ — corrigé le 2026-10-06 : un clic parti juste avant la mort recevait le silence, il reçoit maintenant un arrêt ; /die arrête aussi la marche (socle-anti-triche-deplacement.md §3.4)
- ~~Jauge MP descend d'un coup a 0 après hit, puis revient entièrement a 100%, bug visuel à corriger~~ — corrigé le 2026-10-06 : la trame d'attaque envoyait les PM des deux acteurs à 0 (socle-combat-reel.md §6)
- ~~Points de spawn décallés ? Je vois des monstres spawns dans la ville de l'ile des apprentis~~ — corrigé le 2026-10-06 : boîtes étirées de 8/7 (×48 au lieu de ×42), catalogue refait depuis les .nfs 7.3 et le Lua Epic 7 (docs/world-spawning.md)
- À faire : les monstres `raid_respawn` du Lua sont posés dans le monde ouvert comme les autres, le serveur officiel ne les pose jamais ; filtre à ajouter à l'import des spawns, comme pour les Auto Traps (docs/world-spawning.md, Not modelled)
- ~~Bug commande /battle on off dans le chat sur certains skills~~ — corrigé le 2026-10-07, à vérifier en jeu : le client envoie lui-même /battle <handle> et /normal <handle> en sortant ou rangeant son arme ; le serveur attendait /battle on|off et répondait par l'aide ou « Unknown command » (docs/gm-commands.en.md)
- ~~Bug Monture consommé dans l'inventaire mais pas monté in game~~ — corrigé le 2026-10-07, à vérifier en jeu : l'effet TOGGLE_STATE n'était pas géré, seul le délai partait ; l'objet passe maintenant en emplacement 22 et pose son état de monte (docs/packet-specs/socle-monture-objet.md)
- Pas bien défini les différents roles MOD, MJ, ADMIN etc — aujourd'hui un seul seuil (Permission >= 100) pour toutes les commandes privilégiées ; il faut la répartition des commandes les trois rôles
- ~~Attaque créature et attaque créature groupé, la créature ne se déplace plus vers la cible et n'attaque pas~~ — corrigé le 2026-10-06, à vérifier en jeu : le serveur n'envoyait jamais la 102 TOO_FAR sur laquelle le client fait marcher la créature (102-cant-attack.md §11)
- ~~La créature n'attaque toujours pas un monstre (constat du 2026-10-07)~~ — corrigé le 2026-10-07, à vérifier en jeu : la portée de la créature n'avait pas la marge officielle ×1,2 (×1,5 sur une cible qui marche), donc une créature arrêtée au bord recevait TOO_FAR sans fin ; elle n'est plus jugée pendant qu'elle marche, et le journal Debug trace chaque demande, refus et TOO_FAR (102-cant-attack.md §12)
- ~~Le bouton « Complete » d'une quête joue son son mais ne valide pas la quête~~ — corrigé le 2026-10-07, à vérifier en jeu : le client renvoie « end_quest( code, n ) » avec espaces, le serveur annonçait « end_quest(code,n) » et rejetait le clic en silence ; déclencheurs repris de l'officiel (socle-cycle-quete.md, revue du 2026-10-07)
- ~~Boite de dialogue NPC Hidden Village ne s'ouvre pas~~ — corrigé le 2026-10-06 (même fiche ; pass du village à tester avec /buff 9004)
- ~~Model 3D de map, comme les pnj, spawn tous peut importe la date, dont les models halloween et noel etc... A corriger~~ — corrigé (même correctif que la ligne des modèles d'événement)
- ~~Dialogues de pnj sont tous affichés peut importe la date, dont les evenements halloween et noel etc... A corriger~~ — corrigé le 2026-10-06 : entrées et PNJ d'événement fermés par défaut, ouverts par GameRules:Events (docs/packet-specs/socle-pnj-evenements.md)
- ~~Pas de points ? ou ! au dessus des PNJ pour les marqueurs de quetes~~ — corrigé le 2026-10-06, à vérifier en jeu (docs/packet-specs/socle-marqueurs-quete.md)
- Creature formation mal affiché au dela de 1 creature dans la formation — analysé le 2026-10-06 : les essais refusaient une carte vide ou dépassaient Creature Control (niv. 1 = 1 emplacement), comme l'officiel ; à refaire avec Creature Control 3 et les cartes 170 + 173, le journal dit maintenant pourquoi une carte est écartée (324-get-summon-setup-info.md §15)
- ~~Modèles 3D d'événement (Noël, Halloween…) posés toute l'année dans les maps~~ — corrigé le 2026-10-06 (docs/packet-specs/socle-props.md, Pays et props d'événement)
- ~~Déplacements trop restrictifs sur le controle des collisions, alors que le client fait des calculs de détours exprès. A mieux intégrer, ça rend les déplacements trop chiants.~~ — corrigé le 2026-10-06 : règle du serveur 2012 (segments contrôlés en donjon seulement, destination bloquée partout) au lieu de celle de 2015 (socle-anti-triche-deplacement.md §5)
- ~~Monstres « Auto Trap » dans la map~~ — expliqué le 2026-10-07 : pièges anti-bot officiels (raremobs id % 100 = 41/43/44/46/49, 3 907 instances ; les frapper donne 24 h de malus et marque le joueur comme bot). Désactivés dans les trois appsettings (Dev, Prod et base) par MonsterSpawns:UseAutoTrap = false (docs/world-spawning.md)
- ~~PR #84, #85, #86, #87 (ferme de créatures : coûts, dépôt 6002, reprise 6004, soin 6006)~~ — vérifiées, corrigées et fusionnées le 2026-10-07 : heures écrites en UTC, table des coûts branchée, refus officiels du dépôt, carte retirée du sac pendant la ferme, fenêtre ouverte par Sonya (PNJ 11467), cadeau du soin porté (docs/packet-specs/6002-foster-creature.md, revue en fin de fiche)

## À vérifier en jeu (livré, validé seulement par les tests automatiques)

- Monture par objet : l'objet fait monter, et le personnage avance à la vitesse de la monture (socle-monture-objet.md §5)
- Ferme de créatures chez Sonya (PNJ 11467) : ouvrir la fenêtre, déposer une créature avec un ticket (elle quitte le sac), la soigner, la reprendre (elle revient)
- /battle et /normal : plus aucune ligne dans le chat quand le personnage sort ou range son arme
- Créatures : elles marchent vers leur cible et l'attaquent (si non : relever les lignes « summon … » du journal Debug)
- Quêtes : « Complete » valide la quête et donne la récompense choisie
- Ramassage : il faut être sur l'objet (26 unités) ; un groupe qui a contribué au kill peut ramasser
- Marqueurs « ! » et « ? » au-dessus des PNJ de quête
- Formation de créatures avec Creature Control 3 et les cartes 170 + 173
- Portraits des créatures dans la fenêtre de formation (se reconnecter une fois pour que les cartes existantes reçoivent leur code)

## Ferme de créatures — restes

- ~~Le bouton marché de la fenêtre (6008) ne répond pas (réponse attendue : TM_SC_MARKET 250 « creature_farm »)~~ — corrigé le 2026-10-07, à vérifier en jeu : 250 du marché creature_farm (tickets 3 et 7 jours), achat par la 251 (socle-ferme-creatures.md, fin)
- ~~Le dépôt ne refuse pas une carte à durée limitée ni une carte à durabilité éthérée épuisée (champs absents)~~ — corrigé le 2026-10-07 : decrease_type de la ressource et card_durability de CreatureEnhance (6002-foster-creature.md, revue)

## Petits manques

- ~~Ramassage au sol : portée de 300 unités ici, contre 20 + demi-taille chez l'officiel ; emplacements 1-2 de l'ordre de ramassage (groupes contributeurs) non remplis~~ — corrigé le 2026-10-07 : portée 26 depuis la position courante, trois emplacements par contribution, boss de raid sans ordre (socle-partage-objets-sol.md)
- ~~/passist envoie en plus la trame 512 que l'officiel n'envoie jamais~~ — corrigé le 2026-10-07 : seule la ligne ASSIST part, comme l'officiel (512-target.md)
- ~~Test instable : Ground_actor_enters_for_late_observers_and_leaves_at_expiry_with_the_same_handle (AreaSkillTests)~~ — corrigé le 2026-10-07 : l'heure de départ est lue dans l'ENTER au lieu d'être recalculée ; deux tests de ramassage se placent sur la pile (30 passes sans échec)
- ~~Pas d'image des pets dans la fenetre de la formation~~ — corrigé le 2026-10-07, à vérifier en jeu : le client lit la créature d'une carte à l'offset 71 de l'objet, que le serveur envoyait à 0 ; le code est maintenant écrit sur la carte (apprivoisement, évolution, et à la connexion pour les cartes existantes) (324-get-summon-setup-info.md §16)
- ~~Créature ne gagne pas d'exp~~ — corrigé le 2026-10-11, à vérifier en jeu : un maître bien plus haut que le monstre gagnait 0 (5 % de moins par niveau d'écart), et sa créature reçoit son expérience ; l'officiel planche ce gain à 1 point. La créature niveau 1 progresse donc d'un point par monstre (5 pour le niveau 2) même derrière un maître niveau 220 ; pour la monter vite, chasser des monstres de son niveau à lui (socle-recompenses-monstres.md §16)
- ~~Reactiver les spawns des mannequins quasi invincible en ville~~ — corrigé le 2026-10-11, à vérifier en jeu : les 150 épouvantails d'entraînement (99 000 000 PV, niveaux 1 à 190) des terrains d'entraînement de Rondo, Laksy, Katan, Horizon et Secroute, posés comme l'officiel (server_init.lua) ; ils ne bougent pas et ne ripostent pas (fight_type piège) (docs/world-spawning.md, Training grounds)
- ~~Parchemin de retour (et autre?) se consomme instantanément sans lancer le skill, à corriger~~ — corrigé le 2026-10-11, à vérifier en jeu : parchemin de retour (8 s) et plumes de retour (4 s) lancent leur sort pour de vrai, puis téléportent ; une plume n'est dépensée qu'à la fin du sort et laisse une plume de retour arrière (253-use-item.md, fin)
- ~~Autres objets à sort encore appliqués sur-le-champ ou sans effet (apprivoisement, buffs à incantation, parchemins d'attaque)~~ — corrigé le 2026-10-11, à vérifier en jeu : tout objet dont le sort a une incantation, une cible ou un effet particulier lance maintenant ce sort pour de vrai, sans recharge de sort : boules de neige et glace, tomates, bombes, pétrification, désintoxication, brise-sort, 27 parchemins d'invocation de monstre, puces lunaires (payées en objets). Le parchemin d'apprivoisement 491008 n'existe pas dans le client 7.3 (253-use-item.md, fin)

## Avant d'ouvrir à de vrais joueurs

- Valider en jeu les systèmes à plusieurs joueurs (échange, étals, enchères, groupe, guildes, sièges, duel, PvP, buffs de groupe) et les contenus (artisanat, quêtes, HuntaHolic, donjons), aujourd'hui validés seulement par les tests automatiques

## Décisions (2026-10-06)

- Numéro de sécurité (9002-9011) : oui, à faire (stockage et vérification du code, transport vers le serveur d'authentification)
- ~~Boutique payante et coffre commercial (10001 et suivants) : à faire~~ — livré le 2026-10-11 : `/cshop` (bouton de boutique) ouvre la page servie par le serveur (http://127.0.0.1:4680), 52 objets « cash » payés en points de compte (`/addcash <points> [nom]` en MJ, `/cash` pour le solde), les achats arrivent dans l'« Item Box » de l'inventaire ; le retrait répond comme l'officiel. Relancer le client avec `launch-client.ps1` (il passe désormais `/cash` et `/shop.url`). Fiche 10000-open-item-shop.md, *Boutique livrée* — à vérifier en jeu
- ~~Instances 50000, 60000 et 70000 sans monstre après le filtre 7.3 : à vérifier~~ — vérifié le 2026-10-07 : 40000 à 70000 sont des instances 9.4, absentes des tables Epic 7 ; la carte de 50000 et les libellés du menu des Vanguards manquent au client. Retirées ; en 7.3 il ne reste que Vulcanus et Cubric, et les Vanguards ne proposent plus ces téléportations (socle-donjons-instances-secrets.md, fin)
- Anti-triche 54, 57 et 59 : à prendre en charge si besoin, utilité à trouver