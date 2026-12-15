# 40000 — TS_AG_SECURITY_NO_CHECK

Trame **76 octets** : en-tête 7 octets (longueur uint32, id uint16,
checksum somme des six premiers octets modulo 256), puis :

| Offset | Taille | Champ |
|---|---|---|
| 7 | 61 | compte ASCII terminé par zéro
| 68 | 4 | int32 mode
| 72 | 4 | int32 result (0 faux, 1 vrai) |

Structure officielle : `Game/Message/GameMessage.h:4112-4119` ; appelants : `GameMessage.cpp:11499-11545`.
Le client 7.3 confirme 9004 par sa table id→nom à `SFrame.exe:VR 0x678f5a`.
40001 circule jeu → auth, 40000 auth → jeu ; ils ne sont pas reçus par GameClient.
Lecteurs exacts et tests d'offsets : `AuthSecurityPackets`, `SecurityNoFlowTests`.
Pour la logique, les options, les écarts et **NON ÉTABLI** :
[socle-numero-securite.md](socle-numero-securite.md).
