# Plan de migration vers .NET 10

**Fait le 2026-12-15** (branche `migration/net10`, fusionnée) : phases 1 à 6. Mesures dans
`docs/packet-specs/load-tests/2026-12-15-net8-net10.md` ; le GC serveur, mesuré, n'est **pas** retenu. Écart : la phase 5
`System.Threading.Lock` a trouvé `WorldObjectStreamer` et `WarpService.LeaveAll`, qui prenaient le verrou de visibilité
comme `object`. Reste : le SDK 10 sur le VPS des agents (`tools/provision-navislamia/README.md`).

Rédigé le 2026-12-15. Le support de .NET 8 a pris fin le 10 novembre 2026 ; .NET 10 est maintenu jusqu'en novembre 2028.
La migration se fait sur une branche à part (`migration/net10`), en phases courtes, chacune vérifiée par les tests ; la
base de données n'a rien à migrer (mêmes tables, mêmes migrations).

## 0. État relevé (2026-12-15)

| Projet | Cadre | C# | Remarque |
|---|---|---|---|
| `Game` | net8.0 | 11 | EF Core 8.0.0, Npgsql 8.0.0, MoonSharp, Serilog 3.1.1, `System.Data.SqlClient` et `System.Linq.Expressions 4.3.0` inutilisés |
| `DevConsole` | net8.0 | 11 | Hosting 7.0.1, Extensions 7/8 mélangés, Kestrel (`WebApplication.CreateSlimBuilder`), GC poste de travail |
| `AuthServer` | net8.0 | 11 | |
| `Configuration` | **net7.0** | 11 | hors support depuis mai 2024 ; `Newtonsoft.Json` référencé, jamais utilisé |
| `Tests` | net8.0 | **latest** | NUnit 3.13, FluentAssertions 6.12, FakeItEasy 8, Test.Sdk 17.6 |
| `tools/LoadTest` | net8.0 | 11 | TraceEvent, Diagnostics.NETCore.Client |
| `MigrateDatabase` | net8.0 | — | utilitaire hérité (SQL Server, AutoMapper 12.0.1) |
| `tools/Export-FieldProps` | net8.0 | — | hors solution ; `MD5CryptoServiceProvider` obsolète (SYSLIB0021 masqué) |
| `SerializationTest` | **net6.0** | — | hors solution, orphelin |

- SDK installé : **9.0.203 seulement** ; `global.json` demande 8.0.0 avec `rollForward: latestMajor`. Le SDK 10 est à installer.
- **Paquets vulnérables aujourd'hui** (`dotnet list package --vulnerable --include-transitive`) : Npgsql 8.0.0 (élevée,
  GHSA-x9vc-6hfv-hg8c), System.Text.Json 8.0.0 (élevée), Microsoft.Extensions.Caching.Memory 8.0.0 (élevée) dans tous
  les projets ; en plus pour `MigrateDatabase` : AutoMapper 12.0.1, Microsoft.Data.SqlClient 5.1.1, System.Formats.Asn1,
  Azure.Identity, JWT. **Indépendamment de la migration**, ces paquets doivent monter.
- Vérifié sans risque : aucun changement de modèle EF en attente (`HasPendingModelChanges()` faux pour Arcadia et
  Telecaster — EF 9+ refuse sinon de migrer au démarrage) ; pas de `BinaryFormatter` ; Kestrel passe déjà par
  `WebApplication` (pas `WebHostBuilder`, obsolète en 10) ; aucune colonne `date`/`time`/`json` (57 colonnes tableau) ; aucune
  utilisation de `Monitor.Wait/Pulse`.
- Hors code : `Dockerfile` (images 8.0), `.github/workflows/build.yml` (`setup-dotnet@v2`, 8.0.x), `CLAUDE.md`
  (« .NET 8 x64 toolchain »), `tools/provision-navislamia` (SDK 8.0.425 du VPS, fiches des agents),
  `docs/packet-specs/test-de-charge.md` (chemin `bin/Release/net8.0`).

## Phase 1 — Préparation

1. Installer le SDK .NET 10 (administrateur) : `winget install Microsoft.DotNet.SDK.10`. Le SDK 9 peut rester.
2. Sauvegarder les trois bases (`tools/Backup-PostgreSql.ps1 -ConfigPath …`).
3. **Mesures de référence sur .NET 8**, à refaire à l'identique en phase 4 :
   - `dotnet test` (durée) ; temps de démarrage du serveur jusqu'à « Press CTRL + C » ;
   - test de charge `heavy` 500 clients et `combat`, mêmes paramètres que les rapports du 2026-12-15
     (`docs/packet-specs/load-tests/`) : CPU ms/s, écho de marche p95, délai d'envoi p99, mémoire, pauses du GC.
4. Créer la branche `migration/net10`.

## Phase 2 — Socle de compilation

1. `global.json` : `"version": "10.0.100"`, `"rollForward": "latestFeature"`, `"allowPrerelease": false` — fige la
   chaîne au SDK 10 au lieu de « la dernière majeure installée ».
2. **`Directory.Build.props`** à la racine : `TargetFramework net10.0` pour tous les projets ; `LangVersion` gardée à
   **11** pendant la migration (le C# 14 est une étape à part, phase 5) — y compris `Tests`, qui passerait sinon tout seul
   en C# 14 avec `latest` ; `Platforms x64` là où il y est déjà. Retirer `TargetFramework`/`LangVersion` des `.csproj`.
3. **`Directory.Packages.props`** (gestion centrale des versions) : une seule version par paquet, au lieu des 7.0.x/8.0.x
   mélangés d'aujourd'hui. Les `.csproj` ne gardent que `<PackageReference Include="…" />`.
4. `Configuration` : net7.0 → net10.0 ; retirer `Newtonsoft.Json`.
5. `Game` : retirer `System.Data.SqlClient` et `System.Linq.Expressions` (inutilisés, fournis par le cadre).
6. `SerializationTest` : supprimer (hors solution, net6.0, rien ne s'en sert).

### Paquets

| Paquet | Aujourd'hui | Cible | Note |
|---|---|---|---|
| Microsoft.EntityFrameworkCore (+ Relational, Design, InMemory) | 8.0.0 | 10.0.x | voir phase 3.1 |
| Npgsql.EntityFrameworkCore.PostgreSQL | 8.0.0 | 10.0.x | corrige la faille de Npgsql 8.0.0 |
| Microsoft.Extensions.* (Hosting, Configuration, Options, Logging…) | 7.0.x / 8.0.0 | 10.0.x | `Hosting` apporte la plupart : retirer les références redondantes |
| Serilog | 3.1.1 | 4.x | |
| Serilog.Extensions.Hosting / Settings.Configuration | 8.0.0 | 9.x ou 10.x | à aligner sur Microsoft.Extensions 10 |
| Serilog.Sinks.Console / File / Async | 5.0.1 / 5.0.0 / 1.5.0 | 6.x / 7.x / 2.x | |
| Serilog.Exceptions, MoonSharp | 8.4.0, 2.0.0 | inchangés | netstandard, compatibles |
| Microsoft.NET.Test.Sdk | 17.6.0 | 17.14+ | |
| NUnit / NUnit3TestAdapter / NUnit.Analyzers | 3.13.3 / 4.2.1 / 3.6.1 | **3.14** / 5.x / 3.10 | NUnit 4 change les assertions classiques : pas dans cette migration |
| FluentAssertions | 6.12.0 | **7.x** | la v8 est sous licence commerciale : ne pas la prendre |
| FakeItEasy, coverlet.collector | 8.0.1, 6.0.0 | 8.x, 6.x récents | |
| Microsoft.Diagnostics.NETCore.Client / TraceEvent | 0.2.745401 / 3.2.8 | récents | lecture d'EventPipe d'un runtime 10 |
| `MigrateDatabase` (AutoMapper, SqlServer, Data.SqlClient) | vulnérables | **décision** | voir « Décisions » |

## Phase 3 — Corrections et comportements à vérifier

### 3.1 EF Core 9 et 10, Npgsql 10

- **Migration au démarrage** : depuis EF 9, `MigrateAsync` lève une erreur si le modèle diffère du dernier instantané, et
  prend un verrou de migration. Vérifié : aucun écart aujourd'hui. Ajouter un test qui le garde
  (`HasPendingModelChanges()` faux pour les deux contextes) ; vérifier le démarrage réel avec `EnableRetryOnFailure`, puis
  `EtherealDurabilityBackfill` qui suit la migration.
- **`ExecuteUpdateAsync`** (`DonationStore.cs:85`) : EF 10 prend désormais un lambda ordinaire et non plus une
  expression ; l'appel existant doit compiler tel quel, à vérifier.
- **Tableaux et `Contains`** : 57 colonnes tableau et des `ids.Contains(c.Id)` (`PartyStore`, dépôts) ; contrôler le SQL
  produit (`= ANY(@p)`) dans les journaux EF au niveau `Debug` et par les tests PostgreSQL (`NAVISLAMIA_TEST_POSTGRES`).
- Les migrations existantes et leurs fichiers designer ne changent pas. Une prochaine migration se génère avec
  `dotnet-ef` 10 (l'en-tête `ProductVersion` de l'instantané passera à 10.0.x, c'est attendu).

### 3.2 Exécution (.NET 9)

- **Conversions flottant → entier saturantes** sur x64 depuis .NET 9 : `(int)NaN` vaut 0 (avant `int.MinValue`), un
  dépassement vaut `int.MaxValue`/`MinValue`, `(uint)` d'un négatif vaut 0. Seuls les cas NaN ou hors bornes changent,
  mais ~75 conversions de ce genre existent (positions, régions, dégâts, vitesses). À relire en priorité celles qui
  portent une valeur **venue du client** : un flottant NaN dans une trame (`TM_CS_GET_REGION_INFO`, mouvement, sort) ne
  produit plus le même indice. Ajouter des tests NaN sur ces lecteurs.

### 3.3 Le reste

- **Audit NuGet** : le SDK 10 audite aussi les dépendances transitives par défaut ; traiter les avertissements NU190x.
- **ASP.NET Core 10** (page de la boutique) : rien d'obsolète utilisé ; vérifier la page au navigateur.
- **`dotnet watch`** (`start-server.ps1 -Watch`) : vérifier le rechargement à chaud et le redémarrage sur modification
  non applicable.
- `tools/Export-FieldProps` : `MD5CryptoServiceProvider` → `MD5.Create()`, retirer `SYSLIB0021` du `NoWarn`, passer à
  Microsoft.Data.SqlClient 6.x.

## Phase 4 — Validation

1. `dotnet build` sans erreur, nouveaux avertissements lus un par un.
2. `dotnet test` : 4 251 tests, plus les tests PostgreSQL avec `NAVISLAMIA_TEST_POSTGRES` sur une base jetable.
3. Démarrage sur la vraie base (après sauvegarde) : migrations, purge, catalogues, groupes et guildes rechargés.
4. Essai en jeu court : connexion, création, entrée en jeu, marche, combat et mort d'un monstre, butin, sort, retour au
   lobby, page de la boutique.
5. **Tests de charge comparés à la phase 1** (mêmes préréglages) : CPU, latences, mémoire, pauses du GC. Le rapport va dans
   `docs/packet-specs/load-tests/` ; une régression bloque la fusion.
6. Fusion dans `master` quand tout est vert.

## Phase 5 — Profiter de .NET 10 (après la fusion, un commit mesuré par point)

1. **C# 14 partout** (`LangVersion 14` dans `Directory.Build.props`). Changements à surveiller : `field` devient un
   mot-clé dans les accesseurs de propriété, `extension` un mot-clé contextuel, et les conversions implicites vers `Span`
   changent la résolution de certaines surcharges (un `tableau.Contains(x)` dans une expression EF passe par
   `MemoryExtensions` — EF 10 le traduit). Compiler, lire les avertissements, relancer les tests.
2. **`System.Threading.Lock`** : 49 champs de verrou typés `object` (`BuffLock`, `GoldLock`, `MonsterVisibilityLock`…),
   622 instructions `lock`. Changer le type du champ suffit pour `lock (x)` ; `GroundItemService.cs:523-534` utilise
   `Monitor.Enter/Exit` sur `GoldLock` et passera à `GoldLock.Enter()/Exit()`. Le compilateur signale (CS9216) un `Lock`
   converti en `object`. Mesurer l'attente de verrous au test de charge.
3. **Filtres de requête nommés (EF 10)** : nommer le filtre de suppression douce (`SoftDeletionContext`) et remplacer les 5
   `IgnoreQueryFilters()` par `IgnoreQueryFilters(["SoftDelete"])` : un futur filtre ne sera plus désactivé par erreur.
4. **GC serveur + DATAS** pour `DevConsole` (`<ServerGarbageCollection>true</ServerGarbageCollection>`) : aujourd'hui GC
   poste de travail. À garder seulement si le test de charge montre un gain de latence sans excès de mémoire.
5. Facultatif : génération de source `System.Text.Json` pour les catalogues (démarrage), `ExecuteUpdate` pour les
   écritures d'une seule colonne.

## Phase 6 — Infrastructure et documentation

- `Dockerfile` : `mcr.microsoft.com/dotnet/sdk:10.0` et `aspnet:10.0`.
- `.github/workflows/build.yml` : `actions/checkout@v4`, `actions/setup-dotnet@v4`, `dotnet-version: 10.0.x`.
- `CLAUDE.md` : chaîne .NET 10 x64, chemins `bin/Release/net10.0`.
- `tools/provision-navislamia` : SDK 10 sur le VPS et dans les conteneurs des agents, fiches `*.SOUL.md`, `payload.json`,
  `README.md`.
- `docs/packet-specs/test-de-charge.md` : chemin `net10.0`. Les plans historiques de `docs/superpowers` restent tels quels.

## Risques et retour arrière

- La base n'est pas touchée par le changement de cadre : revenir en arrière = ne pas fusionner la branche (ou la
  défaire). Les sauvegardes de la phase 1 couvrent un démarrage raté.
- Risque principal : un changement de traduction SQL d'EF 10 ou de lecture Npgsql 10 ; couvert par les tests PostgreSQL et
  le démarrage sur la vraie base. Second : les conversions saturantes, couvertes par la relecture 3.2.

## Décisions à prendre

1. **`MigrateDatabase`** : le retirer de la solution (utilitaire hérité, ses paquets sont vulnérables et AutoMapper 15+
   est sous licence commerciale) ou le mettre à jour ? Recommandation : le retirer, `tools/Import-*.ps1` et
   `tools/import_epic7.py` ont pris le relais.
2. **FluentAssertions 7** (gratuit) plutôt que 8 ; **NUnit 3.14** plutôt que 4 pour cette migration.
3. Faire la phase 5 dans la foulée ou plus tard.
4. En attendant, monter tout de suite Npgsql, System.Text.Json et Caching.Memory à leurs derniers correctifs 8.0.x pour
   fermer les failles ?

## Estimation

Phases 1 à 4 : une journée (dont les tests de charge). Phase 5 : une journée, mesures comprises. Phase 6 : une heure, plus
l'installation du SDK sur le VPS.
