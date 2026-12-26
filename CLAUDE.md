# CLAUDE.md

What to know before changing this repository. The reasoning, sources and byte layouts live in the sheets of
`docs/packet-specs/`: **read the sheet of a system before touching it**. A sheet is dated: its line numbers and some names of code are of its
day, and `docs/packet-specs/README.md` gives the new names. `docs/` is local (git-ignored). The long version of this
file, with the details of the stats, passives, skill formulas and inventory order that have no sheet, is
`docs/claude-md-archive-2026-12-25.md`.

## Project

Navislamia is an open-source .NET reimplementation of the Rappelz **Epic 7.3** game server, played with the real 7.3 client
(`SFrame.exe`). Every system of that client is implemented; what remains is mostly seeing it in game
(`docs/reste-a-faire.md`, `docs/packet-specs/inventaire-client-73.md`, *Trous connus*).

| Project | Role |
|---|---|
| `Game` | networking, packets, EF Core entities, repositories, world services, scripting, maps |
| `DevConsole` | generic host of the game server, and its data files (`*.73.json`) |
| `AuthServer` | client login, game-server registration, accounts, security number |
| `Configuration` | strongly typed options |
| `Tests` | NUnit, FluentAssertions, FakeItEasy unit tests |
| `E2ETests` | end-to-end scenarios: real AuthServer, DevConsole and private PostgreSQL, through the 7.3 protocol |
| `tools` | importers and exporters of the data (Python, PowerShell), `tools/LoadTest`, `tools/Setup` |

.NET 11 (`global.json`), C# 15, x64, `Features=runtime-async=on` in `Game`, `DevConsole` and `AuthServer`. `Directory.Packages.props`
holds every package version. PostgreSQL databases: `Arcadia` (resources), `Telecaster` (characters), `auth` (accounts).

## Commands

```powershell
dotnet build Navislamia.sln -c Release
dotnet test Tests/Tests.csproj -c Release
.\run-e2e.ps1                  # every scenario (~3 min); .\run-e2e.ps1 DuelTests for some of them
                               # E2E_PORT_OFFSET=2000 lets two working trees run them at the same time

.\start-server.ps1             # AuthServer, then DevConsole
.\start-server.ps1 -Watch      # game server under dotnet watch: Hot Reload, the client stays connected
.\launch-client.ps1
dotnet run --project AuthServer          # must listen before DevConsole
dotnet run --project DevConsole

dotnet run --project DevConsole -c Release -- --set-role <character> <player|mod|gm|admin>   # the only way to grant ADMIN
dotnet run --project DevConsole -c Release -- --backup                                       # /backup when the server runs
dotnet run --project AuthServer -c Release -- --security-no-set <account>                    # or --security-no-clear
```

A new machine: `setup.cmd` / `setup.sh` (then `start-server.ps1` / `start-server.sh`) find or download the SDK, then run `tools/Setup`,
one C# program for every system: a private PostgreSQL in `.runtime/`, the settings from `appsettings.example.json`, Arcadia and the maps
from the data pack (`setup pack` builds it, for a release). It never replaces a setting, a filled Arcadia or an account. A setting a
user should change goes in the example file: `appsettings.Dev.json`, tracked, wins over it. Accounts: `AuthServer -- --create-account <name>`.

The solution build writes to `bin/x64`; `dotnet run --no-build` runs `bin/Release`: build the project itself first. Under
`-Watch`, a change Hot Reload cannot apply restarts the server, and a loop already running keeps its old body until then.

## Rules for a change

- **Sources, in order**: the official Gala Lab server for the rules of the game, rzu for the wire format, the client binary where
  it contradicts rzu, NGemity last (it has known bugs). Cite the line in the sheet; write `UNESTABLISHED` rather than guess.
  Plausibility is not evidence: find the line that converts the value.
- **A client packet**: its id goes in `GamePackets` **and** in the `Handlers` table of `GameClient.Dispatch.cs` in the same change (a
  declared id without an entry reaches `throw "Unknown Packet Type"`, which fails the end-to-end suite), and it gets a sheet
  `docs/packet-specs/<id>-<name>.md`. An id the server only sends needs no entry. An undeclared id is logged and ignored.
- **Version gating**: 7.3 is `0x070300`. rzu renumbers most ids from `EPIC_9_6_3` (`1xxx`): never declare those. Check every
  field's gate; several systems of rzu (arenas 4700+, party finder, titles 625+) are Epic 8 and later.
- **Tests**: offsets, encodings and rules get unit tests; a change to a player-facing system runs its scenarios, a new system
  gets its own, and each new request gets a cheating scenario (`E2ETests/Scenarios/Cheat*Tests.cs`). They catch what unit
  tests cannot: injection, SQL projections, frame order.
- **No warning**: the CI builds with `-warnaserror`. Tests see the `internal` members of `Game`: no reflection to reach one. A test on a
  real PostgreSQL carries `[NeedsPostgres]` and takes its database from `TestPostgres` (`NAVIS_POSTGRES_TEST_CONNECTION`, a disposable
  server; skipped without it).
- Code comments in English; one rule, one place: extend the shared rule (`ItemPiles`, `ItemRights`, `CastRules`…), do not copy it.
- **Never commit official code** (Gala Lab's C++ or Lua) or a file of its sources (`.rdu`, `.pdb`), and never put one in a release or
  a data pack: the repository is public. What the server needs of it is rebuilt locally, see *Official scripts*.
- Never commit `appsettings.json` (local, holds the database credentials). Never log or stringify a security number.
- Do not edit generated migration designers unless the migration changes. Telecaster migrations are written by hand in the
  style of `Version0031`, with their designer file.

## Host and dependency injection

- **The container picks the constructor with the most parameters it can fill, and gives an unknown `IEnumerable<T>` an empty
  one.** Register a service that takes a list by factory (`DevConsole/Program.cs`). `ServiceGraphTests` builds the container.
- **What a client's request calls is a property of `GameServices`** (`GameClient.Dependencies`), resolved and required at startup;
  `NetworkService` holds the network only. No service takes `GameServices` (a cycle that only fails at startup): take
  `IPlayerVisibilityService`, or hold the `GameClient`. Mediators break the other cycles: `ICreatureEvents`, `IHuntaholicEvents`.
- **A catalogue is read once at startup and frozen**, straight with `System.Text.Json`, never through the configuration provider
  (tens of seconds). `Catalogs.Configure` names each file once, and every list of the file reaches its options.
- **`Program.cs` builds `IItemUseCatalog` before the other services on purpose**: read after the other item catalogues, it costs 1.4 s more
  at startup (the code that reads arrays stays unoptimised longer). Measure the start after changing what is built first.
- `ForgottenTasks` logs the failure of a task nobody awaited. **Every periodic loop is a
  `PeriodicLoop`** (timed, never ended by an error), and a turn over several players or monsters goes through `PeriodicLoop.Each`.
- **The stop**: the network refuses newcomers, every player is saved and leaves, then the loops end. A save that fails, or
  outlasts the stop, writes the character to `rescue/` (`RescueFile`).
- `WorldEventBook` and `RateService` depend on nothing of the network, on purpose.

## Network

- Header: 7 packed bytes, `uint Length`, `ushort ID`, `byte Checksum` (sum of the first six). Little endian. Some requests are the
  header alone, so receive loops compare with `>=`.
- **Encryption**: the client's custom XRC4 key (`Xrc4Cipher`, a stream cipher). Outgoing frames are queued by `Connection.Send` and
  encoded by the send loop, on its own copy: wire order by construction, and a packet array is never modified. A derived
  connection goes through `base.Send`, never the channel. Incoming bytes are decoded once, in place.
- **Change the state, then send the frame that announces it**: the client answers at once, and its next request runs side by side.
- `Disconnect()` writes what is queued, then closes, and gives up after 2 s. `OnReceive` catches whatever a handler throws.
- Handlers are started and not awaited (`_ = HandleXxxAsync(...)`): two requests of a burst run side by side.
- `GameOptions.ListenIp` is the address the server listens on, `Ip` the one it announces. The lines to the AuthServer and to the upload
  server are `ServerLine`s, which come back by themselves.
- The entry into the world answers whatever happens (`FailWorldEntry`), and each character starts from `ConnectionInfo.ForNextCharacter()`:
  a new field of the session is empty again without a line to add.
- Limits (`socle-limites-reseau.md`): frames per second (`FrameBudget`), connections per address (`ConnectionGuard`), 8 MiB queued
  for a client that no longer reads, wrong passwords per address (`LoginThrottle`). A remote game server must be named in
  `Auth:AllowedAddresses`.
- Login: `TS_CA_VERSION` → `TS_CA_ACCOUNT` (DES-ECB, `MERONG`) → `TS_AC_RESULT` → server list → select → one-time key (2 min) →
  game login. An account has one session: a second login disconnects the first.
- **Return to the lobby is two requests**: 25 opens the client's confirmation and changes nothing; only 23 leaves the world. A
  result 23 sent before the player confirms crashes `SFrame.exe`. In PK mode, or a murderer outside a town, the player waits
  10 s (`socle-depart-et-arrivee.md`).

### Encodings that differ from the references

- An inventory record is **85 bytes**, `appearance_code` included although rzu gates it at 7.4: the 75-byte pattern of
  `ItemFixedInfoWriter` (the only writer; auctions stop there), then `wear_position`, `own_summon_handle`, `index`. A booth
  record is 75 + an `int64` price.
- In a `TS_SC_ENTER`, `monster_id` alone is `EncodingScrambled`; `npc_id`, item `code`, `summon_code` and `pet_code` are
  `EncodingRandomized`. Swapping them gives an object that never shows.
- At 7.3 the fields of `ATTACK_INFO`, the skill costs and HP/MP are `int32`; stat attributes are `int16`.
- `TS_SC_WEAR_INFO` is 323 bytes. Never put hair or face models in wear slots 12 and 13. Do not send `TS_SC_HAIR_INFO` at login.
  `TS_SC_LOGIN_RESULT` after `race`: `faceTextureId, skinColor, faceId, hairId`; model order `face, hair, armor, gloves, boots`.
- `TS_SC_ADD_PET_INFO` (351) is 42 bytes, `TS_SC_GAME_TIME` carries server ticks then Unix seconds.
- The status of an actor (`ENTER`, 500) is a **whole snapshot, never a delta**: compose it with `ActorStatus` only. `1 << 8` is
  dead for a monster and sitting for a player.
- Key bindings are one opaque string, the property `client_info` (507/508): never split it.

## Time

`ServerClock.Now` is the only clock on the wire: an `ar_time_t`, **10 ms ticks**, `Environment.TickCount64 / 10`. Never
`Environment.TickCount`, never a wall clock. The client sets its own clock to the time it is given and `ClockSync` corrects half the
round trip, so the same time goes to every client (`socle-horloge.md`). Durations of `SkillResource` are in seconds, × 100;
`weather_change_time` is in minutes. Compare ticks with `(int)(now - end)`. Write UTC to PostgreSQL.

## Database

- **One context per operation.** `CharacterService` takes a repository from `ICharacterRepositoryFactory`; entities it returns are
  detached: read them, never save them later. Load what you read: there is no lazy loading.
- **Read-modify-write on a character goes through `CharacterGate`** (by name, not reentrant; two characters through
  `RunPairAsync`). `CharacterService` and `StorageService` share it.
- **An operation on items loads the items it touches, never the bag**: `GetCharacterWithItemsAsync(name, which)` holds only what
  `which` names, so name everything read, and take a new place from `NextIndexAsync`. Item operations of `CharacterService` go
  through `RunInventoryAsync`/`RunPairInventoryAsync`, which tell `IInventoryChangeFeed` (weight, titles, cards); a system that
  follows the bag subscribes to `BagRead` and does not read it again.
- **What is taken, given and paid is one save**: `CharacterService.DealAsync` (`ItemDeal`), balances included (`Purse`). Two saves of one
  operation, for an id the database gives, go through `repository.TransactAsync`.
- `EnableRetryOnFailure` refuses transactions opened by hand: such a service takes `TelecasterOptions.WithoutRetry`.
- A correction of old rows is a `DataBackfill`: run once, in its transaction, resumed when it was interrupted.
- An Arcadia repository derives from `ArcadiaReader`: one untracked context for each read.
- **A predicate on an array column passes the in-memory provider and fails on Npgsql**; Npgsql refuses an array holding a NULL
  and a local time in a `timestamptz`. A hand-written projection silently zeroes the column it omits:
  `MonsterResourceRepository.Projection` is compared with the whole row by a test.
- **A partial index (`WHERE "DeletedOn" IS NULL`) serves neither a query that ignores the deletion filter nor a foreign key**:
  such a read needs a whole index (`Version0035`). Measure on a populated database (`bench.py --population`), an empty one hides scans.
- The lobby loads **worn items only**: number the places of a bag (`CharacterDefaults.Apply`) only when all of it is loaded.
- An item's empty arrays (sockets, random options) are stored and read as **null**: `TelecasterContext` clears them at each save.
- Npgsql prepares the queries of Telecaster by itself (`Database:MaxAutoPrepare`, 200 per connection, 0 for none): changing a table by
  hand while the server runs can make a prepared one fail.
- `Database:TelecasterCatalog` and `ArcadiaCatalog` name the databases: a second game server needs its own Telecaster.
- Saves every 5 minutes, purge of soft-deleted rows, backups every 6 hours: `docs/database-maintenance.md`.

## Locks

- Dedicated locks are `System.Threading.Lock`: never pass one as `object` (CS9216 is an error).
- Never two visibility locks nested; a frame is queued under its recipient's lock, which keeps `ENTER` before `LEAVE`.
  `MonsterVisibilityLock` → `_stateLock`, never the reverse. Visibility reads `ActivePet` and `Summons` without a lock.
- Order: auctions, then `CharacterGate`; the guild lock (`SharedGate`: many readers, one writer), then the character's.
  `ProgressLock` covers kill experience and the death penalty.
- **HP and MP** of a player or a summon live in a `Vitals`: change them with `Change`, `Give` or `TakeMp`, never by assigning a value
  worked out from the current one. `SetSummonVitals` and `ShowSummonVitals` change and show a summon's. `LearnedSkills` is replaced whole,
  so a fight reads it while a skill is learned.
- **Gold and JP** (`GoldLock`): `TryDebitGold`/`TrySpendJp` take before anything is written; gold that depends on a save goes
  through `TryExpectGold` then `ReceiveExpectedGold`/`ForgetExpectedGold`. An operation that changes balances and database holds
  `info.Settle()` (null: the player leaves, do nothing); the exit save waits for it. A job change or skill reset then takes
  `SkillLearnLock`, which learning takes too.

## World, visibility and movement

- **The view is a circle of 540 units** (`WorldVisibility.ViewRange`), regions are 180 (`RegionSize`, announced at login). The
  client drops an `ENTER` from farther away and the object stays absent until reconnection. 150 is the client's default before
  login: never use it.
- `WorldObjectStreamer.Stream` is the one visibility loop of NPCs, monsters and props, over `SpatialIndex` (NPC and monster
  handles differ per client). It asks what is in range under the client's lock: a list drawn before would undo a teleport. A player who
  stands still asks for nothing: whatever makes a monster appear must sync every player near it. Players: `PlayerVisibilityIndex`, reciprocal and event-driven, the same handle for everybody
  (`socle-visibilite-joueurs.md`). Whatever a player shows (equipment, HP 509, states, combat, companions) also goes to its
  observers. The `ENTER` of a walking monster is already followed by its walk; combat frames are rebuilt for each one with its own handles.
- **`PlayerRegistry` answers two questions**: `Clients`/`TryResolve` is who stands somewhere (a warp takes the player out for an
  instant), `Online`/`TryResolveOnline`/`FindByName` who is in the game. Messages, membership and commands ask the second.
- **Patrols and lone walkers are not in the `SpatialIndex`**: find monsters through `MonsterWorldState.WithinRange`. That class is
  the only mutable state of the monsters (HP, position, aggro, states, respawn). `SetMovement`, `EndMovement` and `AddScriptSpawn` are the
  only writers of its walks and added monsters: `WhereaboutsIndex` follows them.
- **A walk is judged** against where the server has the player (`ConnectionInfo.PositionAt`, `PlayerMoveRules`, `WalkLead`):
  `socle-anti-triche-deplacement.md`. Any server-side move goes through `BeginWalk`/`Rebase`; a teleport through
  `WarpService.Warp`, which leaves everything in view and enters again. The last waypoint is a destination, never a position.
- Positions are interpolated (`length × 30 / speed` ticks); the speed byte on the wire is the speed ÷ 7.
- **Maps**: the client's files in `DevConsole/Maps` (git-ignored, `tools/Export-FieldProps --extract-maps`), found through
  `MapFiles.Index` whatever their case, laid out by `SeamlessWorld` (`TerrainSeamlessWorld.cfg`). `MapService` reads the
  locations (`.nfc`) and event areas (`.nfe`); `CollisionMap` the obstacles (`.nfa`), used by `PathFinder`. Containment is
  `PolygonF.IsIncluded`. One tile is 16 128 units (64 × 6 × 42).
- **A layer number is shared** by dungeon rooms, HuntaHolic rooms and overflow channels: a private room is a layer *of one map
  tile*, and closing it removes only what stands there. `WarpService` asks `ChannelManager` outside a room only.
- Return point: the flags `rx`/`ry` of `Characters.FlagList` (`socle-point-de-retour.md`).

## NPCs, props and scripts

- Which NPCs stand: the `local_flag` exclusion masks of the server and of the client, periods and events (`NpcSpawnRules`,
  `NpcEvents`, `socle-pnj-pays-periodes.md`, `socle-pnj-evenements.md`). Seasonal events are closed unless
  `GameRules:Events` opens them.
- Dialogs come from `npc-dialogs.73.json` (`docs/npc-dialogs.md`); the pages that decide or act run the **official Lua**
  embedded at build time (MoonSharp sandbox, *Official scripts*). **Only a trigger advertised in the current dialog is accepted**, resolved in a
  catalogue or the sandbox, never run as free text.
  The client drops empty menu fields: an entry without a trigger carries a space (`BuildMenu`). A guild function also belongs to `GuildService.IsDialogFunction`.
- Every script runs under an instruction budget (`LuaBudget`).
- A script never waits for the database: quests are read before it, writes are started and not awaited. The sandbox compiles a
  function when it is first named: read one with `DoString("return name")`, not `Globals.Get`.
- A **portal is a field prop**, used by casting its `activate_id` on it (`socle-props.md`). A prop runs its action or its script,
  never both. The `limit_*` bits of props and items are **allow-lists**.
- Merchants: 250 opens, 251 buys, 252 sells; the server sets the price at the moment of payment (`socle-marche-npc.md`).

## Combat, skills and stats

- **One damage rule and one death path**: `CombatFormulas.Resolve`, then `ICombatService.ApplyDamage` (monster struck) or
  `DamagePlayer`. Skills, summons, reflections, periodic states and `/doit` all go through them. `CombatService.ProcessSwing`
  is the one swing of a player, on a monster or a player (`socle-combat-reel.md`, `socle-mecaniques-combat.md`). The next swing allowed
  belongs to the attacker, not to the request: asking again strikes no sooner.
- **101 leaves before the damage lands**: `Foresee` gives what the victim will have left. A player's death has no packet: 0 HP is it.
- Ranges scale by 12 (`CombatRange`, `CastRules.InRange`); `attack_range` is × 100 at load. `IsUntouchable` says who cannot be
  struck, `Restraint` what a state forbids (player, creature and monster alike), `Stealth`, `StateWaking` and `StateDampening` the rest.
- `BuffCatalog` classes a skill once (`SkillCastKind`); `SkillCastService` casts, `SkillService` learns. Every family goes through the
  same pending cast (`socle-lancer-competences.md`), and its costs are judged by the server. An item's or a prop's skill is not learned.
- `effect_type` of `SkillResource` and of `StateResource` are **two different spaces**. `is_passive` does not mark a passive, an aura
  (701/702) counts only once lit, percentages are ratios (0.05). State values are `(mask, base, per level)` triplets, unless
  `Stats/CodedStates` says otherwise.
- Passives: pairs `(base, per level)` for 10001 and 10021, ten single values for 10008, 10009 and 10011; the weapon gate is
  `SkillWeaponGate` (`socle-passifs-combat-recharge-bouclier.md`).
- Stats: `StatCalculator`, from job, job level, level, items, passives and states. **Any change to what feeds them must revisit
  every trigger** (login, level, job level, equipment, learning, states). Both `TS_SC_STAT_INFO` (total and by item) and the
  `max_hp`/`max_mp` properties leave each time. `ParameterA` bit *n* is the client's string `7101 + n`: strength, vitality,
  **agility, dexterity**, in that order.
- Elemental resistance is the official integer division by 300, bug included, by decision (`socle-resistances-elementaires.md`).
- Monsters: hate list (`socle-haine.md`), group aggro (`socle-aggro-groupe.md`), skills (`socle-competences-monstres.md`), patrols
  (`socle-patrouilles.md`). Their max HP is `hp + 20 × level + 33 × vitality`, not the column.
- Rewards and drops: `socle-recompenses-monstres.md`. `drop_percentage` is a probability in `[0, 1]`; a **negative item id is a
  drop group**, where most of the loot is; a blank share (`ItemId` 0) keeps its weight. Compute rewards in `decimal`:
  `(decimal)double` is exact since .NET 11.
- Rates: `Rates` section × the running `/rate` event, through `IRateService` only. A job-level cost of 0 is not "capped":
  `TryGetNextJobLevelCost` tells.
- Death: `socle-mort-joueur.md`. Resurrection 513 by `type`: town 0, state 1, potion 2, duel 3, deathmatch 4.

## Items

- **Every new row goes through `ItemBirth`** (level, enhancement, flags, durability, duration) and **every item put in a bag through
  `AddItemAsync` or `ItemPiles.Join`**: the row returned may be the pile, whose `Amount` is the total.
- **Places** (`Items.Idx`) are a permutation of `1..n`, worn items included; 0 means unset. An item that leaves moves the
  following ones up, in the bag and the storage: `TelecasterContext` does it after each save (`ItemPlaces`). Nothing else renumbers.
  The client numbers by itself too, so a sort or a swap sends the whole bag; the result of 219 carries which window was sorted
  (1 the storage, 0 the bag). Otherwise a partial 207 is safe: the client merges the records by handle.
- Taking an item out of `character.Items` only orphans its row: the repository's `DeleteItem` deletes it.
- **An item leaving a bag asks `ItemRights` and `HeldItemRules`** (bound, formed, farmed, belt, cage out). Worn items go through
  `ItemWearRules` and `WearPlacement`; a summon keeps its slot in `WearInfo` too, so the player's side reads
  `ItemWearRules.IsWornByPlayer`.
- Equipping needs two frames: 287 for the bag, 202 for the model.
- `ItemFlag` and `ItemUseFlag` members are **bit indices**, not masks (a bound card is bit 31, a farmed one bit 27).
- `ItemEffectService` judges an effect before the item is spent; an effect nothing carries out refuses the use (`253-use-item.md`).
- Limited items expire (`ItemExpiryService`): code that hides or moves an item must let that service find it. Endurance
  and ethereal wear are kept in memory and written in batches: never read the database on each hit.
- Weight: `ConnectionInfo.CarriedWeight`; receiving code refuses `TooHeavy` (`socle-poids.md`).
- Crafting (256): `CraftingEngine`, a port of the official `MixManager` (`socle-artisanat-objets-officiel.md`).

## Players together

- **Party, guild, alliance, attack team and friends have no opcode**: the client sends `/…` lines and reads `TS_SC_CHAT` lines
  from `@PARTY`, `@GUILD`, `@ALLIANCE`, `@RAID`, `@FRIEND`, in the official formats. Parties, guilds and attack teams
  are restored at startup, before the network opens.
- Trade (280), booths (700-711), auctions (1300-1352): gold and items move in **one save**, under both characters' gates; anything
  that fails gives everything back. A trade both confirmed is being written: no request cancels it.
- Booths stand at the flea market and in the Hidden Village only. `/change_name` refreshes party, guild and auctions.
- PK, immorality and fields: `socle-pvp-terrains-competences-immoralite.md`; duel: `socle-competition-joueurs.md`; deathmatch:
  `socle-match-a-mort.md`; HuntaHolic: `socle-huntaholic.md`; dungeons, raids and sieges:
  `socle-donjons-instances-secrets.md`, `socle-guildes-alliances-sieges.md`.

## Characters and companions

- Job change, talents, resets: `socle-changement-metier.md`. The job-level tier is the number of jobs left behind; caps 10, 50, 50, 50.
- Quests: `socle-cycle-quete.md`. A kill reads and saves the quests once: a goal that looks at other items must be added to
  `QuestRules.ItemsJudged`. Code that adds a `CharacterQuests` row clears `ConnectionInfo.QuestlessHandle` and keeps
  `QuestsInProgress` in step. `QuestLinkResources.NpcId` 0 means "no NPC": never filter those rows out.
- Creatures: taming and formation `socle-apprivoisement-invocation.md`, growth `socle-invocations-progression.md`, spells
  `socle-invocations-competences-actives.md`, farm `socle-ferme-creatures-officielle.md`. 303 speaks card handles, the database summon
  ids. The server never walks a summon to its target: it sends the 102 `TOO_FAR`, on which the client does.
- Pet: `socle-familier-pet.md`. 351 registers it, 3 shows it, 350 puts it away, 352 takes it off the client's list (cage out of the bag).
- Titles are this server's addition, read and worn by chat commands: `socle-progression-monstres-quetes-titres.md`.

## What the client says is never trusted

The official server is the reference for the rules, **not for its security** (`socle-confiance-client.md`).

- `ClientGate` refuses the requests of another moment (lobby, trade, open storage, booth); a frame too short is dropped.
- A handle must be in view or owned; ranges, costs, casting time and cool times are the server's; prices too.
- A burst of one request pays once (`SkillCardLock`, `FarmLock`, one trade, purchase or withdrawal at a time).
- A command acts through the game's own services, checks its tier (`StaffRoles`: MOD 50, GM 80, ADMIN 100) and finds a player
  through `GmCommandService.FindTarget`, which hides the caller's equals and superiors. List: `docs/gm-commands.en.md`.
- `BotJailService` jails a flagged account until the staff lets it out (`socle-prison-des-bots.md`).

## Data

- **Arcadia = Epic 7 dump over a 9.4 import, filtered to what the 7.3 client knows** (`filtre-ressources-73.md`).
  `tools/import_epic7.py` (`--plan` is read-only) replays the filter `tools/prune_to_client73.py`; back up Arcadia first.
- `data/epic7/*.csv` (from the official `.rdu` files, `tools/rdu.py`) and `data/sqlserver/Arcadia/*.csv` (9.4) are git-ignored.
  `data/epic7` follows the European copy, the client's own. The client's `db_*.rdb` are read by `tools/client73_ids.py`.
- `DevConsole/*.73.json` are generated: change the exporter in `tools/`, not the file, then `python tools/export_catalogs.py` (`--list`,
  `--only`) writes them all in order. `item-shop.73.json` alone is written by hand. What the client's tables say wins over the European
  ones (skill costs). Tools read Lua with `lua_functions.py` and reach the database with `arcadia_db.py`.
- `import_epic7.py` stops on a NOT NULL column the source does not have, unless `NOT_IN_EPIC7` names it.
- **A NOT NULL column that is false or 0 on every row was never imported**: check the data before trusting a flag.
- Frozen typos and traps of the tables: `f_fisrt_attack`, `stati_id`; `ItemResource.class` is the `ItemType`, `type` the tab.
- Spawn boxes are `raw × 42 + map index × 16128` (`docs/world-spawning.md`). `DataCore` needs this client's own XOR key
  (`tools/Export-FieldProps`), set after the constructor and before `Load`.
- **Official scripts**: seven git-ignored files of `Game/Scripting/Scripts` (`npc_dialogs`, `npc_pages`, `guild_dialogs`,
  `quest_scripts`, `event_area_functions`, `monster_deaths` `.json`, `monster_triggers.lua`) hold functions of the official Lua.
  `python tools/export_official_scripts.py` writes them from the user's own copy of the official sources, beside the repository
  (`Epic 7 Part 4`, `Rappelz/Rappelz`; its header lists the files read), then build again. Change the exporters, not the files.
  `Game.csproj` embeds the ones that exist; `OfficialScripts` reads them and names the missing ones at startup. The server must
  keep running without them, as in the CI: a test that runs one carries `[NeedsOfficialScripts]`.
  `monster_trigger_profiles.lua` is ours, and committed.
- The official source, its symbols and Lua are outside the repository. Addresses of its builds do not carry over to our `SFrame.exe`.

## Logs and load

- Serilog, sinks inside `Async`, `System` at `Warning`. Wrap a per-packet log in `IsEnabled(Debug)`.
- `DevConsole` runs with the server GC. Load tests: `tools/LoadTest` and `bench.py` (`test-de-charge.md`), alternated passes with
  `--same-bots`; judge on the process CPU, one run settles nothing. Loading characters: `--scenarios entry --population
  20000`. A new periodic loop gets its interval in `Report.LoopBudgetMs`.

## Decisions not to reopen

- Security number off (`GameRules:UseSecurityNo*`), its management by the player (9006-9012) refused.
- Anti-cheat packets 54, 57 and 59 read, bounded and ignored.
- Items lost at death on a PK server only.
- Resting (full recovery in 60 s after 6 s sitting, `GameRules:Rest*`), exploration quests 10186-10229
  (`GameRules:ExplorationQuests`, off in the code, on in `appsettings.Dev.json`) and titles are this server's own additions.
- Cubric, instances 40000-70000 and weapon expertise 12001-12005 do not exist at 7.3.
- No queue at a full server (10025): the login is refused.
