# Entretien de la base de données

## Sauvegarde périodique des personnages (2026-12-15)

Le serveur officiel enregistre chaque personnage en jeu toutes les 30 000 ticks, 5 minutes
(`StructPlayer::onProcess`, `StructPlayer.cpp:3984` : `if( m_nLastSaveTime + 30000 < t ) Save();`). Navislamia ne
sauvegardait qu'à la déconnexion, au retour au lobby et par `/save` : un arrêt brutal perdait tout depuis l'entrée en jeu.

- `PeriodicSaveService` (boucle d'une seconde, métrique `autosave`) enregistre un personnage quand
  `GameRules:AutoSaveSeconds` (300 par défaut, 0 l'éteint, lu à chaud) sont écoulées depuis sa dernière sauvegarde.
  L'horloge d'un personnage part quand la boucle le voit pour la première fois (`ConnectionInfo.LastSaveTick`, remise à 0
  par `ClearCharacterSession`) : les sauvegardes s'étalent sur l'intervalle comme celles de l'officiel, qui partent de la
  connexion.
- Ce qui est écrit : les états (`SaveBuffsAsync`) et la progression (`SaveProgressAsync` : niveaux, EXP/JP, or, chaos,
  position, PK, PvP, stamina, HuntaHolic), puis le temps de silence. C'est la partie de `SaveProgressSafelyAsync` qui ne
  dépend pas de la sortie (zones d'événement, usure éthérée et quêtes s'écrivent déjà quand elles changent).
- **Une à la fois, jamais après la sortie** : `GameClient.SavePeriodicallyAsync` ne démarre pas pendant la sortie, et la
  sauvegarde de sortie attend celle en cours (verrou `_saveLock`) : un instantané plus ancien n'arrive jamais en dernier.
- Mesuré : 3 bots, intervalle de 5 s, `Characters.ModifiedOn` avance toutes les 6 s pendant la partie.

## Ménage des lignes supprimées (2026-12-15)

Telecaster ne supprime rien : `SoftDeletionContext` remplit `DeletedOn` et les filtres de requête cachent la ligne.
Groupes dissous, objets détruits, compétences retirées, personnages supprimés s'accumulaient (les 324 groupes du test de
charge, par exemple).

- `DeletedRowPurge` (`Game/DataAccess/Maintenance`) les supprime pour de bon **au démarrage**, après les migrations et
  avant la relecture des groupes et des guildes, quand `DeletedOn` est plus vieux que `Maintenance:PurgeDeletedAfterDays`
  (30 jours par défaut, 0 = tout, négatif = jamais). Un mois laisse le temps de restaurer un personnage à la main.
- Les requêtes viennent du modèle EF : une nouvelle table supprimable est couverte sans rien changer. Une ligne ne part
  que si la base peut la supprimer sans toucher une ligne vivante : une clé qui cascade emporte ce que la ligne possède
  (les objets d'un personnage supprimé), toute autre clé (`Guilds.LeaderId`, `Characters.PartyId`…) garde la ligne tant
  qu'on la vise. Les passes se répètent tant qu'elles retirent quelque chose ; une requête en échec est journalisée et
  n'empêche pas les autres.
- **Gardées** : `CharacterQuests` et `CharacterQuestCompletions` (l'historique sert aux délais de répétition et aux
  titres), et le groupe d'id le plus haut (`PartyStore` lit le prochain id dans la table).
- Premier passage sur la base locale, retenue 0 (après sauvegarde) : 323 groupes, 47 objets (33 directement, 14 avec
  leurs personnages), 28 compétences, 5 ventes et 4 personnages de test de juillet.
- PostgreSQL récupère la place par son autovacuum ; rien à faire de plus.
