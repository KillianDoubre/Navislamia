# 2003 — TM_CS_DELETE_CHARACTER : contrôle du numéro de sécurité

Le format existant de `TS_CS_DELETE_CHARACTER` (nom 19 octets après l’en-tête)
reste inchangé (`Game/Message/GameMessage.h:2243-2248`, structure `TS_CS_DELETE_CHARACTER`).
Avant toute suppression, vérifier l’appartenance au compte puis conserver le nom sélectionné.
Si les options de sécurité sont activées : 9004 mode 2, 9005 puis auth 40001 → 40000.
Aucun appel de suppression sans retour positif. Code faux : résultat 18 associé à **2003**.
Officiel : `Game/Message/GameMessage.cpp:5816-5830,11499-11545`.
Tests vrai/faux et absence d’appel prématuré : `SecurityNoFlowTests`.
**NON ÉTABLI** et validation client : [socle-numero-securite.md](socle-numero-securite.md).
