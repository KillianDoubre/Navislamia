# Numéro de sécurité — port officiel (2026-10-06)

## Comportement livré

`GameRules:UseSecurityNo`, `UseSecurityNoForStorage` et `UseSecurityNoForDeletingCharacter`
valent **false** ; `CheckStorageSecurityAlways` vaut **true**, comme
`Game/Rule/GameRule.cpp:106-109` et `GameRule.h:248-251` (serveur officiel 2015).
Le Lua `open_storage()` demande **9004 mode 1** avant toute lecture du coffre
(`Game/Script/ScriptNPC.cpp:1067-1069`). La suppression conserve le personnage sélectionné
et demande **mode 2** (`Game/Message/GameMessage.cpp:5816-5830`).
Le 9005 est transmis à l'authentification : **40001 → 40000**
(`GameMessage.cpp:5833-5849`). Un refus renvoie `TS_SC_RESULT`, résultat **18**,
associé à **9005** pour le coffre ou **2003** pour la suppression ; une réussite reprend
l'opération (`GameMessage.cpp:11499-11545`). Aucun 211 ni suppression avant cette réussite.
La réponse n'autorise qu'une opération en attente sur la même session et le même personnage.

## Secret et persistance

Migration auth `Version0001_SecurityNo` : `Accounts.SecurityNoHash` nullable `bytea`.
Elle accepte une base neuve ou la table précédemment créée par `EnsureCreated` et préserve
`PasswordHash`. Aucun changement Telecaster. Le code reste une vue d'octets, jamais une
chaîne ni un journal ; les trames reçues, la copie envoyée et le tampon réseau loué sont effacés.
La comparaison des 16 octets de digest utilise `CryptographicOperations.FixedTimeEquals`.
Référence de hachage : `AuthServer/Aurora/AuroraServer.cpp:1268-1297` (sel + code, MD5)
et `Aurora/Db/DB_Commands.cpp:140-164` (vérification).
Écart de représentation : digest binaire plutôt que texte hexadécimal, colonne distincte
plutôt que mot de passe de connexion. `SecurityNo:Salt` configure le sel de l'AuthServer ;
le défaut local **2011** reprend la référence de format rzu, pas un défaut 2015 prouvé.
Changer le sel invalide les codes existants ; ne pas journaliser cette configuration.

## Premier code : outil local

Le client possède les constructeurs 9006/9007/9008/9010/9012 ; voir les fiches individuelles.
Cependant les handlers correspondants sont absents des symboles publics des deux couples
CaptainHerlockServer EXE/PDB 2012 examinés (`branches/Binary/Server` et `branches/telnet 보안`),
alors que `onSecurityNo`, `onSecurityNoCheck` et `StructPlayer::RequestSecurityNo` existent.
Le bloc de gestion est aussi commenté dans `GameMessage.cpp:5887-6007` et
`GameMessage.h:381-387`. Cela ne prouve pas à lui seul l'absence de tout code privé optimisé.
On ne réinvente donc pas de mode d'écriture dans 40001 : les cinq requêtes de gestion
sont bornées, effacées et refusées par `NotActable`.

Provisionnement explicite, depuis la racine du dépôt :

```powershell
dotnet run --project AuthServer -c Release -- --security-no-set alice
dotnet run --project AuthServer -c Release -- --security-no-clear alice
```

La première commande demande **six chiffres avec saisie masquée**, sans argument contenant
le secret ; Échap annule. Elles utilisent les paramètres de base de l'AuthServer et quittent
sans démarrer ses listeners. Le premier code, son remplacement et sa suppression passent
par cet outil d'administration : **écart local** au site de compte officiel.
Activer les trois options GameRules après avoir provisionné les comptes concernés.

## Écarts et NON ÉTABLI

- Expiration locale de l'opération en attente : **une minute**, non attribuée à l'officiel.
- Le protocole auth n'a aucun identifiant de requête : une réponse tardive est drainée
  avant toute nouvelle vérification du même compte. Si elle n'arrive jamais, ce compte
  reste refusé jusqu'au redémarrage du serveur de jeu ; aucun acquittement inventé.
- Le site officiel de création et son API ne sont pas disponibles ; le transport des
  mutations 9006-9012 en 2012 n'est **NON ÉTABLI**, ces mutations ne sont pas réactivées.
- Le chemin de réception client des prompts de gestion n'est pas intégralement désassemblé :
  ils sont déclarés d'après la table client et les structures officielles commentées,
  sans émission dans le jeu. Aucun champ récent 9.x n'est ajouté.

## Tests et vérification en jeu

`SecurityNoFlowTests` : offsets, défauts, gestion legacy bornée, aller-retour jeu/auth,
code faux, coffre/suppression bloqués, cache contrôlé par Always, expiration, rejeu,
déconnexion et réponse tardive ; exception backend contenant un secret non journalisée.
`SecurityNoMigrationTests` : PostgreSQL temporaire neuf et ancien schéma,
préservation du mot de passe, création/vérification/effacement du code.
`ConnectionTests` vérifie sur sockets le contenu envoyé et l'effacement du buffer secret.
Killian : activer les options, tester coffre puis fermeture/réouverture avec Always vrai/faux,
suppression au lobby avec code faux/bon, retour lobby et reconnexion ; vérifier le résultat
18 et le comportement visuel d'annulation du dialogue avec le vrai client 7.3.
