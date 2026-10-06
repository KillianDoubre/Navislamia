# 9004 — TM_SC_REQUEST_SECURITY_NO

Trame **11 octets** : en-tête 7 octets (longueur uint32, id uint16,
checksum somme des six premiers octets modulo 256), puis :

| Offset | Taille | Champ |
|---|---|---|
| 7 | 4 | int32 mode (1 coffre, 2 suppression) |

Structure officielle : `Game/Message/GameMessage.h:4156-4159` ; appelants : `GameMessage.cpp:5816-5830 ; ScriptNPC.cpp:1067-1069`.
Le client 7.3 confirme 9004 par sa table id→nom à `SFrame.exe:VR 0x678f5a`.
40001 circule jeu → auth, 40000 auth → jeu ; ils ne sont pas reçus par GameClient.
Lecteurs exacts et tests d'offsets : `AuthSecurityPackets`, `SecurityNoFlowTests`.
Pour la logique, les options, les écarts et **NON ÉTABLI** :
[socle-numero-securite.md](socle-numero-securite.md).
