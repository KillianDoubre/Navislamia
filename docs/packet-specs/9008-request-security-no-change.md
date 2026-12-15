# 9008 — TM_CS_REQUEST_SECURITY_NO_CHANGE

**7 octets** avec en-tête 7 ; sans charge.
Identité client : table `SFrame.exe:VR 0x678ef8-0x67926a`, relevée dans
`9005-security-no.md` §3.5. Constructeur client : `SFrame.exe:VR 0x6589e0`.
Structures officielles commentées : `Game/Message/GameMessage.h:4150-4219` ;
handlers commentés : `GameMessage.cpp:5887-6007`. Les conteneurs restent des octets,
jamais des strings ; le format récent 9.x n’est pas porté.

Requête reçue, taille exacte exigée, buffer effacé et résultat NotActable ; aucune mutation.
Tests : `SecurityNoFlowTests`, offsets et tailles exactes de la famille.
**NON ÉTABLI** : transport des mutations dans le serveur 2012 et site officiel de compte.
Pour les preuves EXE/PDB, les réserves et l’écart d’administration livré :
[socle-numero-securite.md](socle-numero-securite.md).
