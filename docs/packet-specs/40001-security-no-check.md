# 40001 — TS_GA_SECURITY_NO_CHECK

Trame **91 octets** : en-tête 7 octets (longueur uint32, id uint16,
checksum somme des six premiers octets modulo 256), puis :

| Offset | Taille | Champ |
|---|---|---|
| 7 | 61 | compte ASCII terminé par zéro
| 68 | 19 | code, 18 octets utiles maximum
| 87 | 4 | int32 mode |

Structure officielle : `Game/Message/GameMessage.h:4122-4129` ; appelants : `GameMessage.cpp:5833-5849`.
Le client 7.3 confirme 9004 par sa table id→nom à `SFrame.exe:VR 0x678f5a`.
40001 circule jeu → auth, 40000 auth → jeu ; ils ne sont pas reçus par GameClient.
Lecteurs exacts et tests d'offsets : `AuthSecurityPackets`, `SecurityNoFlowTests`.
Pour la logique, les options, les écarts et **NON ÉTABLI** :
[socle-numero-securite.md](socle-numero-securite.md).
