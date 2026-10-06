# 9011 — TM_SC_CLEAR_SECURITY_NO

**8 octets** avec en-tête 7 ; bool clearable à l’offset 7.
Identité client : table `SFrame.exe:VR 0x678ef8-0x67926a`, relevée dans
`9005-security-no.md` §3.5. Entrée de table client : `SFrame.exe:VR 0x679208`.
Structures officielles commentées : `Game/Message/GameMessage.h:4150-4219` ;
handlers commentés : `GameMessage.cpp:5887-6007`. Les conteneurs restent des octets,
jamais des strings ; le format récent 9.x n’est pas porté.

Paquet strictement descendant déclaré, non émis ; aucun bras de réception GameClient.
Tests : `SecurityNoFlowTests`, offsets et tailles exactes de la famille.
**NON ÉTABLI** : transport des mutations dans le serveur 2012 et site officiel de compte.
Pour les preuves EXE/PDB, les réserves et l’écart d’administration livré :
[socle-numero-securite.md](socle-numero-securite.md).
