# Socle — piles d'objets (sac et entrepôt)

Livré le 2026-12-18. Un objet empilable reçu rejoint la pile que le sac (ou l'entrepôt) contient déjà. Avant, chaque
objet ramassé, acheté, échangé ou déposé prenait une ligne à lui. Aucun paquet nouveau.

## 1. Règle officielle

- `StructItem::IsJoinable` (`StructItem.h:136`) : drapeau `FLAG_JOIN` de l'objet (bit 6 d'`item_use_flag`), pas de
  créature liée (`ITEM_FLAG_SUMMON`), pas de carte de compétence liée.
- `StructInventory::FindJoinablePair` (`StructInventory.cpp:256`) : le **premier** objet de même **code**,
  **amélioration** et **niveau**, les deux étant empilables. Le port n'est pas regardé : des flèches ramassées
  rejoignent celles du carquois.
- `StructInventory::Push` (`:39`) appelle `Join` (`:18`), sinon ajoute une ligne à la fin. Le sac et l'entrepôt
  (`m_Inventory`, `m_Storage`) sont la même classe.
- Dépôt dans un entrepôt plein : accepté si l'objet rejoint une pile.

## 2. Ici

`Game/Services/ItemPiles.cs`, seule règle, lue par `FLAG_JOIN` dans `IItemUseCatalog.UseFlags` :

| Entrée | Où |
| --- | --- |
| ramassage, achat, sac ouvert, props, dons, `/item`, boutique | `CharacterService.AddItemAsync` |
| étal et échange (pile entière ou partie) | `CharacterService.MoveLines` |
| artisanat (`Created`) | `CharacterService.ApplyCraftAsync` |
| dépôt et retrait d'entrepôt | `StorageRepository.MoveAsync` |
| coffre de l'hôtel des ventes | `AuctionStore.TakeAsync` |
| récompense de quête | `QuestService` (`AddReward`) |
| `insert_item` des scripts | `NpcScriptService` |

- **La ligne rendue est la pile rejointe** : son `Amount` est le total, pas la quantité reçue. Ce qui parle de la quantité
  (710 de l'étal, « objet obtenu », titres d'artisanat, réponse de `/item`) la prend de la demande, pas de la ligne.
- La même pile peut revenir deux fois dans une opération : la 207 est envoyée sans doublon.
- Une pile entière qui en rejoint une autre perd sa ligne (`DeleteItem`) ; le donneur reçoit la 254 comme avant.
- Trames : la 207 porte la pile avec son nouveau total, le client remplace l'enregistrement par son handle. L'officiel
  envoie une 255 au même endroit ; l'effet attendu est le même.

## 3. Écarts

- **Châsses ou temps restant propres** : l'objet garde sa ligne. L'officiel ne le teste pas ; ses objets empilables n'en
  ont pas, et les réunir perdrait ces valeurs.
- **Niveau 0 = niveau 1** : `AddItemAsync` écrivait 0 avant le 2026-10-04, l'officiel part de 1.
- **Reprise des anciens sacs** : à l'entrée en jeu, `ItemPiles.Merge` réunit les piles éclatées du personnage (pile portée
  gardée en priorité, sinon la première), avant l'envoi de l'inventaire. L'entrepôt n'est pas repris : un dépôt rejoint
  la première pile.
- L'officiel réunit aussi un objet dont une propriété change (`onAfterChangeItemProperty`) et une carte de compétence
  détachée (`UnBindSkillCard`) : pas porté. Aucune carte de compétence n'est empilable dans les données Epic 7.

## 4. Vérification

`Tests/Game/ItemPileTests.cs`, et les tests d'étal, de quête, de script et de `/item`. **Pas encore vu avec le vrai client.**
