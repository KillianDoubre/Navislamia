# CLAUDE.md

This file describes the repository state and the constraints that matter when changing it.

## Project

Navislamia is an open-source .NET reimplementation of the Rappelz Epic 7.3 game server. The
`AuthServer` project is a working authentication server used by a real Epic 7.3 client. The game host
is `DevConsole`.

## Commands

```powershell
dotnet restore Navislamia.sln
dotnet build Navislamia.sln -c Release
dotnet test Tests/Tests.csproj -c Release

.\start-server.ps1
.\start-server.ps1 -Watch      # game server under dotnet watch: Hot Reload, the client stays connected
.\launch-client.ps1

dotnet run --project AuthServer
dotnet run --project DevConsole

# security number (off by default, see socle-numero-securite.md): set or clear an account's code
dotnet run --project AuthServer -c Release -- --security-no-set <account>
dotnet run --project AuthServer -c Release -- --security-no-clear <account>

# staff role of a character (the only way to grant ADMIN): applies the migrations, writes and exits
dotnet run --project DevConsole -c Release -- --set-role <character> <player|mod|gm|admin>
```

AuthServer must be listening before DevConsole. `-Watch` (Debug only) patches method-body edits into the
running game server; a change Hot Reload cannot apply (signature, new field or enum member, startup code
such as catalogues and DI) restarts it automatically (`DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1`), and a loop
already running (combat, AI, rate ticks) keeps its old body until then. The solution targets .NET 11 (SDK 11.0.100+, `global.json`; `Directory.Build.props` sets `net11.0` and C# 15, `Directory.Packages.props` holds every package version; `Game`, `DevConsole` and `AuthServer` enable `<Features>runtime-async=on</Features>`) and x64 for all projects referencing `Game`. Dedicated locks are
`System.Threading.Lock`: never pass one as `object` (CS9216 is an error), or `lock` falls back to `Monitor` and no longer
excludes the sites locking the `Lock` itself (`docs/plan-migration-net10.md`). In .NET 11, `(decimal)double` uses exact binary-to-decimal rounding (no 15-digit rounding): keep reward/contribution arithmetic in `decimal` directly or round explicitly when converting from `double`. PostgreSQL databases are `Arcadia`, `Telecaster` and `auth`.

## Solution layout

- `Game`: networking, packets, EF Core entities, repositories, world services, scripting and maps
- `DevConsole`: generic host for the game server
- `AuthServer`: client login, game-server registration, account storage, crypto and auth packets
- `Configuration`: strongly typed server options
- `Tests`: NUnit, FluentAssertions and FakeItEasy tests
- `docs`: current technical documentation and historical implementation plans
- `docs/packet-specs`: **one sheet per client packet integrated since 2026-09-18**, named
  `<opcode>-<name>.md`. Each sheet is the durable record for that packet: wire layout with a
  `file:line` source per field, the total byte size, the Epic 7.3 decision for every field rzu
  gates by version, what the reference servers do with it, the assumed deviations, and an
  explicit `UNESTABLISHED` section for what could not be established. **Read the sheet before
  touching a packet it covers** — it is where the reasoning lives, so this file does not repeat
  it per packet.

## Protocol fundamentals

The packet header is seven packed bytes: `uint Length`, `ushort ID`, `byte Checksum`. The checksum is
the sum of the first six header bytes. Fixed packets use packed structs; variable packets are built or
parsed manually with little-endian primitives.

Some client packets are header-only (exactly 7 bytes): `TM_CS_RETURN_LOBBY (23)`,
`TM_CS_REQUEST_RETURN_LOBBY (25)` and `TM_CS_LOGOUT (27)`. Receive loops must therefore use
`remainingData >= Marshal.SizeOf<Header>()`; the historical `>` comparison silently dropped a
header-only packet whenever it arrived alone in a TCP read, which made return-to-lobby hang
nondeterministically (it only worked when packet 23 was coalesced with other traffic).

Client-to-auth and client-to-game traffic uses the community client's custom XRC4 key configured in
both appsettings files. The `/notenc` auth path still uses XRC4 transport encryption. Passwords in
`TS_CA_ACCOUNT` are DES-ECB encrypted with the `MERONG` passphrase.

The login flow is:

```text
TS_CA_VERSION -> TS_CA_ACCOUNT -> TS_AC_RESULT -> TS_CA_SERVER_LIST
-> TS_AC_SERVER_LIST -> TS_CA_SELECT_SERVER -> one-time key -> game login
```

The game client reaches character selection, enters the world, receives stats and appearance, moves
and uses local/channel chat.

Returning to character selection is a strict two-request exchange. Pressing the menu button sends
`TM_CS_REQUEST_RETURN_LOBBY (25)`; its successful result tagged as 25 authorizes SFrame to display the
confirmation popup. The server must do nothing else at this stage. Clicking Yes sends
`TM_CS_RETURN_LOBBY (23)`. Only packet 23 stops combat, persists progress, clears the active
character/world state while preserving the account session, and receives the successful result tagged
as 23. Sending result 23 before the user confirms invokes the final scene handler too early and crashes
`SFrame.exe`. The client then requests the lobby list with `TM_CS_CHARACTER_LIST (2001)`, which receives
`TS_SC_CHARACTER_LIST (2004)` normally. This SFrame keeps the same game connection throughout the
exchange; no delayed response, reconnect or temporary transfer session is involved.

## Sending and object streaming

`Connection` queues outgoing messages on an unbounded `Channel` and the send loop parks on
`WaitToReadAsync`, draining whatever is queued into **one** socket write through a pooled buffer.

**It used to poll**: it drained the queue and then slept 100 ms unconditionally, so anything queued
just after a drain waited **up to 100 ms** before leaving the server. Everything paid it — every object
entering the view, every combat event — which is what made objects pop in late while walking. The same
loop also **spun at 100% CPU** whenever a disconnect was signalled with a non-empty queue, because the
disconnect branch `continue`d without dequeuing, so the queue never emptied. Coalescing is safe and is
what the wire already looked like: TCP is a byte stream and the client splits messages by the header
length, which is exactly why a lone header-only packet only ever arrived coalesced with other traffic.

**A derived connection must route through `base.Send`**, never touch the channel: `CipherConnection`
used to enqueue directly, so a signal added to the base would have left its messages queued forever.
**XRC4 is a stream cipher**: the combat, movement and cast ticks and the client's own thread all send on
one connection, and encoding in any order other than the wire order is undecodable — rare enough to look
like a random disconnect. The encoding therefore happens **on the send loop**, in `EncodeOutgoing`, on the
loop's own pooled copy: the loop is the single reader of the queue, so it encodes in wire order by
construction and needs no lock. It used to happen in `Send`, **in place on the caller's array**, under a
lock held across encode-and-queue — which also meant one packet array could never be sent to two
connections (the second copy went out encrypted twice). A packet array is now never modified by sending.

On the receive side, `CipherConnection` decodes each byte **once, in place**, the first time `Peek` or
`Read` reaches it (`_decodedLength`). `Peek` used to decode a copy of the header and roll the keystream
back — a copy plus a 256-byte cipher state per packet — for `Read` to decode the same bytes again.
`Connection` keeps a read offset instead of moving the unread remainder to the front on every `Read`
(quadratic in a coalesced burst); the remainder moves once per receive, in `Listen`.

**A disconnect is signalled by the receive, not polled.** A loop per connection used to wake every
100 ms and call `Socket.Poll(1000 µs)`, which blocks a pool thread for that millisecond whenever nothing
is pending. An orderly close completes the pending receive with 0 bytes and a reset makes it throw; both
call `SignalDisconnect`, once. **`OnReceive` catches whatever the packet handlers throw**: it runs on an
I/O completion thread, where an escaping exception terminates the process — one short
`TM_CS_MOVE_REQUEST` used to be enough. The game receive loop also refuses a frame length shorter than
the header (it would read zero bytes forever) or larger than the 32 KiB buffer (it could never complete).
Covered end to end over loopback sockets by `Tests/Network/ConnectionTests.cs`.

`WorldObjectStreamer.Stream` is the single visibility loop behind `NpcSpawnService`,
`MonsterSpawnService` and `FieldPropService`: enter what came into view, `TS_SC_LEAVE` what left, keep
the handle maps in step. Its `canEnter` predicate is what lets a **dead monster stay visible without
being re-streamed** — the corpse outlives the death, and its `TS_SC_LEAVE` is deferred by the combat
tick. Three hand-written copies of this loop had already drifted: only two maintained a
handle-to-id map.

**The streaming volume is not a bottleneck and measurements say so**: at most 104 monsters and 87 props
are in view at once (medians 13 and 2), so a worst-case burst is ~13 KB. `SpatialIndex` is a real grid
keyed on the 540-unit view, so a query touches ~9 cells whatever the world holds, and monster
position/HP are read from `MonsterWorldState` only for a monster that is actually entering. **Terrain
squares and map decoration are client-side**: they are loaded from the client's own `data.00X`
archives and the server sends nothing for them, so no server change can make them load faster.

## World entry and movement

`GameActions.OnLogin` sends the login result and player enter packet, followed by the Epic 7.3
character bootstrap: stats, inventory, summon slots, wear information, gold/chaos, level/job level,
experience/JP, job properties, learned skills, belt slots, game time and status. It then synchronizes
NPC and monster visibility. See `docs/character-bootstrap.md` for packet layouts and model ordering.

The summon socle's server-to-client layouts live in `GameSummonPackets`, sized from
`docs/packet-specs/socle-invocations.md`: `TS_SC_ADD_SUMMON_INFO (301)` 46 bytes,
`TS_SC_REMOVE_SUMMON_INFO (302)` 11, `TS_SC_UNSUMMON (305)` 11, `TS_SC_UNSUMMON_NOTICE
(306)` 15, `TS_SC_SUMMON_EVOLUTION (307)` 38, `TS_SC_MOUNT_SUMMON (320)` 24,
`TS_SC_UNMOUNT_SUMMON (321)` 16. Epic 7.3 gives the name field 19 bytes — 18 usable
characters plus the nul terminator — and `bool` one byte, which is what fixes the 320 size.
301 and 305 are emitted by `CreatureService` (formation, login, summon, unsummon; see *Taming, formation
and summoning*); 307, 320 and 321 by evolution and riding (`socle-invocations-progression.md`); 302 and
306 by the card and double-summon rules (`socle-duree-invocations.md`). `BuildAddSummonInfo` takes `code`
and `summon_handle` from its caller instead of inventing either.

A summon enters the world as `TS_SC_ENTER` (`3`) with `type = ET_NPC (1)` and `objType = EOT_Summon (4)` — the
same rzu authority that fixes 1/2/3/6 for npc/item/monster/field prop, corroborated by NGemity's `SubType`
mapping (`Object.cpp:381`, `Object.h:37`). The packet is **96 bytes**: the 26-byte creature prefix, the 38-byte
shared creature payload, then `master_handle` u32 @64, `summon_code` as an 8-byte randomized `EncodedInt` @68,
the 19-byte name @76 (18 usable, zero padded, the writer the creature window already uses) and `enhance`
(Epic >= 7.1) @95. A trap worth naming: rzu declares those ids one field at a time — `npc_id` (`:105`), an
item's `code` (`:38`) and `summon_code` (`:93`) are `EncodedInt<EncodingRandomized>`, and only `monster_id`
(`:85`) is `EncodedInt<EncodingScrambled>`. Both share the same 8-byte layout (`EncodingScrambled::serialize`
wraps `EncodingRandomized::serialize` after permuting: `EncodingScrambled.h:11-16`), so a single writer serves
all four, but `ScrambledInt.Encode(...)` on a randomized field permutes an id the client reads straight — and a
permuted `summon_code` is a summon that never shows up. `race`, `skin_color` and `energy` are 0 — nothing sets
them for a summon. `max_hp` @38 and
`max_mp` @46 are *not* copies of `hp`/`mp`: the caller supplies them, no reference settles a summon's maxima.
`SummonWorldService.Enter(session, tag, connection, entry)` is their caller: it allocates the handle with
`WorldObjectHandle.Next()` (or takes the caller's), emits 301 (it fills the creature window) then 3 (it puts the
object in the world) — `CreatureService` passes `sendInfo: false`, since its 301 already went with the formation
or the login — and `Leave` emits `TS_SC_UNSUMMON` (305)
then `TS_SC_LEAVE` (9) on the master's connection; given the master's `GameClient`, the players who see the
master get the summon's `TS_SC_ENTER`/`TS_SC_LEAVE` too, and `ConnectionInfo.Summons` keeps it so a player who
comes into view later is shown it (`docs/packet-specs/socle-diffusion-compagnons.md`). A summon's position is
never persisted: it is the master's (`ConnectionInfo.X/Y`, `Layer`, `master_handle = CharacterHandle`) plus a
bounded jitter (`AddNoise` in integer arithmetic: `raw % range - range/2`, 70 on summon, 50 on login, 35 on
warp, 0 = exact position); the `z` stays the caller's — NGemity's own summon `z`, never set, is 0 — and the
region-cancel step of `AddNoise` is not portable either, since nothing resolves a position to a location id
here. `code` and `summon_code` carry the same value (`SummonResource.id`, `Summon.cpp:35,88-91`), supplied by
the caller. **306 is the double summon, 302 a bound card leaving the bag** (`docs/packet-specs/socle-duree-invocations.md`):
a second summon called while the main one is out stays `1000 + 1881 level × 700 + 112-state level × value_4 × 100` ticks
(306 on its handle, 0 under state 3121), then goes back; a card gone from the bag sends 302, one come in 301, both from a
re-read after `IInventoryChangeFeed`, and the `Summons` row follows its card. **What a creature or the pet holds never
leaves the bag** (official `IsErasable`, `Creatures/HeldItemRules`: formed card, summon out, belt slot, cage of the pet
out) — trade, sale, booth, auction, storage, drop, destruction and crafting all judge it; a tamed card that is neither
formed nor out trades freely, and a departed creature's equipment is unworn at the old master's next login (§6 of
that sheet). `CharacterService` writes `MainSummonId` and
`SummonSlotItemIds`, and those six columns hold *summon* sids like the official character row, not card ids:
the session and the 303 speak card handles, `CharacterService` translates both ways.

Epic 7.3 key bindings are character data, not a local `.opt` setting. The server sends the single
string property `client_info` with `TS_SC_PROPERTY (507)` during world entry, and the client writes it
back with `TS_CS_SET_PROPERTY (508)`, normally when leaving the game. The value is an opaque,
pipe-delimited list of `QS2`, `KMT` and chat-mode entries stored as text in
`Characters.ClientInfo`. `CharacterDefaults` supplies the complete default map for new and legacy
characters. Do not split this value into the `quick_slot`, `current_key` or `saved_key` properties
used by later clients such as Epic 9.4; this Epic 7.3 executable only registers `client_info`.

**A walk is judged against where the server has the player** (`docs/packet-specs/socle-anti-triche-deplacement.md`,
official `onMoveRequest`/`GetValidWayPoint`): `ConnectionInfo.BeginWalk` keeps the accepted path and `PositionAt`
follows it leg by leg at the echoed speed; a dead player's request is answered by a stop to that client alone (the client walks a click before the echo, so a
click sent just before it learnt of the death walked the body on; the official drops it silently); a claimed position outside the map or
more than 525 units from the estimate, a destination inside a `.nfa` obstacle or, **in a dungeon only** (location type
4/12/14), a leg through one, answers `ACCESS_DENIED` and walks the player back — out of the dungeons the client's own
detours are trusted, as the 2012-11 server does (the 2015 leg check everywhere dates from 2014) (`Movement/PlayerMoveRules`, `PlayerMoves`); a region update or a 900 keeps the client's position only
within 120 units of the estimate. A death stops the walk for the player and its observers (`ICombatService.HaltOnDeath`, `/die` included). Any server-side change of
a player's position should go through `BeginWalk`/`Rebase`; changing `MoveStartTick` or the destination at least drops the kept path.

Movement uses the client's current `x/y` fields for visibility; the final waypoint is a future
destination and must never be used as the current position.

This client build uses the calibrated model order `face, hair, armor, gloves, boots`. Its extended
`TS_SC_LOGIN_RESULT` appearance block after `race` is `faceTextureId, skinColor, faceId, hairId`; the
name starts at absolute packet offset 82. This exact order comes from the client deserializer: absolute
offset 70 feeds the primary body colorizer, while offsets 74 and 78 feed the face and hair model slots.
World login also sends dedicated hidden-equipment and skin information packets.
Hair and face wear slots 13 and 12 must remain empty: the values stored in `model_id` are cosmetic
model IDs, not item resource codes, and putting them in `TS_SC_WEAR_INFO` creates transparent meshes.
The local player takes its face and hair models from `TS_SC_LOGIN_RESULT`; its own `TS_SC_ENTER` does
not rebuild the already-created actor. `TS_SC_ENTER` carries the same appearance for other players.
Do not send `TS_SC_HAIR_INFO` during bootstrap: a persisted zero custom RGB is valid when paired with
a hair color index, but the runtime update path applies it as a transparent material.
`TS_SC_HAIR_INFO` is reserved for later changes with a resolved nonzero RGB color.
`TS_SC_WEAR_INFO` is the 323-byte Epic 7.3 variant and contains 24 code/enhance/level/element arrays
without the Epic 7.4 appearance array.

The same client nevertheless expects the later four-byte `appearance_code` inside each inventory
item record: records are 85 bytes, with `appearance_code` immediately before `wear_position`. This
was confirmed directly in `SFrame.exe` (`0x55`-byte copy stride). Do not reduce them to the canonical
81-byte Epic 7.3 record or equipment slots and all following items become misaligned.

The client view is a circular 540-unit window derived from three 180-unit regions. Sending far-away
enter packets can make objects permanently absent until reconnect because the client discards the
packet while the server retains the object as visible.

NPC and monster services use the shared immutable `SpatialIndex<T>` and per-client visible dictionaries.
Database queries project only packet fields. Monster queries are restricted to resource IDs referenced
by the loaded catalog. See `docs/world-spawning.md` for the current architecture and import procedure.

## Visibility between players (`TM_SC_ENTER` 3 / `TM_SC_MOVE` 8 / `TM_SC_LEAVE` 9)

Players see each other. **No new frame**: the player variant of `TS_SC_ENTER` is **118 bytes**
(`type` @7 = 0, `handle` @8 = `character.Id`, `x/y/z` @12/16/20, **`layer` @24 before `objType` @25** = 0,
92-byte `PLAYER_INFO` @26, `name` on **19** bytes) and `TS_SC_ENTER_PLAYER` already carries it field for
field; `TS_SC_LEAVE` is 11 bytes and `TS_SC_MOVE` `19 + 8 × N`. What was missing was on the server side:
`PlayerVisibilityIndex` (a **mutable** grid with the layer in the cell key, `Add`/`Move`/`Remove`),
`PlayerRegistry` (handle → session in O(1)) and `PlayerVisibilityService`, reachable through
`NetworkService.PlayerVisibilityService` and injected into `WarpService`.

- **Reciprocal** (A sees B ⟺ B sees A, NGemity's `SendEnterMessageEachOtherFunctor`), on the same window as the
  other types (`WorldVisibility.ViewRange`, 540), and **event-driven**: world entry (end of
  `GameActions.OnLogin`), `TM_CS_MOVE_REQUEST`, `TM_CS_REGION_UPDATE`, warp (`LeaveEverything` then
  `EnterWorld`), exit (lobby **and** disconnect, **before** the asynchronous save). No timer.
- A player's handle is **the same for every observer** (`character.Id`), unlike NPCs, monsters and props (one
  handle per client, from `0x40000000`). `SpawnedPlayers` keeps it under `PlayerVisibilityLock`. The broadcast
  walk carries `start_time = ServerClock.Now + ClientClockOffset` **of the recipient**, the points received as
  they are, and the speed `EchoedMoveSpeed`.
- **A `TM_CS_MOVE_REQUEST` whose `handle` is not the character's is dropped** (no echo): otherwise a client
  would make someone else's actor walk for every observer. A session without a character (handle 0) keeps its
  echo.
- **Locks**: never two visibility locks nested; each frame is queued **under its recipient's lock**.
  `Connection.Send` only queues on an unbounded channel, so holding the lock costs nothing, and it is what
  keeps the order: the first version sent after releasing the locks, and an `ENTER` built by one thread could
  leave after the `LEAVE` built by another — a ghost until reconnect (fixed at the 2026-09-30 review).
- A peer's fixed traits come from `ConnectionInfo.Appearance` (`PlayerAppearance`, set at world entry: the
  session keeps no `CharacterEntity`); level, job, HP/MP and status are read live. `max_mp` = current MP and
  `is_first_enter = 1`, like the local entry.
- **Broadcast to observers**: the equipment (`TS_SC_WEAR_INFO` 202, kept in `ConnectionInfo.WearFrame` at world
  entry and rebuilt at each equipment change, sent right after a peer's `ENTER`), HP/MP as **`TS_SC_HPMP`
  (509, 36 bytes)** — what the reference broadcasts (`Messages::BroadcastHPMPMessage`): the player keeps its
  `TS_SC_PROPERTY`, its observers get the 509 (`GameClient.SendVitalProperty`) —, the regeneration (516), the
  level (1002, `BroadcastLevelMsg`), the emotion (1201), local chat and ground items; sitting and PK mode (500,
  `SendActorStatus`, at entry as on change).
- **Combat is broadcast** (`docs/packet-specs/socle-diffusion-combat.md`): hits, skills, chases and monster
  deaths also go to the players who see the scene, **rebuilt for each one** with its own handle of the monster
  and its clock (`ObserverFrames`, `MonsterAiService.ToOtherWatchers`). A player's death is seen through the
  killing blow (`target_hp = 0`) and the 509: the client has no death packet.
- **Companions are broadcast** (`docs/packet-specs/socle-diffusion-compagnons.md`): the `ENTER` of the pet and
  the summons follows the master's, their `LEAVE` precedes it, and the pet's call, dismissal and walk go to the
  observers (`CompanionFrames`, global handle). Visibility reads `ActivePet` and `Summons` **without a lock** —
  the reverse of the pet's locking order would be a deadlock.
- **State icons are broadcast**: a player's states (505) and auras (407) to its observers, and when a peer enters a
  view (`CompanionFrames.States`); a monster's debuffs and buffs to the observers who see it, **and when the
  monster enters a view** (`docs/packet-specs/socle-etats-monstre-entree.md`): `MonsterSpawnService.Sync` follows the
  `ENTER` with one 505 per active state, with that client's handle, like the official `SendEnterMsg`
  (NGemity does nothing of it). The frames leave under `MonsterVisibilityLock` and **after** the handle is
  registered (`WorldObjectStreamer`, `onEntered`): a concurrent application finds the observer through that handle.
  Lock order `MonsterVisibilityLock` → `_stateLock`, never the reverse. An expired state the 500 ms tick
  has not removed yet is not announced (repository decision).
- **Out of scope**: a peer already walking (seen standing until its next frame).
  `BoothWatchService` still finds a booth's owner by scanning: the registry can replace it.
- Sheet, sources and caveats: `docs/packet-specs/socle-visibilite-joueurs.md`.

## NPC packets

NPCs use `TS_SC_ENTER` (`3`) with `type = 1`, `objType = 1`, a 38-byte creature payload and an 8-byte
randomized `npc_id`. The total packet is 72 bytes. The client resolves model, name and appearance from
that ID. Objects leaving the view receive `TS_SC_LEAVE` (`9`).

NPC interaction starts with `TS_CS_CONTACT (3002)`, an 11-byte packet containing the visible NPC
handle. `NpcDialogService` resolves that per-client handle back to the resource ID and sends
`TS_SC_DIALOG (3000)`. Epic 7.3 dialog fields are length-prefixed ASCII resource references; menu
entries use the original server format `TAB + label + TAB + trigger + TAB`. A selected choice returns
its trigger through `TS_CS_DIALOG (3001)`. Only a trigger advertised in the current dialog is accepted,
and it is resolved as a catalog lookup rather than executed as arbitrary Lua.

NPC visibility keeps synchronized ID-to-handle and handle-to-ID dictionaries, so contact resolution is
O(1) and cannot accept a handle outside the connection's visible set. The dialog service compiles
contact expressions and packet templates once at startup, then stores them in frozen dictionaries.
The interaction path only looks up the NPC/page, copies a template, writes the connection-specific
handle and sends it. Dialog state is cleared when its NPC leaves visibility.

`DevConsole/npc-dialogs.73.json` links 1,445 NPC resource IDs to their original contact functions and
contains 2,338 dialog definitions recovered from the server Lua. The local Arcadia database also has
the matching `ContactScript` values. See `docs/npc-dialogs.md` for the packet layout, catalog generation
and current action limitations.

**Which NPCs stand in the world is the official `onNPCData` rule** (`docs/packet-specs/socle-pnj-pays-periodes.md`,
`NpcSpawnRules`): an NPC's `local_flag` is an **exclusion** mask against `GameRules:LocalFlag` (1, Korea), bit 30 keeps
it off a live server (`GameRules:ServiceServer`) and bit 29 off a test one, and a periodic NPC only stands inside its
period (all of the data's periods ended by 2012). The 7.3 client's own `local_flag` (`npc-client-flags.json`, embedded,
`tools/export_npc_client_flags.py`) is OR-ed in: it retires the events the server table still enables, the 9.4-only event
rows above all. 406 of 1 182 NPCs stand. Before, every row spawned, events and `???????` names included. The Hidden Village
teleporters, the towns' teleporters to it, the Flea Market and every auctioneer run their official Lua in the NPC
sandbox (`show_auction_window` = `TS_SC_DIALOG` type 4, `is_premium` = state 9004 active).
The lak traders (1015, 2015, 3023, 4015, 6015, 7015, 7039, 11130) exchange lak for rupees there too, 250 each, 275 or 300
with Millionaire or Billionaire as main title; lak for Luna Chips (250 / 104 each, bags of 1 000), and ethereal stones
poured into the character's or sold empty (`socle-progression-monstres-quetes-titres.md`, *Marchands de lak*). In that sandbox
`delete_item` takes a joinable item from all its piles, since `find_item` counts them all.
**Seasonal events are closed unless `GameRules:Events` opens them** (`docs/packet-specs/socle-pnj-evenements.md`,
`NpcEvents`): the official Lua has no date, its operators added an event's menu entries for the event and took them out
after. An event's menu entry (`Trick_or_treat_2011` in 18 town NPCs) is left out of the menu, and an NPC whose contact
is an event's (the Halloween pumpkin spirits, the Easter dragon) is not placed, while its event has no open `MM-dd`
window; none is open by default. The list is `tools/export_npc_event_menus.py`'s, embedded.

## Monster packets and catalog

Monsters use the 73-byte monster variant of `TS_SC_ENTER`: `objType = 3`, the shared creature payload,
an 8-byte scrambled `monster_id` and `is_tamed = 0`. `monster_id` must be the actual
`MonsterResource.id`, never a name or location code. Packet `TS_CS_MONSTER_RECOGNIZE` (`517`) is valid
and needs no response while monsters are idle. Each monster carries a random `creatureInfo.face_direction`
(the `float` at offset 30, verified correct against `TS_CREATURE_STATUS` being a 4-byte `uint32`), set
once per instance from the factory's seeded `Random`. This client build appears to ignore the enter-packet
facing for idle monsters (setting `is_first_enter` made no difference), so they render facing the default
direction until they orient through movement; the field is kept for correctness and future clients.

`DevConsole/monster-spawns.73.json` currently contains 4,082 compatible areas, 40,566 instances and
2,638 distinct resource IDs. It is deserialized directly with `System.Text.Json`; do not add it to the
generic configuration provider because flattening the large arrays adds tens of seconds to startup.
The catalog is generated from the client's own NFS boxes and the Epic 7 `monster_respawn.lua`, filtered
against IDs decoded from the Epic 7.3 client `db_monster.rdb`. **A box is `raw × 42 + map index × 16128`**
(official `MapLoader::LoadRegionInfo`, `TILE_LENGTH`); the importer used `raw × 48`, which stretched every
box by 8/7 and put monsters on the trainee island's start points (`docs/world-spawning.md`). Rendering and streaming have been validated in game.
**The "Auto Trap" monsters are the official anti-bot traps** (rare ids below 310000 ending in 41/43/44/46/49, 3 907
instances): hitting one brings state 5997 for 24 h and `set_auto_user`. `MonsterSpawns:UseAutoTrap` is the official
`game.use_auto_trap` (default true, `appsettings.Dev.json` sets false), applied by `MonsterInstanceFactory.IsAutoTrap`.

## Targeting and action cancel

Pressing Escape sends `TS_CS_TARGETING` (`511`) with `target = 0` and `TS_CS_CANCEL_ACTION` (`150`),
each an 11-byte packet whose only payload is a 4-byte `ar_handle_t` (IDs valid for Epic < 9.6.3).
`TS_CS_TARGETING` sets `ConnectionInfo.TargetHandle` (the handle an attack or skill acts on;
`0` deselects and stops the current attack). `TS_CS_CANCEL_ACTION` stops the current attack. Neither
sends a response. `GameActionPackets` holds the pure offset parsers.

## Combat

Double-clicking a monster sends `TS_CS_ATTACK_REQUEST` (`100`, Epic < 9.6.3): `handle` @7 +
`target_handle` @11. The server drives auto-attack: `CombatService` runs a 100 ms `PeriodicTimer`
loop that swings at the player's attack interval, sending `TS_SC_ATTACK_EVENT` (`101`). **The swing is gated on
`CombatRange.InReach`** — the player's current position against the monster's — so a swing out of reach
holds and re-checks every 200 ms while the client walks the player in, rather than landing a hit from
across the view. **`CombatRange.MeleeReach` is the single real reach both directions share**: player
attacks used to have no range gate at all while monster attacks gated at a flat placeholder, and that
asymmetry read as an inconsistent attack range — a player could hit a monster that could not hit back.
The reach is now the reference's own value (see Monster AI): `(12 × attack_range) / 100` plus both body
radii, `size × 12 × scale` each. For Epic 7.3
(`version >= EPIC_7_3`) every `ATTACK_INFO` field is int32 and there is no `flag_padding`, so one
swing is 83 bytes (`ATTACK_INFO` = 61) and a `count = 0` `AEAA_EndAttack` is 22 bytes. **Each `ATTACK_INFO` carries
both actors' HP and MP after the hit** (`target_hp/mp` @37/@41, `attacker_hp/mp` @53/@57) and the client sets its
gauges from them: the two MP went out as 0, which emptied the player's MP gauge at every hit until the next
regeneration refilled it (`socle-combat-reel.md` §6). The client
plays the death animation when `target_hp` reaches 0; there is no `TS_SC_DEAD` in this version.

`MonsterWorldState` is the single source of mutable monster state: the shared `SpatialIndex`, current
HP and respawn deadlines (both sparse). `MonsterSpawnService` reads it and skips dead instances in
`Sync`; `CombatService` mutates it and re-streams a respawned monster to its last attacker. Access to
`ConnectionInfo.SpawnedMonsters` is guarded by `MonsterVisibilityLock` because the combat tick thread
and the client thread both touch it.

**Damage, hit, block, critical and cadence follow the official rules** (`docs/packet-specs/socle-combat-reel.md`).
`CombatFormulas.Resolve` is the one pure function behind the player's swing, the monster's swing and the
offensive skills: hit roll (`7 + max(10, 88 + 2 × level gap) × accuracy / avoid + bonus`, only against a
target with avoid), block then perfect block (physical, a target with a block chance), critical
(`× (1 + criticalPower / 100)`), the defence formula `level × 1.7 × max(1 − 0.4 def/atk, 0.3) +
atk × max(1 − 0.5 def/atk, 0.05)` and a ±5 % spread — the order `DamageCalculator::SimulateDamageCalculation`
draws them in. The interval is `100 / attackSpeed × 115` ticks (1.15 s at 100), carried in `attack_speed`/
`attack_delay` as milliseconds; `ATTACK_INFO.flag` (@8 of the record) carries miss/block/critical. Players
use `StatService.Compute(info)`; **a monster's stats are `MonsterCombatStats`**: its `stat_id`'s
`StatResource` row, the level seed and derived bonuses of `StatCalculator` (the official
`StructCreature::calcAttribute` has the same coefficients) and then its `MonsterResource` columns, built
once per resource at load. **Its max HP is `hp + 20 × level + 33 × vitality`, not the `hp` column**, which
is what `MonsterInstance.Hp` now holds. A monster's active states are folded into its stats on each hit.
`ICombatRandom` is the dice, scripted in the tests.

On death `CombatRewards.Roll` uses the instance's `MonsterRewardProfile`, frozen from its loaded
`MonsterResource` (including replacement resources and scripted reinforcements). `Exp`/`Jp` rates
scale the imported amounts. `Gold`/`ChaosDrop` rates scale the percent chances, with inclusive resource
bounds for amounts. Gold is an item of code 0 on the ground, capped at 1,000,000 per pile; it credits
the wallet only on pickup, sharing among party members within 400 units of the picker regardless of
item loot mode. EXP/JP and chaos share among eligible party members at death, **within 500 units of the corpse**
(an out-of-reach member keeps the denominator and takes nothing); EXP/JP lose `0.05 × (beneficiary level −
monster level)` per beneficiary (`MonsterRewardRules.ScaleForLevelGap`), and the gold, chaos **and item**
chances share one loot factor `max(1 − 0.2 × (gap − 10), 0)` over the party's highest level. Chaos respects
effective `MaxChaos` (**0 without a worn chaos necklace**, `500 × (level + 10 × enhance)` with one:
`IItemStatCatalog.GetChaosCapacity`, announced as the `max_chaos` property) and sends packed `TS_SC_GET_CHAOS` (213), then the `chaos` property (507); **the kill
sends no `TS_SC_GOLD_UPDATE`** (1001). Every ground drop of a monster, gold pile included, is announced by
`TM_SC_ITEM_DROP_INFO` (282) right before its `ENTER`.
`MonsterSpawns.UseSecondaryRewards` selects Exp2/Jp2 and alternate bounds (default false).
Progress is saved by `CharacterService.SaveProgressAsync` on disconnect and the existing save path;
there are no per-kill database writes. The PC bang bonus is the official one (ally +10 %, premium +120 % EXP/JP,
+10 % chaos, `GameRules`; `socle-progression-monstres-quetes-titres.md`). See `docs/packet-specs/socle-recompenses-monstres.md` (§15 for the merge of the two
implementations, MR #78 and Codex's).

Experience levels the character server-side. `LevelResource` (300 rows, columns `level`/`exp`, extracted
from the 9.4 Arcadia data into Postgres `LevelResources`) gives the cumulative exp threshold to advance
from each level. `CharacterExp` is cumulative and never reset; on each exp gain `LevelingService` runs
`LevelCurve.Resolve` (`while exp >= threshold[level]: level++`), so gaining enough for several levels at
once levels up several times. A level-up recomputes stats with `StatService`, sets HP/MP to the new
maximum, and sends `TS_SC_LEVEL_UPDATE` (`1002`), stat info and the hp/mp properties. There is no
client level-up packet; `TM_CS_QUERY` (`13`), which the client sends when its exp bar is full, is
consumed without a response because the server has already applied the level. The new level persists
through `CharacterService.SaveProgressAsync`. The exp curve is the 7.3 client's own (`DevConsole/level-curve.73.json`, `tools/export_client_exp.py` from `db_exp.rdb`, read by `LevelingService` over the 9.4 `LevelResources`, which differ from level 173 on), and the level cap is `GameRules:MaxLevel` (180).

Job level is server-driven too. The JLv-up button sends `TM_CS_JOB_LEVEL_UP` (`410`); the server spends
JP and raises `CharacterJobLevel` by one. The per-JLv JP cost is `LevelResource.JLvs[0]` (the `jp_0`
column, the first-job cost, small enough to fit `int`; `jp_1..jp_3` overflow `int` at higher levels and
are not imported). `LevelingService.ApplyJobLevelUp` uses the pure `JobLevelCurve.NextCost`, which
returns the cost for the current JLv or `0` when the tier is capped (`jp_0` drops to `0` around JLv 10).
JP is consumed, not a cumulative threshold. The response sequence mirrors the reference server: the exp
update carrying the new JP, the `job_level` property (`TS_SC_PROPERTY`, which the skill window reads to
refresh), then `TS_SC_RESULT` tagged with request 410 and the target handle as value (which triggers the
client-side flow; failures answer `NotEnoughJP` or `LimitMax`). Do not send `TS_SC_LEVEL_UPDATE` here.
**A JLv-up changes the base stats** through `JobLevelBonus`, so both `TS_SC_STAT_INFO` packets and the
`max_hp`/`max_mp` properties are sent **after** that result — appended rather than inserted, so the
sequence the client needs is untouched. Without them the stat window only caught up on the next world
entry: the JLv/stat dependency arrived with the stat work while this trigger kept its old sequence.
**Any change to what feeds the stats must revisit every trigger** (login, level-up, JLv-up,
equip/unequip, skill learn).
**The tier is the job depth** (the number of jobs left behind, `ConnectionInfo.PreviousJobs.Count`): the four
`jp_0..jp_3` columns come from `DevConsole/job-level-costs.73.json` (`tools/export_job_level_costs.py`, 64-bit —
`jp_3` overflows the database's `integer[]`), capped at JLv 10, 50, 50 and 50 — the 7.3 client's own `db_exp.rdb` (`tools/export_client_exp.py`, 2026-12-15; the 9.4 table went to 60). The job level persists through
`SaveProgressAsync`.

**Job change** (`docs/packet-specs/socle-changement-metier.md`): the official Epic 7 Lua (`NPC_JobChange.lua`,
`NPC_Tutorial.lua`) ported as `Game/Services/Jobs/` — dynamic dialog pages built by `JobChangeService` and shown by
`NpcDialogService`, menus hard-coded like the Lua (Lv/JLv 10/10, 50/40, then the master class at NPC 11555 with
147/49 and quest 3322), everything judged again at the commit, `ICharacterService.ChangeJobAsync`, then the
`job_N`/`jlv_N`/`job`/`job_level`/`job_depth` properties, the stats and a `@SCRIPT` chat line. **Talent skills, the master
class skill reset and the race change** (§8 of the sheet): a negative `need_jp` is a talent point cost
(`NotEnoughTP` 83, `ConnectionInfo.CharacterTalentPoint`); `SkillResetRules` ports `ResetSkill`/`ResetJob`/`SetRace`, and
a reset sends `TS_SC_SKILL_LIST` with `modification_type` 1 (`REFRESH`), the only way to take skills away on the client.

Skill learning is server-authoritative. Epic 7.3 sends `TM_CS_LEARN_SKILL` (`402`, 17 bytes) with the
character handle, skill id and requested level. `SkillCatalog` validates that the request advances by
exactly one level, belongs to the current job tree, satisfies character/JLv/skill prerequisites and
does not exceed the configured maximum. **The trees of the jobs left behind come first**, each with the job level
reached there, then the current tree (`SkillCatalog.EvaluateAcrossJobs`, `StructPlayer::IsLearnableSkill`). It then derives the JP cost from
`DevConsole/skill-catalog.73.json`; this immutable runtime index contains 1,320 job/skill definitions
for the 42 classic jobs and is generated from the Epic 7 `SkillTreeResource` (keyed by `job_id` at that
epic, no `JobResource` join) and `SkillJPResource` by `tools/export_skill_catalog.py`
(`tools/Export-SkillCatalog.ps1` is the former 9.4 SQL Server path, 1,339 definitions). The 19 lost are
9.4 additions — mostly Creature Taming (4003) offered to every job, which Epic 7 keeps to the summoner
lines.

JP and the learned level are committed together in Telecaster (`CharacterSkills`, unique on
character/skill) before runtime state changes. On success the client receives `TS_SC_EXP_UPDATE`
(`1003`) with the remaining JP, a one-record `TS_SC_SKILL_LIST` (`403`) and the result for request
`402`. Login sends the complete learned list through `403`, followed by the existing empty added-skill
marker `404`. The client only requests skills exposed by its own 7.3 resources. See `docs/skill-learning.md`.

The death sequence lets the client play its death animation: the killing swing is followed by
`TS_SC_STATUS_CHANGE` (`500`) with the dead flag (`1 << 8`), and the `TS_SC_LEAVE` that removes the
corpse is deferred by `DeathAnimationSeconds` (6 s) through a pending-leave list on the combat tick
rather than sent immediately. Item drops are a later milestone that will hook the same death branch.

## Item drops

On death `CombatService` calls `GroundItemService.DropForMonster`, which rolls the monster's table and
puts each result on the ground near the corpse. Resource gold uses `DropGoldForMonster`, independently
of item drop slots, and is credited through the ground pickup path.

`DevConsole/monster-drops.73.json` is the runtime catalog, from the **Epic 7 tables** (5,289 tables,
179 direct entries, 56,708 group-reference entries, 5,726 drop groups, 5,672 monsters), filtered against
the client's `db_item.rdb`: a slot whose item the client does not know is removed (1), and such a group
member (301) is written `ItemId 0`, **a blank share `MonsterDropCatalog` keeps** so that its weight drops
nothing instead of inflating the other members. The 9.4 export it replaced had 5,551 of its 5,767 direct
entries unknown to the client. It is loaded like the spawn catalog — read
with `System.Text.Json` in `Program.ConfigureMonsterDrops` and frozen by `MonsterDropCatalog` into a
`FrozenDictionary` keyed by monster id, so a kill never queries the database. Regenerate it with
`tools/export_monster_drops.py --client-items db_item.rdb` (`--source data/sqlserver/Arcadia` for the 9.4
export). Traps, all silent if you get them wrong:

- **`drop_percentage` is a probability in `[0, 1]`, not a percentage out of 100** (measured max exactly
  `1.00`). `DropRoll.Roll` compares `random.NextDouble()` against it directly.
- `MonsterDropTableResource.id` is a **monster id**, and `MonsterResource.drop_table_link_id` points at
  the monster that *owns* the table, so 107 and 108 both read 106's. The table also has a `sub_id`, so a
  monster's full table is **every row with that id across sub_ids**, ten slots each.
- **A negative `drop_item_id` is a reference to `DropGroupResource`, keyed by the negative id itself**,
  not junk — and it is where the drops actually live. **56,584 of the ~62,000 entries are group
  references** (only 5,800 are direct items), so filtering them out — which the first cut did — throws
  away ~91% of all drops and is exactly why monsters almost never dropped anything. A group is a weighted
  **pick exactly one**: its `drop_percentage` columns are the weights and sum to `1.00`. Groups nest (a
  group member can be another negative group ref, 6,022 of them), so resolution loops until a positive
  item falls out — the reference's `SelectItemIDFromDropGroup` inside `do … while (id < 0)`. Of the group
  ids a table reaches (incl. nested), 7 are empty/missing; a reference to one simply drops nothing.

The roll is **two-stage**, mirroring `Monster::procDropItem`: each slot rolls its own `drop_percentage`
independently (a monster can drop from several slots at once — 2,337 tables sum above 1, which rules out a
table-level pick-one); when a slot fires, a **positive** id drops that item with a rolled count, and a
**negative** id resolves its group by weight — once per rolled count, so a slot with `count = 6-20` drops
that many separate group picks. This is why a typical spawn monster now drops on **~78% of kills** at the
authentic rate, several items each (piles of low-value materials), rather than the ~2% the direct-only
catalog produced. The `ItemDrop` rate scales every chance (clamped at 1.0) and defaults to **1, the
authentic rate**; the `CreatureCardDrop` rate adds a factor to a slot whose direct item is a summon card
(see *Rates*). It replaced the `GroundItemService.DropChanceMultiplier` constant.

A ground item is `TS_SC_ENTER` with `type = ET_StaticObject (2)` and `objType = EOT_Item (2)`, 70 bytes:
the shared header through `objType`, then `code` as the 8-byte randomized `EncodedInt` (the `npc_id`
encoding), `count` as uint64, and a `pick_up_order` block of `drop_time` plus three player handles and
three party ids. The three slots are the three best contributing groups of the kill (a player alone by handle, a party by id), empty
for a raid boss's loot (`StructMonster::onDead`).

`TS_CS_TAKE_ITEM` (`204`, Epic < 9.6.3) is `taker_handle` @7 + `item_handle` @11, 15 bytes. Pickup checks
the official range (`GetPickableRange` 20 + half the taker's size = 26 units, from the taker's current position, the pet's
for a pet), claims the item with an `Interlocked` compare-exchange so a double request cannot
duplicate it, then adds it to the bag (the pile it joins, else a new row at `max(Idx) + 1`). The reply order is
`TS_SC_TAKE_ITEM_RESULT` (`210`: `item_handle` + `item_taker`, 15 bytes), then `TS_SC_LEAVE`, a one-record
`TS_SC_INVENTORY` and the result. **`210` is what plays the pick-up animation** — its `item_taker` tells
the client which actor to animate, which the generic `TS_SC_RESULT` cannot express, exactly like `287`
against `202` for equipment. It is sent before the `LEAVE` so the animation starts before the object
disappears. Items expire after `Rates:GroundItemLifetimeSeconds` (120 by default) through a 1 s tick.

`GroundItemService` deliberately does **not** depend on `NetworkService`: `NetworkService` already
injects the service, so taking the client list from it creates a DI cycle that only fails at runtime.
Each `GroundItem` holds its owning `GameClient` the same way `CombatService.PendingLeave` does, and takes
the player list from `IPlayerVisibilityService` instead. **A ground item is visible to every player within
the 540-unit view** (same handle for all; `ConnectionInfo.SpawnedGroundItems` under
`GroundItemVisibilityLock`, re-synced on move, region update, warp and world entry). **Who may take it is the
official `onTakeItem`** (`docs/packet-specs/socle-partage-objets-sol.md`): a monster's drop carries a
`pick_up_order` (slot 0 = the killer and their party), whose entitled players take at once and anybody else
from **30 s** (`GetPickupOrderTime(i)` = 3000 + 1000 × i ticks), refused `ACCESS_DENIED` (6) before; a quest item
stays its owner's; what a player drops has an **empty order**, anybody takes it at once. `drop_time` is the
instant of the fall, never of the send. The client's `SGameItem::IsPickable` (state 0-3 at 30/40/50 s) only
drives the **pet**: its master's loot past 30 s, anybody's past 50 s.

## Monster movement

Monsters visible to at least one player idle-wander: every 6-12 seconds they pick a random destination
75-150 units from their spawn point and walk there via `TS_SC_MOVE` (`8`, reused from the
player-move echo: `start_time` @7, `handle` @11, `tlayer` @15, `speed` @16, `count` @17, then
`tx/ty` floats). `MonsterMovementService` runs a 500 ms loop in two phases: it unions every client's
visible monster set, calls `MonsterWorldState.TryBeginWander` once per active instance to decide a
shared destination, then broadcasts the move to each client that sees it using that client's handle.
`MonsterWorldState` holds the mutable current position and next-move deadline; a respawned monster
returns to its origin. The `SpatialIndex` keeps culling on spawn positions (wander radius is far
smaller than the view range), while enter and move packets use the current position. Movement is timed
against the client clock: `ConnectionInfo.ClientClockOffset` is captured from each `TS_CS_MOVE_REQUEST`
and applied to `start_time` so the walk does not teleport. `AuthorizedGameClients` is a
`ConcurrentDictionary` so the movement thread can iterate it safely.

**Position is interpolated over time, not snapped.** `MonsterWorldState.BeginMove` records a move
(`start`, `dest`, `speed`, `startTick`) and `GetPosition` interpolates it with the exact reference math
(`MonsterMovement`, ported from `ArMoveVector::SetMove`/`Step`): a move takes `length × 30 / speed`
ar_time ticks and the position advances linearly. The server broadcasts `TS_SC_MOVE` with the **same**
start tick and speed it interpolates with, so its notion of where a monster is matches the animation the
client plays. It used to snap the stored position straight to the destination each 500 ms wander (and
each chase tick), so the server thought a monster had already arrived while the client was still
walking — which is what read as jittery, teleporting movement. `MoveOrder` is the returned
destination/speed/start-tick the caller broadcasts.

**Speed, obstacles and paths** (`docs/packet-specs/socle-deplacement-monstres.md`). A monster moves at its
`run_speed` (`MonsterCombatStats`, states included, floor 10) and the `TS_SC_MOVE` speed byte is
`move speed / 7` (`MonsterMovement.SpeedByte`): wander at that, chase × 1.00-1.09, return × 2. The world's
blocking polygons are the client's `.nfa` files, extracted to `DevConsole/Maps` by
`tools/Export-FieldProps --extract-maps` (git-ignored) and loaded by `WorldCollision` into `CollisionMap`
(own geometry and grid, not the legacy X2D code). Spawn points are redrawn out of obstacles (the spawn
areas brush them: 8.8 % of their points), a wander into or across an obstacle is refused, and a chase or a return goes around
through `PathFinder` (A* over a visibility graph; a monster inside an obstacle may walk out). A path travels
as a multi-waypoint `TS_SC_MOVE` and is interpolated leg by leg. `GameModule.LoadMaps` read `SkipLoading`
backwards and the map parsers were culture-sensitive: the maps had never loaded. **`MapService` reads the location,
script and event area files only, one map after the other (under 100 ms)**: it used to insert the `.nfa` obstacles a
second time into two quadtrees nothing read, about 30 of the server's 40 startup seconds, while `WorldCollision` loads
them in under 100 ms; its parallel loading also raced on the shared region and script lists.

## Monster AI

Monsters fight back and hunt. `MonsterAiService` runs a 300 ms loop like `MonsterMovementService`
(it holds `NetworkService` only for the client list, never reaches back into it): acquire, then act on
every monster in combat. The pure decisions live in `MonsterAiRules` (`Idle`/`Acquire`/`Chase`/
`Attack`/`Drop`), which is what the tests exercise; the service is the I/O shell.

- **Retaliation**: when a player's swing lands without killing, `CombatService.ApplyDamage` calls
  `MonsterWorldState.SetAggro(instanceId, client)`. **Every** monster retaliates, aggressive or not — except the
  `fight_type`s `StructMonster::IsAttackable` refuses (`MonsterFightType`: traps such as the towns' 150 training
  scarecrows, auto traps, environment objects, connectors, runaways, immortal dummies), and those it calls immovable
  never wander, chase or walk home (`docs/world-spawning.md`, *Training grounds*).
- **Aggro on sight**: a monster with `FirstAttack` (the `f_fisrt_attack` column — a frozen source typo
  — set on 5 478 of 8 164) and no target takes a player it is streamed to and within `visibleRange`.
- **Chase**: while the target is beyond the melee reach and the monster is within `chaseRange` of home,
  it steps toward the player via `TS_SC_MOVE` (`8`), the same echo wander uses; an aggro'd monster
  **does not idle-wander** (`TryBeginWander` skips it). A new chase move is only issued when the desired
  destination has drifted past `ChaseReissueThreshold` from the one already in flight — otherwise the
  client would get a fresh move every 300 ms tick and stutter.
- **Attack**: within the melee reach and off cooldown, `TS_SC_ATTACK_EVENT` (`101`) with the monster as
  attacker and the player as target, rolled by `ICombatService.RollMonsterHit` against the player's
  stats (the real rule, see *Combat*), at the monster's own attack interval, landing through
  `ICombatService.DamagePlayer` — the one place a monster's damage reaches a player, which on the killing hit
  applies the official death penalty (`LevelingService.ApplyDeathPenalty`, `socle-perte-experience.md`:
  `need(level) × (0.15 / (level − 1) + 0.0005)`, a level can be lost). **Before swinging, the monster rolls its
  skills** (see *Monster skills*); the first one that comes up replaces the swing. HP can reach 0: that is the player's death (see *Death and respawn of the player
  character*), and a monster drops a target at 0 HP. **A monster stands still to attack**: if a chase move is still in flight when it strikes, `StopMove`
  freezes it at its current position and a `TS_SC_MOVE` stop is sent, so it does not slide through the
  swing (the reference's `SetMove(current, current, speed 0)` before `Attack`). The player is planted
  the same way — `CombatService` sends a stop-move for the player when a swing lands, only ever in
  reach where the client has already stopped them, so it reinforces rather than fights the client.
- **Drop**: the target leaves view or pulls the monster past `chaseRange` from home → aggro clears and
  the monster **walks back to the position it held when it acquired, at twice the chase speed**, as one
  uninterrupted move — `ReturnHome` flags it and idle wander is suppressed until it arrives, otherwise a
  fresh wander destination hijacks the return the instant the target drops (which read as the monster
  not really going home). `SetAggro` records the return position; `TryGetAggroHome` returns it. `Kill`
  clears aggro (a corpse chases nothing); disconnect and warp call `ICombatService.DropAggro(client)` so
  nothing chases a ghost.

**The aggro target lives in `MonsterWorldState`** next to HP/respawn/states, sparse like they are, so
it is the single source of mutable monster state and the movement/AI/combat threads share one lock.
A monster's handle differs per client, so the attack and move packets use *that client's*
`SpawnedMonsters` handle. The aggro target is the top of a **hate list** (`AddHate`, official
`addHate`/`GetHatePoint`): a swing is worth its damage, a skill `hate_mod`/`hate_basic`/`hate_per_skl`, and
`DropTarget` falls back to the next hater before the monster goes home (`socle-haine.md`).

**The ranges are scaled, and the scale is not uniform** — the same trap as `cast_range`.
`MonsterAiRules` ports the reference: **chase range is `12 × chase_range`** (`Monster::GetChaseRange`,
so 100 → 1200 world units), visible range reuses `12 ×` (the reference's aggro path is an empty stub),
clamped to the client view. **Attack range is the reference's real value**, in `CombatRange.MeleeReach`:
`(12 × attack_range) / 100` (`Unit::GetRealAttackRange`) plus both body radii, where a unit's size is
`size × 12 × scale` (`Object::GetUnitSize`) and the player uses the default `1 × 12 × 1 = 12`. The
body-size term dominates the tiny weapon term, so a small monster reaches ~12 units and a big one
(`size` up to 12.45, `scale` up to 7) hundreds — **big monsters really do hit from farther**. The same
per-monster reach gates both the monster's attack and the player's swing, keeping them symmetric.
**Group aggro is the official one** (`docs/packet-specs/socle-aggro-groupe.md`): a monster with
`f_group_first_attack` that takes a player on sight gives it to the monsters of its `monster_group` the player
sees, within its sight range (`MonsterWorldState.RallyGroup`); a retaliation rallies nobody.

`CharacterMaxHp` was added to `ConnectionInfo` next to `CharacterHp`, seeded at the same two points HP
is set to max (login and level-up); the former test damage read it, the real rule reads the stats. The AI columns were NOT NULL
literals until `tools/Import-MonsterResourceColumns.ps1` backfilled `FirstAttack`, `GroupFirstAttack`,
`VisibleRange`, `ChaseRange`, `AttackRange`, `RunSpeed`, `Size` and `Scale` from the 9.4 source — the
same import trap the skill columns hit. See `docs/superpowers/specs/2026-07-17-monster-ai-design.md`.

## Monster skills

`docs/packet-specs/socle-competences-monstres.md`. `MonsterResource.monster_skill_link_id` keys
`MonsterSkillResource`, exported to `DevConsole/monster-skills.73.json` (`tools/export_monster_skills.py`,
entries, including zero-probability Lua slots, in `id, sub_id` order) and joined to `SkillResources` by
`MonsterSkillCatalog` at startup. **The pick is the official one** (`StructMonster::AI_processAttack`): when
the monster may attack, each entry in order draws 0..9999 and is cast when `probability × 10000` exceeds it;
a skill on cooldown moves on, and the first cast **replaces the swing**. A skill whose `is_harmful` is clear
lands on the monster itself. Modelled: single-target damage 101/30001 (physical) and 201/231 (magic) through
`ICombatService.RollMonsterHit` — the swing's rule with the skill's hit and critical bonuses —, states
301/302 (harmful: on the player through `ISkillCastService.ApplyState`; otherwise on the monster, whose stats
read them) and the self heal 501. The region families (111, 113, 261, 262, 30013…), multi-hit effects,
timed ground damage and Lua trigger conditions/casts/states are implemented; the export now retains
1,067 slots and 784 triggers. See `socle-competences-zone-multi-coups.md` for coverage and remaining limits.

## Combat mechanics, casting, hate and death (2026-10-02)

Ported from the official server (`CaptainHerlockServer.exe` 2012-11 and its symbols), one sheet each:

- `socle-mecaniques-combat.md`: `Game/Services/Combat/AttackMechanics.cs` — double attack (state effect 21),
  dual wield (`LeftHandItem`), bow aim then shoot with an arrow spent, additional damage (22/23), mana shield
  (49) and reflections (43/44), all inside `CombatService.ProcessSwing`/`DamagePlayer`. **`attack_range` is
  ×100 at load** (`ItemStatCatalog.GetAttackRange`) and the player's reach is now its weapon's
  (`CombatRange.PlayerReach`): the factor was missing, which made every monster a melee one.
- `socle-lancer-competences.md`: `Game/Services/Casting/` — `CastRules.InRange` (body to body, `12 ×
  cast_range`, ×1.2 or ×1.5 on a moving target, -1 = weapon), state landing rolls, `StateStacking` (refusal
  `9`), the pending cast (`PendingCast`, 50 ms tick) with Escape cancel, damage pushback by `casting_level`
  and interrupting states. **Every damage family goes through the same pending cast**, the area and
  multi-hit ones included: their fires start in `CastDamageSequence` once the delay is over.
- `socle-haine.md`: hate list (see Monster AI). `socle-vitesse-echo.md`: the echoed speed byte is ÷ 7.
- `socle-mort-joueur.md`: retained loss (`DeathExpLoss`), potions 114, resurrection by another player
  (`SkillCastKind.Resurrection`, `HIT_REBIRTH` 23), drops on a PK server only, and **not elsewhere by decision** (2026-12-15,
  comment in `DeathDropService`). `GameRules` options.
- `socle-competition-joueurs.md` §10: the duel and player versus player swings.

Kill experience and the death penalty both take `ConnectionInfo.ProgressLock`.

## Equipment

Both directions are wired, parsed by `GameActionPackets` and served by `EquipmentService`, which mirrors
the reference `WorldSession::onPutOnItem` / `onPutOffItem`.

`TS_CS_PUTON_ITEM` (`200`, Epic < 9.6.3) is 16 bytes: `position` (int8 @7), `item_handle` (uint32 @8),
`target_handle` (uint32 @12). `TS_CS_PUTOFF_ITEM` (`201`) is 12 bytes: `position` (int8 @7),
`target_handle` (uint32 @8). A `target_handle` that is neither `0` nor the character handle is one of the
character's summons: `GameClient` routes it to `CreatureService` (see *Summon equipment* below; not
`EquipmentService`, which cannot depend on the creatures without a DI cycle). `position` is a raw client byte,
so it is bounds-checked against the 24 wear slots — or the spare slots 24..27, see *Spare set* below — before
it reaches the database; an out-of-range slot answers
`InvalidArgument` rather than persisting a `WearInfo` that `TS_SC_WEAR_INFO` would then skip, which would
strand the item outside both the bag and the model.

`CharacterService.EquipItemAsync` loads the character with its items, resolves the item by handle
(`(uint)ItemEntity.Id`), clears any item already worn at the target slot (the displaced item returns to
the bag), assigns `WearInfo` and persists both changes in one `SaveChangesAsync`. It returns an
`EquipItemResult` carrying the outcome, the character and the equipped/displaced entities.
`UnequipItemAsync` is the mirror and returns the cleared `ItemEntity`. An unknown handle answers
`AccessDenied`, an item already worn `NotActable`, an empty slot `NotExist`.

The client needs two different packets, and sending only one leaves half the UI stale:
`TS_SC_ITEM_WEAR_INFO` (`287`, 22 bytes: `item_handle` @7, `wear_position` int16 @11, `target_handle`
@13, `enhance` int32 @17, `elemental_effect_type` @21) updates the **inventory** record, while
`TS_SC_WEAR_INFO` (`202`) rebuilds the **3D model**. `TS_SC_WEAR_INFO` only indexes slot to item code and
never references the inventory item, so without `287` the item stays visually equipped in the bag until
relog. The response order is: `TS_SC_ITEM_WEAR_INFO` for the displaced item (equip only), then for the
affected item, stat info, `TS_SC_RESULT` tagged with the request id, and finally the refreshed
`TS_SC_WEAR_INFO` (a cleared slot falls back to the base body model through `InjectBaseModelIfEmpty`).

**Wear requirements** (`docs/packet-specs/socle-exigences-equipement.md`, official
`StructCreature::TranslateWearPosition` `0x140080e40`): before `EquipItemAsync`, both 200 and 281 refuse with
`NotActable` (5) an item whose `wear_type` is -1, whose floor `max(rank floor, use_min_level)` exceeds the
character level, or whose `use_max_level` (0 = none) is below it. The rank floors are the official server's
`{0, 0, 20, 50, 80, 100, 120, 150, 170}` (NGemity says 180 at rank 8). The official compares with
`max(level, expert level)`; no expert level exists here, so the character level alone decides. Race, class
and job depth are **allow-lists** in the official (`ItemBase::nLimit`, `job_depth`). They are now checked
on both paths using `ItemWearFields`: repository race bits Deva/Asura/Gaia = 1/2/4, class bits
fighter/hunter/magician/summoner = 1024/2048/4096/8192, and the item's depth mask tested with
`1 << depth index` like the official. Zero allows nobody. **Whether `JobResources.JobDepth` holds the index
0..3 (the 9.4 export) or a bit 1/2/4/8 is not established**: `JobDepths` reads the encoding from the whole
table (a 0 or 3 is an index, a 4 or 8 a bit) for the equipment and quest gates alike.
`EquipmentService` caches class/depth from `IJobResourceRepository.GetWearFields`, resolving the current
job (100/200/300 for job 0 by race); an unknown job refuses the equip. Class is never guessed from job ID
digits. `tools/import_epic7.py` converts all seven `limit_*` columns into the existing masks.
The embedded Arcadia migration `BackfillItemWearRestrictions` corrects 29,647 Epic 7 item IDs at startup;
it preserves other columns and IDs outside the dump. See §11 of the equipment requirements sheet.

**Spare set and swap** (`223-swap-equip.md` §11): positions 24..27 (`WEAR_SPARE_*`) take an item of their main
twin (0, 1, 22, 23) unjudged and give **no stats**; `TM_CS_SWAP_EQUIP` (223) exchanges the main and spare sets,
judging each spare item that comes to a main slot — one that fails goes back to the bag unworn and the rest of the
swap happens, as the official `onSwapEquip` (decision of 2026-12-15; it used to refuse the whole swap). **World entry judges the worn items again** (`DB_Login::readEquipItemList`,
`EquipmentService.RevalidateWornItemsAsync`, before the stats): a main slot taken twice or an item whose
requirements fail goes back to the bag, in base too.

Equipping recomputes the stats and refreshes the cached item effects, the equipped weapon class and the
passive effects on `ConnectionInfo` — a weapon change turns the gated masteries on and off, so all three
are re-seeded together. The `max_hp`/`max_mp` properties travel with the two stat packets here too. See
Character stats and Passive skills above.

## Character stats

Stats are computed server-side by the pure `StatCalculator`, ported from `rzgame`'s
`Character::updateStats` and `StatBase.cpp` (in the local rzu clone). **Base stats come from the job,
not the race, and grow with job level, not character level**; character level drives the advanced
stats:

```
job -> JobResource.stat_id -> StatResource            = base str/vit/dex/agi/int/men/luk
     + JobLevelBonus over the current and previous jobs
level -> seeds the 34 advanced stats (attack=level, attackSpeed=100, moveSpeed=120, ...)
     + worn item passives
     + stat-derived bonuses (attack += 2.8*str, defence += 1.6*vit, maxHp += 33*vit, ...)
```

`JobLevelBonus` splits the job level into **chunks of 20** (0-19, 20-39, 40+), the last chunk absorbing
the remainder, and the bonus is `sum(chunk[i] * perLevel[i]) + default`. **The per-level values are
`decimal(10,3)`, not integers** (0.34 to 5.88; a typical first job is 0.5 str per JLv). rzgame declares
them `int32_t`, which against this 9.4 schema truncates every bonus to zero — its struct targets another
data version. The same applies to its column names: the real schema has `stati_id` and `avable_job_0..3`,
typos frozen into the shipped tables.

**Two `rzgame` bugs are deliberately not reproduced.** It assigns `statBase = stats` *before* adding the
derived bonuses and then adds them to a discarded copy, so the packet it sends omits every derived
bonus. `nAccuracyLeft` is downstream of the same snapshot; we take the evident intent and mirror the
main hand (`AccuracyLeft = AccuracyRight`).

`TS_SC_STAT_INFO` (`1000`) is 96 bytes: handle, 8 int16 base fields, **34 int16 attributes** and a
`type` byte. Every attribute is int16 at Epic 7.3 — the int32 widenings all start at 9.3 or later. Two
ordering traps: `nMaxWeight` sits **after `nAttackRange`** (the earlier slot in the rzu macro is gated
`>= EPIC_9_7_0`), and the `unknown` field before `nAttackSpeed` is `>= EPIC_9_7_0` and absent.
**The client expects two packets**: `SIT_Total` (0) and `SIT_ByItem` (1), the latter carrying the worn
item contribution alone — that is what feeds the bonus column. Sending only the total leaves it empty.

Equipment passives come from `ItemResource.base_type[4]`/`opt_type[4]` with their `var1`/`var2`. Only
worn items (`WearInfo != None`) contribute. `base_type` on wearables is entirely `ItemEffectPassive`;
`opt_type` is a **mixed space** — on a consumable it holds `ItemEffectInstant` use-effects (IncHp,
AddState, SummonPet), on equipment extra passives — so only values resolving to a known
`ItemEffectPassive` are applied and everything else is ignored.

`IncParameterA` (96) and `AmpParameterA` (98) are the dominant opt effects on equipment (9 811
occurrences): **`var1` is a bitmask of target parameters and `var2` the amount**, `Inc` flat and `Amp` a
percentage (`tooltip_state_7153` is `"#@bitset_text@# #@value@#"`, `7154` the same with `%`). The bit
table is `StringResource_EN.tooltip_bitset_7101..7152`: **bit `n` maps to entry `7101 + n`** — bits 0-6
are Strength, Vitality, **Agility, Dexterity** (that order), Int., Wisdom, Luck, then P.Atk, M.Atk,
P.Def, M.Def, Atk Spd, Cast Spd, Mov. Spd, Accuracy, M. Acc, Critical Rate, Block Per., Block Def.,
Evasion, M. Res., MAX HP, MAX MP, MAX SP, HP/MP Recov., SP Recov., HP/MP Regen., Max. Wt., then the
resistances. Bits 26, 30 and 31 have no Epic 7.3 field and resolve to nothing.

**That mapping is validated by the data, not assumed**: every multi-bit mask in the 9.4 tables is
coherent under it — `63` is the six stats without Luck (the 1 328 "+N all stats" items), `384` is
P.Atk+M.Atk, `1536` P.Def+M.Def, `50331648` HP+MP Recov., `402653184` HP+MP Regen., `65536` Critical
Rate alone with var2 in 1..15. Confirmed end to end in game data: item 101221 decodes to
`AttackPointRight=77, AttackSpeed=-5, Critical=2`.

`ParameterB` (97/99) decodes **elemental resistance bits 0..6** (neutral, fire, water, wind, earth,
light, dark), from the official `StructMisc.h` flags. Other B bits remain undecoded; the imported data
also contains late-9.4 accessories with bit-28 masks, unlikely to exist in the 7.3 client.
See `docs/packet-specs/socle-resistances-elementaires.md` for the resistance rule and verification. **The damage
reduction is the official integer division** (`GetElementalResist(element) / 300` on an `int`: nothing under 300 points,
the whole hit absorbed from 300 to 599), the official server's own known bug reproduced by decision of 2026-12-15
(`CombatFormulas.ResistedDamage`).

`StatCatalog` (job/stat reference data) and `ItemStatCatalog` (item id -> precomputed effect list) are
frozen at startup like `ItemSortCatalog`, so a stat computation never queries the database.
`ConnectionInfo` caches the previous jobs and the resolved worn-item effects, seeded at login and
refreshed on equip/unequip, which is what lets `LevelingService` recompute from the connection alone.
The current job level stays out of that cache so a JLv-up cannot desynchronise it.

**HP/MP are set to the maximum on world entry.** The max formula changed, so a stored value can exceed
it; this discards nothing because current HP is never persisted during play (`SaveProgressAsync` writes
exp, jp, gold, chaos and level, never `Hp`), leaving `Characters.Hp` stale from character creation.

Data lives in Postgres `Arcadia`: `StatResources` (3 899), `JobResources` (42), `JobLevelBonuses` (42),
and the `ItemResources` effect arrays (17 823 rows with a base effect, 12 635 with an opt effect). All
were imported from the 9.4 SQL Server. `ItemResourceEntity` used to declare `BaseValues`/`OptValues` as
`decimal[,]`, a multidimensional array Npgsql does not map — which is why those columns were empty; they
are now flat `BaseVar1`/`BaseVar2`/`OptVar1`/`OptVar2`.

## Passive skills

Passive skills contribute to the stats, resolved at world entry and refreshed when a skill is learned.
They reuse the stat machinery entirely: `StatBlock.Add`/`Amplify` and `StatCalculator` are unchanged, and
`StatEffect` (formerly `ItemStatEffect`) carries item and passive contributions alike.

```
learned skill -> SkillResource.effect_type + var1..var20
              -> pair (base, perLevel) per slot, the slot's stat fixed by the effect type
              -> StatBlock
amount = base + perLevel * skillLevel
```

**`SkillResource.var1..var20` are ten `(base, perLevel)` pairs, and the pair index selects the stat**,
which the effect type determines. Proven by the tooltips: Body Training is `IncreaseHpMp` with pair 1 =
`(0, 30)` and reads "Maximum HP increases"; Defense Training is `IncreaseBaseAttribute` with pair 1 =
`(0, 3)` and reads "Defense power increases", while Mind Defense is the same effect type with **pair 2** =
`(0, 3)` and reads "Increases magic defense power". `Creature HP Expansion` (pair 1) against
`Creature MP Expansion` (pair 2) shows the same slot split independently.

Supported effect types (`SkillPassiveCatalog.SlotTargets`), deliberately only the proven ones:

| effect type | pair 1 | pair 2 |
|---|---|---|
| `WeaponMastery` (10001) | P. Atk | P. Atk Speed |
| `IncreaseHpMp` (10021) | MAX HP | MAX MP |

**`IncreaseBaseAttribute` (10008), `IncreaseExtensionAttribute` (10009) and `AmplifyBaseAttribute` (10011) are not
pairs**: the official `CalculateStat.cpp:681-765` reads ten single values, `var[i] × level` — 10008 and 10011 onto
P.Atk, P.Def, M.Atk, M.Def, Atk Spd, Mov Spd, Accuracy, M.Acc, Avoid, M.Avoid (10011 as `m_AttributeAmplifier`
ratios), 10009 onto HP/MP regeneration (% and points), Block chance and defence, Critical rate and power, Cast speed
and Cool time speed (subtracted). The pair reading of 10008 matched Defense/Mind Defense Training by luck and misread
19 rows (2026-10-05, `socle-passifs-combat-recharge-bouclier.md` §2).

`WeaponMastery`'s **pair 2 is the attack speed**, proven three times with distinct values: Fighter's
Combat Skill has `var3 = 5` and reads "Lv 1 also increases P. Atk. Spd. **by 5**", Archery Practice has
`var3 = 15` and reads "**by 15**", and Sword Mastery pairs `(0, 1)` with "increases your physical attack
**and attack speed**". A `(base, 0)` pair is therefore a flat bonus that does not scale with the level,
which is what "Lv 1 also increases" means.

**The weapon gate is uniform across every effect type, not a `WeaponMastery` special case.** A passive
applies when `vf_is_not_need_weapon` is set **or** the equipped main-hand weapon matches one of its
`vf_*` flags. That rule is what the data describes rather than an inference: all 81
`IncreaseBaseAttribute` and all 15 `IncreaseHpMp` skills carry `vf_is_not_need_weapon = 1` and zero
weapon bits, so Body Training and Defense Training are unconditional *because the data says so*, not
because they are exempt. `WeaponMastery` is simply the only effect type that uses the other branch: 5 of
its 21 skills are unconditional (Offense Training among them) and 16 are gated.

`SkillWeaponGate` owns the mapping from `ItemResource.class` (`ItemType`) to `SkillWeaponFlag`, and
`ConnectionInfo.EquippedWeapon` holds the main-hand class (`ItemWearType.Weapon`), seeded at login and
refreshed on equip/unequip. **`vf_axe` is the two-handed axe**: there are three axe flags for the three
axe `ItemType`s, exactly as `vf_spear` maps to `TwohandSpear`. Confirmed by the tooltips — Fighter's
Combat Skill flags swords plus all three axes and reads "equipped **swords and axe**", while Kahuna's
flags axes plus staves and reads "equipped **staff and axe**". `vf_shield_only` is `SkillWeaponFlag.Shield`: a passive
that needs a weapon and is usable with a shield needs a **shield (class 210) in the shield slot**, whatever the weapon
(`applyStatByPassiveSkill`, `IsWearShield`; `ConnectionInfo.WearsShield`). Shield Mastery (1211) is that case.
`DoubleSword`, `DoubleAxe` and `DoubleDagger` have **no items at all** in the 9.4 data, so those flags
can never match.

**Equipping a weapon changes the passives, so equip/unequip is a stat trigger like any other.**
`EquipmentService.SendStatInfo` calls `StatService.Seed`, which re-resolves the weapon, the item effects
and the passives together — do not split them.

**Both stat packets and the `max_hp`/`max_mp` properties are sent on every refresh.** `MAX HP` does not
travel in `TS_SC_STAT_INFO` — it is a property — so a passive raising it stays invisible until the next
world entry if only the stat block is resent, while a passive raising Defence updates immediately. That
asymmetry is what the learn, JLv-up and equip paths each got wrong in turn.

**This data is a minefield and three obvious readings are wrong.**

**`is_passive` does not mark a passive skill.** The real passives (Body Training, the masteries) have
`is_passive = 0`. The 1,192 skills with `is_passive = 1` and a state are mostly timed debuffs applied to a
target, and the ones that look permanent are **toggle auras** (`effect_type = 701 = ToggleAura`,
`is_toggle = 1`): Power Support, Agile Style, Aura of Inspiration. **An aura must not contribute until the
player switches it on**, which nothing tracks yet — `SkillResourceRepository` filters `!IsToggle` for
exactly this reason. Do not reintroduce them through the state path.

**There are two homonymous `effect_type` columns with different value spaces.**
`SkillResource.effect_type` is the `SkillEffectType` enum (701 ToggleAura, 10001 WeaponMastery, 10021
IncreaseHpMp, 30001+ damage, 32001+ on-hit triggers) — **this is the one that drives passives**.
`StateResource.effect_type` is a different space where 1 is a flat add and 2 a percentage. Reading the
repo's `SkillEffectType` against the state column makes `ParameterInc = 3` look wrong; it is not, it
simply describes the other column.

**`state_second = -1` marks a permanent state**, not `0` (which returns Fear, Poisoned, Stun — monster
status effects). That matters for the buff slice, not here.

Of the 608 player skills in the 7.3 catalog, 273 carry a `effect_type >= 10000`, but only **37 are stat
passives** (the other 34 have `var1 >= 1000`, a state id — they apply a state on hit). Of those 37:

- **`WeaponMastery` (10001) — all 21 are supported**, the 5 unconditional ones and the 16 gated on the
  equipped weapon, see above. Three of the 5 unconditional ones (Natural Sorcery twice, Magical Training
  Mastery) have all-zero vars and so resolve to nothing.
- **`IncreaseExtensionAttribute` (10009)**: Shield Mastery (1211, block +1 × level with a shield) and the creatures'
  regeneration passives.
- **`AmplifyBaseAttribute` (10011)**: Avoidance Expert (1221, avoid +2 % × level). Its vars were zero in the 9.4
  import; the Epic 7 import filled them.
- `IncreaseSummonHpMpSp`/`AmplifySummonHpMpSp` (10031/10032) are the master's and reach **its summons**
  (`ResolveForSummon`: max HP, MP, SP, HP/MP regeneration), refreshed when the master learns one.
  `HuntingTraining` (10013) is **a summon's own** passive: damage dealt to and taken from a creature type
  (`CreatureExpertise`, monster `grp` → `MonsterInstance.CreatureGroup`), applied to the raw damage.
- `IncSkillCoolTimeOn*` (10063-10070) are event triggers on the combat procs (`Combat/CooldownProcs`): the owner's
  cooling skills gain or lose seconds, then a 403. `IncSkillCoolTimeOnSkillOfId` (32281) is the same proc fired when
  one of its listed skills (`var11..13`) lands: `NotifyHit(..., skillId)`.

`SkillPassiveCatalog` is frozen at startup like every other catalog. **117 skill rows** carry a supported
effect type (101 unconditional plus the 16 weapon-gated masteries), and it holds the **87** whose vars are
not all zero; an unsupported effect type resolves to nothing.
`ConnectionInfo.PassiveEffects` sits next to `ItemEffects` and `EquippedWeapon`, seeded at login, rebuilt
by `StatService.RefreshPassives` on learn and by `Seed` on equip/unequip, which is why a new passive or a
newly drawn weapon shows without a relog.

**The 17 `vf_*` columns were imported after the fact**, and until then every one of them read `false` for
all 2,689 skills — they were NOT NULL literals from the partial insert, exactly like
`UseWithWeaponNotRequired` before it. `vf_shield_only` was imported alongside the rest for that reason
even though nothing reads it yet.

**That trap cost four rounds before it was fixed at the root.** An audit of every scalar column found that
only `Id`, `IsValid`, `EffectType`, `IsPassive`, `StateId`, `StateSecond`, `StateLevelBase`,
`StateLevelPerSkill` and `Values` held real data; every cost, delay, target, range and flag was a literal.
The fourth casualty was a scope decision: "none of the 111 buffs are harmful" came from querying
`IsHarmful` — an empty column — and once imported, **22 of them are harmful**. `IsToggle` was empty too,
so the `!IsToggle` filter documented above as the guard against toggle auras **protected nothing**; the
effect-type allowlist was always the real guard.

`tools/Import-SkillResourceColumns.ps1` now imports **every mappable scalar column in one pass** (96 of
them), deriving EF property → source column by introspection and refusing to run if a required column is
unmapped. It reads the CSV export (see *Source data*), not SQL Server. **`UseOnCharacter` and
`UseOnMonster` were listed as "absent from the source" and read `false` for every skill**: they are
`tf_avatar` and `tf_monster`, now overridden — the same trap one more time, and the flag that tells the
Resurrection Scroll's 6001 (a character) from the creature scroll's 6013 (summons only). Two traps it encodes: **a nullable column here is always a foreign key id where `0` means
"none"** and must be written `NULL` (no `StateResource` has id 0); and **`TextId`/`TooltipId`/
`DescriptionId` cannot be imported at all** because they reference the empty `StringResources`. Prefer
extending that script over hand-patching the next column.

**`SIT_ByItem` stays the item contribution only** — a passive is not an item.

**Mace Mastery (21118) is a documented gap.** Its tooltip promises "physical **and magical** attack" but
its only non-zero vars are `var2 = 30` (pair 1, attack) and an isolated `var8 = 120` — no mastery reads
pair 4, and +120 magic attack per level is implausible next to +30 attack. It gets its attack bonus and
no magic attack. Do not guess a stat for pair 4 without a second skill to cross-check it against.

Data: `SkillResources` (2,689) and `StateResources` (1,949) imported from the 9.4 SQL Server into tables
that existed but were empty. `SkillResources.Values` holds `var1..var20`. **`SkillResources.StateId` is a
foreign key to `StateResources`, so states must be imported first** (no orphans exist). `SkillResources`
has 90 NOT NULL columns with no default, so a partial insert must supply literals — generate that list by
introspection rather than by hand. `StateResources` is imported and unused today; it is what the timed
buff/aura slice will need.

## Skill casting

Six castable families, all through `SkillCastService` and one `SkillCastKind` dispatch. **`SkillService`
*learns* a skill, `SkillCastService` *casts* it** — the latter was called `BuffService` while buffs were
all it did, which stopped being true. `BuffCatalog` classifies every skill once at startup, so the cast
path switches on an enum instead of re-deriving effect types per request; its `default` branch logs
rather than falling back to buff behaviour, so a future kind cannot be silently mishandled. Specs: `docs/superpowers/specs/2026-07-16-buff-casting-design.md`,
`2026-07-17-auras-heals-debuffs-design.md` and `2026-07-17-offensive-skills-design.md`.

| kind | effect_type | target | what it does |
|---|---|---|---|
| `Buff` | 301, 302, `!is_harmful` | player, party, region, summons | timed states on eligible targets |
| `Aura` | 701, 702 | any | untimed state, toggled off by recasting |
| `Heal` | 501, 505, 508, 521 | player, party, region, summons | HP or HP/MP, caster magic and each target's maxima |
| `Debuff` | 301, 302, `is_harmful` | 1 (`Target`) | timed state on a visible monster |
| `PhysicalAttack` | 30001 | 1 (`Target`) | damages a visible monster |
| `MagicAttack` | 231 | 1 (`Target`) | same, tagged `SHT_MAGIC_DAMAGE` |

The cast sequence is the same for all six: `ST_Casting` (mp cost + cast delay) → the effect → `ST_Fire`
→ `ST_Complete` → `TS_SC_SKILL_LIST` for the cooldown. Only a buff or an aura refreshes the caster's stat
packets; a heal moves HP (a property), and a debuff or an attack lands on a monster.

### Buffs

A player casts a learned buff on themselves and the client plays it, shows the icon with its countdown,
applies the stats and lets it expire.

`SkillCastService.Support` resolves players, parties, regions and summons using `SkillTarget`,
`ValidRange` and the loaded `UseOn*` flags. Targets 21/32/51 select party players/summons/both;
45 selects the target's owner and summons, 31 selects a summon, 3/6 exclude the caster. Direct targets
must be visible, alive, on the same layer and within cast range; eligibility is checked again at fire.
508/521 use var10 × 12 as their healing radius, var11 as their relationship filter and, for 508,
var12 as the creature filter. Each result carries its own target and HP/MP in the multi-hit 401.

`CharacterStates` persists player and summon state snapshots on disconnect, lobby return and `/save`.
`EraseOnLogout` states are discarded; `TimeDecreaseOnLogout` states count offline time, others pause.
Login restores durations and effects before the bootstrap stats and replays icons. Summon states are
keyed by stable card handle and attach when `SummonWorldService.Enter` creates their new world handle.
Summons keep mutable HP/MP, active states and stats computed from the caller-supplied `BaseStats`
(or their entry HP/MP maxima). `CreatureService` supplies `BaseStats` (`CreatureRules.SummonStats`), and a
summon's swings read its buffed `SummonPresence.Stats`.

Party/summon auras use 11-second leases, refreshed while the source is active, and remove projected
states on exit, range/party changes or toggle-off. Borrowed states are not persisted. A summon-only aura
stores an activation marker (`StateId = 0`) without buffing its caster. Details and validation:
`docs/packet-specs/socle-buffs-groupe-invocations.md`.

**rzu is authoritative for the wire format, the reference emulator for the logic, and nothing else.** The
emulator writes `hp_cost`/`mp_cost`/`caster_mp` as int16, which is the `< EPIC_7_3` variant — **at 7.3 they
are int32**, the same version boundary as `ATTACK_INFO`.

`TS_CS_SKILL` (`400`, Epic < 9.6.3) is 31 bytes: `skill_id` u16@7, `caster` @9, `target` @13, `x`/`y`/`z`
@17/21/25, `layer` i8@29, `skill_level` i8@30.

`TS_SC_SKILL` (`401`) is **57 bytes** for a buff: 41 fixed bytes then a **9-byte union region** —
`tm` + `nErrorCode` + 3 pad for `ST_Casting`/`ST_CastingUpdate`/`ST_Complete`, or the FIRE header
(`bMultiple`, `range`, `target_count`, `fire_count`, `hits` count = exactly 9) followed by `45 × hits`
bytes, one fixed 45-byte stride per hit. **A buff fires with `hits = 0`**: the emulator's `EF_ADD_STATE`
branch never fills `m_vResultList`, unlike `TOGGLE_AURA`. The buff travels in `TS_SC_STATE`.

`TS_SC_STATE` (`505`) is **63 bytes**: `handle` @7, `state_handle` u16@11, `state_code` @13,
`state_level` u16@17, `end_time` @19, `start_time` @23, `state_value` @27, `state_string_value[32]` @31.
**`state_level` sits after `state_code` at this epic**; rzu only moves it before from 9.5.2. Removal is
the same packet with level/end/start zeroed. An aura would send `end_time = -1`.

The sequence mirrors `Skill::ProcSkill`: `ST_Casting` (mp cost + cast delay) → state + `ST_Fire` → stat
refresh → `ST_Complete`. **The cooldown reaches the client through `TS_SC_SKILL_LIST` (`403`)**, whose
`TS_SKILL_INFO` record already reserved `total_cool_time`/`remain_cool_time`; there is no dedicated
cooldown packet. A failed cast answers one `ST_Casting` with a non-zero `nErrorCode`.

**Every duration column in `SkillResource` is in seconds and needs `× 100` to become ar_time ticks** —
`state_second` *and* every `delay_*`. The reference loader is explicit: `delay_cast`,
`delay_cast_per_skl`, `delay_common`, `delay_cooltime` and `delay_cooltime_mode` are each read as
`GetFloat() * 100`. All the conversions live in `BuffCurve`, which holds every formula:
`duration = (state_second + state_second_per_level × lvl) × 100`,
`state_level = state_level_base + state_level_per_skl × lvl`, `mp = cost_mp + cost_mp_per_skl × lvl`,
`cooldown = (delay_cooltime + delay_cooltime_per_skl × lvl) × 100`.

**This shipped wrong once.** I read `delay_cooltime` as already-ticks because its max of 10800 would
otherwise be a three-hour cooldown, which felt implausible — and wrote up "the column names say which unit
is which" as though it were a finding. Deep Evasion then had a **1.2 s cooldown in-client instead of
120 s**, which the user caught immediately. The loader had the answer all along, one file away from the
logic I was already reading. **Plausibility is not evidence; find the line that converts the value.**

`StateResource.value_0..value_17` are **six `(mask, base, perLevel)` triplets** and
`amount = base + perLevel × state_level`, which the emulator's `SEF_PARAMETER_INC` branch applies in
exactly that order. **Triplets 0, 1, 4 and 5 are ParameterA and triplets 2 and 3 are ParameterB** — the
same A/B split as items, and B decodes resistance bits 0..6. So `StateCatalog` reuses `ParameterBitset`,
`StatEffect`, `StateEffectTemplate` and `StatCalculator` unchanged; buffs are just a third effect source
next to items and passives. **`SIT_ByItem` stays items only.**

**`StateResource.effect_type` was typed `SkillEffectType` on the entity, which is the homonym trap made
concrete** — it is a different value space (0 Misc, 1 flat add, 2 percentage). It now has its own
`StateEffectType` enum. Only a minority of the castable buffs carry a state with effect 1 or 2 and move
the stats; the rest carry mechanics nothing models (double attack, additional damage) and **still get
their state, icon and countdown while contributing no stats** — the same rule as an unsupported passive
effect type.

`BuffCatalog` and `StateCatalog` are frozen at startup. `ConnectionInfo` holds `ActiveBuffs` (guarded by
`BuffLock`, since the expiry tick and the client thread both touch it), `BuffEffects`, `SkillCooldowns`
and `NextStateHandle`. `SkillCastService` runs a 500 ms expiry tick and, like `GroundItemService`, **must not
inject `NetworkService`** — that is the DI cycle that only throws at runtime. A recast replaces the active
instance of the same state, reusing its `state_handle`; `state_type` (`SG_NORMAL`/`SG_DUPLICATE`/
`SG_DEPENDENCE`) is not mapped, so real stacking rules are not modelled.

**`ConnectionInfo.CharacterMp` did not exist** — MP was only ever sent as a property, never tracked — so
casting had nothing to spend. It is seeded at login and on level-up alongside `CharacterHp`.

`state_code` is the `StateResource` id, and **how the client turns it into an icon and a name is
not established**. This file used to say it resolved them from its own `db_state.rdb`, like
`npc_id` and item codes. **There is no `db_state.rdb` in this client**: its `data.000` index holds
83 822 entries and exactly 50 `db_*.rdb` files, none of them for states, and no per-state icon
asset exists either (measured 2026-09-18 with `tools/provision-navislamia/extract_client.py`; the
50 names are listed in `reference/client73/extraction-manifest.json` on the pipeline VPS). The
plausible candidates are `db_skill.rdb` and `db_effectresource.rdb`, since a state's visual may
hang off the skill that applied it — but nothing has been read to prove it.

So the practical consequence — **a 9.4-only state id may render nothing** — stays a presumption
rather than a proven mechanism, and "the same unresolved 7.3 gap as ground items" was an
inference from a file that does not exist. **The client does render state icons** (observed
2026-09-23 with `/buff 164401`: icon, countdown and double-click cancel), and **one 9.4-only id is
now observed rendering nothing**: `/buff 41102536` (Guardian of Gaia) moves the stats — the server
side works — but shows no icon, so the player cannot see or cancel it. The mechanism (which client
file lists the known states) is still not established.

**Percentage values are ratios, not percent numbers.** A `ParameterAmp` state or an `AmpParameterA` item
carries `0.05` for "+5%", and `StatBlock.Amplify` does `stat * (1 + ratio)` exactly like the reference's
`stat.strength = amp * stat.strength + stat.strength`. The client's tooltip is what multiplies by 100.
Confirmed in the data: item amp values run 0.01–0.50, and the states reachable from castable skills run
−0.50 to +0.50.

### Toggle auras

`effect_type` 701/702, 46 player skills. **An aura is a buff with no duration and an off switch**: all 46
carry `state_second = -1`, which is the aura marker, and `TurnOnAura` applies an ordinary state with
`bIsAura`, which puts **`end_time = -1`** on the wire (`uint.MaxValue` here). The expiry tick must skip
them; nothing but the player removes an aura.

**`toggle_group` is the mutual-exclusion key and is what makes this a toggle.** `m_vAura` is keyed by
group, not by skill, so **one aura per group at a time**: recasting the same aura turns it off, and
casting a different aura of the same group swaps it (`AuraToggle.Resolve`). Group `0` is a real group,
not "no group" — auras that share it exclude each other, which is the reference behaviour.

**`TS_SC_AURA` (`407`) is the dedicated packet**, 14 bytes: `caster` @7, `skill_id` u16@11, `status`
byte@13. Same recurring pattern as `287` vs `202` and `210` vs the generic result — the client is told
*the aura is on* separately from *the skill fired*.

Auras are what finally make the rule below true: **an aura must not contribute until it is switched on**,
which is exactly what V13.1 got wrong by applying 32 of them at login. The aura's state feeds
`ConnectionInfo.ActiveBuffs` like any buff, so `StateCatalog` moves the stats with no new code. No upkeep
cost is modelled: the reference charges the mp once, at cast.

### Heals

`effect_type` 501 (`AddHp`) and 505 (`AddHpMp`) with `target = 1`, cast on the caster. `502` (`AddMp`) has
no player skill in this catalog. The formula is `HEALING_SKILL_FUNCTOR` verbatim, in `HealCurve`:

```
heal = magicPoint * (var0 + var1 * lvl) + var2 + var3 * lvl + enhance * var6
     + targetMaxHp * (var4 + var5 * lvl + var7 * lvl)
```

**`var[i]` is our `Values[i + 1]`.** Enhancement is not modelled, so the `var6` term is zero. Verified
against the data: skill 3202 (`0.3 / 0 / 80 / 140`) heals 250 at level 1 with 100 magic attack.

**This is the first formula in the project where a character stat produces a gameplay outcome** —
`magicPoint` comes straight from the `StatBlock` the stat/passive/buff slices built. Everything computed
before this was inert.

**A heal is also the first packet to carry a real FIRE hit.** There is no separate packet for the healed
amount, so `ST_Fire` carries one `HIT_DETAILS`: `type` u8 = `SHT_ADD_HP` (20), `hTarget` u32,
`target_stat` i32 (HP **after**), `nIncStat` i32 (amount). **Each hit occupies a fixed 45-byte stride**,
zero-filled then overwritten, so a one-hit `ST_Fire` is **102 bytes** (48 + 9 + 45). The FIRE header is
`bMultiple` @48, `range` @49, `target_count` @53, `fire_count` @54, `hits` @55 — writing `target_count`
inside `range` is a mistake a golden offset test caught here. Do not copy the reference's serializer for
this: its `SRT_ADD_HP` case **falls through to `SRT_REBIRTH`** on a missing `break` and writes five extra
fields into the padding. rzu says two int32.

### Debuffs

`effect_type` 301/302 with `is_harmful` and `target = 1`, 21 player skills. Mechanically the buff path
with a different owner: the state lives in **`MonsterWorldState`** next to HP and respawn deadlines,
sparse like they are, and `CombatService`'s death branch calls `ClearStates` — a corpse keeps no debuff
and a respawn inherits none. The target must be a **visible monster of that client**, resolved through
`ConnectionInfo.SpawnedMonsters` under `MonsterVisibilityLock` exactly like `CombatService.StartAttack`,
so a debuff can never touch an object the client cannot see.

**A debuff now moves the monster's stats**: the monster has a stat block (`MonsterCombatStats`) and
`CombatService` folds its active states into it on every hit, so a state lowering defence lowers the
damage it resists. Only 9 of the 29 harmful `AddState` skills even carry a stat state; the rest are
mechanics nothing models. `probability_on_hit` is imported but resistance is not modelled: a debuff always lands.
Whether this client renders a state icon on a monster at all is **unverified**.

### Offensive skills

`effect_type` 30001 (`PhysicalSingleDamage`, 36 player skills) and 231 (`MagicSingleDamage`, 19), both
`is_harmful` and `target = 1`. Region 30011/261, sequential 232/263, at-once 241/30016 and persistent
ground 271 now use `SkillAreaRules`, multi-result packets and `SkillEffectScheduler`.
See `socle-competences-zone-multi-coups.md` for the supported families and precise limitations.

**One damage rule, one death path.** `CombatService` owns damage, death, the corpse, drops, reward and
respawn; the cast path must never reimplement any of it. `ICombatService` exposes `RollHit` and
`ApplyDamage`, `ProcessSwing` uses the same rule, and `SkillCastService` calls them — so an auto-attack
and a skill are **judged by the same rule through the same code**, and the whole death sequence behaves
identically for free. `SkillCastService` depends on `ICombatService`, never the reverse.

**The damage hit's payload differs from the heal's**, inside the same 45-byte stride: `type` u8@0,
`hTarget` @1, `target_hp` i32@5, then **`damage_type` as a single byte @9** and `damage` i32@10, then
`flag` and `elemental_damage[7]`. `HIT_ADD_STAT` (a heal) instead writes two adjacent int32 from offset 5,
so the two diverge at byte 9. No `TS_SC_ATTACK_EVENT` is sent for a skill: the client reads the damage
from the `ST_Fire` hit, and the death animation still comes from the shared path's `TS_SC_STATUS_CHANGE`.

The target must be a **visible monster of that client** and **alive** — casting at a corpse answers
`NotActable`. **`cast_range` is not enforced**: the column is imported (max 22 for these families) but its
unit is unverified against a world whose coordinates run in the tens of thousands, and the client already
gates the cast. A wrong conversion would refuse legitimate casts, so this stays a documented gap, like
resistance.

**The base damage is the reference's** (`SkillDamageCurve`): physical `attack × (var0 + var1 × lvl) + var2 +
var3 × lvl`, magic `magicPoint × (var0 + var1 × lvl) + var3 + var4 × lvl`, with `hit_bonus + level gap ×
percentage` and `critical_bonus + critical_bonus_per_skl × lvl`; the hit's `flag` (int32 @14) carries
miss/block/critical. Enhancement terms are zero.

## Teleporters and field props

**The portals in the world are not NPCs.** No teleporter NPC exists within 24 839 units of the spawn
point (94454, 126040, Lost Island — the former default; a new character now starts on the Island of
Trainees at its race's official point, see *Return point*), so a double-click on a portal is not `TS_CS_CONTACT`. They are
**field props**: map objects carrying an id, a position and a script.

**A prop is used by casting a skill on it.** Double-click makes the client cast the prop's
`FieldPropResource.activate_id` at the prop's handle — an ordinary `TS_CS_SKILL` (`400`). The effect is
`EF_ACTIVATE_FIELD_PROP = 0x251D = 9501` (`SkillResources` 6901-6910); **538 of 763 props use skill
6904**. `BuffCatalog` classifies it as `SkillCastKind.ActivateProp`, so the cast path stays one
dispatch. **A prop's activate skill is never learned** — the client casts it because the prop
advertises it — so the learned-skill gate is skipped for this kind and the level is 1; the prop itself
is the authorisation. `FieldPropUsage` ports `FieldProp::IsUsable` (level, race, job, skill level); the item, quest, worn item and
nearby monster conditions need the database or the world and are awaited by `FieldPropUse` before the cast
starts (`socle-props.md`: use count, regen and life time, drops, one caster at a time, Lua scripts).

**The `limit_*` race bits are an allow-list, and the reference server reads them backwards.** It tests
one exclusion per race (`race != GAIA && (limit & LIMIT_GAIA)` refuses), but **all 454 spawned props
carry `limit = 15388`** — every race and every class bit set — so at least two of its three tests fail
whatever the race, and *every prop in the world becomes unusable for everyone*. Porting that faithfully
is exactly what shipped first, and the client answered "You may not use this skill on that target" on
every portal. A field that refuses everyone is not describing an exclusion: the only reading the data
supports is an allow-list, under which all-bits-set means everyone. The field discriminates nothing
here and is kept only for a future data set.

A prop enters as `TS_SC_ENTER` (`3`), **63 bytes**: the 26-byte prefix the ground items already use,
then `FIELD_PROP_INFO` (37) — `prop_id` u32 @26, `fZOffset` @30, `fRotateX/Y/Z` @34/38/42,
`fScaleX/Y/Z` @46/50/54, `bLockHeight` @58, `fLockHeight` @59. `type = ET_StaticObject (2)` and
**`objType = EOT_FieldProp (6)`** — rzu is the authority; the emulator's internal `OBJ_STATIC = 0` is a
different enum and must not reach the wire.

**A prop is placed only where its template's `local_flag` does not exclude `GameRules:LocalFlag`**
(`FieldPropManager::RegisterFieldProp`, `FieldPropTemplateOptions.LocalFlag` from `export_field_prop_rules.py`): the
holiday and event props carry 1048575, so 1 237 of 3 189 placements stand (`socle-props.md`, *Country and event props*).

**`TS_SC_WARP` is id `12`** at this epic (`< EPIC_9_6_3`): `x`/`y`/`z` floats + `layer` int8, 20 bytes.
`WarpService` mirrors `World::WarpBegin`/`WarpEnd`: stop the attack, `TS_SC_LEAVE` **every** visible
object and clear the visible sets, set the position, warp, then re-sync NPCs/monsters/props. Skipping
the leaves strands the old zone's objects at the new one. `SaveProgressAsync` now writes
`Characters.Position`, **which it never did** — without it a warp is undone by the next login.

Scripts are resolved as a catalog lookup, never executed as Lua, the same rule as NPC dialog triggers.
`PropScript` supports `common_warp_gate(x, y)` (175 props, destination in clear, arrival jittered by
`rand(0,10)` like the reference), `enter_dungeon(id)`/`exit_dungeon(id)` (28) and `RunTeleport(cost, x,
y)` for NPC dialogs. **203 of the 3 189 props teleport**; the rest stream, are visible, and answer
`NotActable`.

**`enter_dungeon` is an approximation, not the original rule.** Its Lua is not in the corpus
(`/tmp/rappelz-ela-all` defines `common_warp_gate` but not `enter_dungeon`), and `DungeonResource`
123000 — the Lost Island portal — is a **level-180 raid dungeon** with `raid_opening_time`/
`raid_closing_time`, party and guild requirements. We warp to `raid_start_pos` and model **none** of
that gating. `RunTeleport`'s `cost` argument is `0` in all 9 dialogs and is not charged.

### Extracting the prop positions

Positions live only in the client's `Resource/NewMap/*.qpf` files, inside `data.00X`; the database has
none. `tools/Export-FieldProps` reads them with `DataCore` and writes `DevConsole/field-props.73.json`
(3 189 spawns, 454 templates, 21 dungeons), loaded with `System.Text.Json` like the spawn and drop
catalogs — never through the configuration provider.

**Three traps, all silent — they corrupt rather than fail:**

- **The client's XOR key differs from `DataCore`'s `DefaultKey` at 5 indices**: `key[40]=0x4a`,
  `[80]=0x9d`, `[87]=0x2d`, `[163]=0x21`, `[236]=0xa9`. With the stock key ~1 byte in 100 decodes
  wrong and yields *plausible* text: `TILE_LENGTH=41` instead of the true **42**, and 11 of 85
  `MAPFILE` lines unreadable. Recovered from the data (modal raw byte per `offset % 256` over `.rdb`
  entries, where plaintext zeros dominate) and confirmed independently — indices 163 and 236 reproduce
  exactly the XOR deltas measured on the corrupted text. Only sample genuinely encrypted files: most
  extensions are stored plain and their modal byte is `0x00`.
- **The key must be set after constructing `Core`** (its constructor resets it) **and before `Load`**:
  the index in `data.000` is itself ciphered, so loading it with the wrong key corrupts entry offsets,
  which then read as garbage.
- **`.qpf` files are version 3 with a 49-byte stride** — a **9-byte tail**, not the 7 the reference
  emulator uses for v2. Following it literally gives NaN coordinates. Verified as `(len - 26) / count
  = 49.000` across all 83 files, and the reader asserts the stride per file.

Geometry: `MapLength = SEGMENTCOUNT_PER_MAP × TILE_LENGTH × TILECOUNT_PER_SEGMENT = 64 × 42 × 6 =
16128`; a prop's absolute position is its file-local `x`/`y` plus `mapX/mapY × 16128`. The exporter
**asserts `MapLength == 16128`** — that assert is what catches a wrong key. It also refuses to write
unless 3 189 spawns over 454 ids resolve with 0 unresolved, 0 NaN and 0 out-of-world.

## Client clock

The client keeps its own notion of server time and every timed UI depends on it. Three packets feed it,
all of them `ar_time_t`: `TS_TIMESYNC` (`2`, bidirectional, `time`), `TS_SC_SET_TIME` (`10`, `int32 gap`)
and `TS_SC_GAME_TIME` (`1101`, `t` + `game_time`).

**`ar_time_t` is a 10 ms tick, never a wall clock.** `ServerClock` is the single place that defines it
(`Environment.TickCount64 / 10` truncated to 32 bits, `TicksPerSecond = 100`) and everything on the wire goes
through it. **Not `Environment.TickCount`**: that `int` turns negative after 24.9 days of *machine*
uptime, and dividing it before the cast made the clock jump by ~49.7 days at that instant, so every
`(int)(now - end)` comparison read the past as the future — buffs stopped expiring and cooldowns locked.
The 64-bit count wraps cleanly every 497 days, which the unchecked comparisons handle. Three
independent confirmations: rzgame's `typedef ar_time_t rztime_t; // unit [10ms] since first call`; the
reference emulator's `GetArTime() = ms / 10`; and the client itself, since `ITEM_ARRANGE_COOL_TIME = 3000`
greys the sort button for a measured 30 s.

This file used to call it a millisecond tick, and **nothing broke for a long time because no feature
depended on the unit**: movement, drops and combat all derive `start_time` from the client's own tick via
`ConnectionInfo.ClientClockOffset` and never add a duration. That also hid a real defect — an offset
between two clocks ticking at different rates is only valid at the instant it is captured, and movement
survived purely because `TS_CS_MOVE_REQUEST` re-captures it constantly. Buffs were the first feature to
need a duration, which is what exposed it.

The handshake mirrors the reference `WorldSession::onTimeSync` and the server drives it entirely: this
client **never initiates a `TS_TIMESYNC`**, it only answers one, immediately and one for one. So the
server sends `TS_TIMESYNC` at world entry, each answer yields `gap = serverTick - clientTick` (the clock
offset), and the server keeps asking until it holds four samples, then sends `TS_SC_SET_TIME` with their
average. The whole exchange completes in milliseconds. Because the client never pings on its own, the
clock is established once per session and never refreshed; sampling stops after `TS_SC_SET_TIME`.
`GameClient.HandleTimeSync` also seeds `ConnectionInfo.ClientClockOffset` from the same gap, which is why
the offset is now known at world entry instead of only after the first move request.

Without this handshake nothing time-based on the client ever elapses: the inventory sort button greyed
itself for `ITEM_ARRANGE_COOL_TIME` and never came back, survived closing the window, and only cleared
by returning to character selection, because the countdown had no clock to run against. `TS_SC_GAME_TIME.t`
used to carry unix seconds, which is the wrong base for an `ar_time_t`; it now carries the client tick
like every other time field. **`game_time` is Unix time in seconds** (`WorldClock`), what the official
server writes (`SendGameTime` = `_time64()`) and NGemity too: the client derives its day and night from it.
It was `0`, so the world had no hour. `/gametime <hours>` shifts it for everyone to test the cycle (0 resets,
not persisted); see `docs/packet-specs/socle-poids.md` §1.

## Inventory ordering

Bag placement is the `index` field of `TS_ITEM_INFO`, the last field of the 85-byte inventory record
(offset 81), persisted as `Items.Idx`. Nothing used to assign it, so every legacy row holds `Idx = 0`
and the client placed bag items by packet arrival order. Degenerate indices make a swap a no-op (it
exchanges `0` with `0` and reports success), so `InventoryArrange.EnsureContiguousIndices` renumbers a
bag whose indices are not a permutation of `0..n-1`, keeping a valid permutation untouched so a player
arrangement survives. It runs from `CharacterDefaults.Apply` (the existing legacy backfill hook, which
already persists once per load) and before any swap. There is no `TS_SC_ARRANGE_ITEM`: both ordering packets answer
with `TS_SC_INVENTORY` (`207`) plus a `TS_SC_RESULT`. Sending a partial `207` is safe because the client
merges item records by handle — login already streams the inventory in chunks, so a chunk cannot be a
full replace.

**`index` and `wear_position` are independent fields of `TS_ITEM_INFO`, so a worn item still holds an
inventory position** and the client keeps showing it in the bag. Every ordering path therefore covers
*all* of a character's items; do not filter on `WearInfo == None`.

**`index` is 1-based: the client treats `0` as unset and pushes that item to the end of the grid.**
`InventoryArrange.FirstIndex` is `1` and every path — renumbering, the permutation check and pickup —
starts there. Numbering from zero misplaces exactly one item, which reads as a random glitch rather than
a bug: 16 of 17 items sit correctly and only the index-0 one jumps to the end. Diagnose ordering
complaints by comparing `Items.Idx` in the database against the client grid; the packet order and the
database agreed all along, only the base did not.

`BuildInventory(CharacterEntity)` orders by `Idx` before sending. Login used to stream the EF load order
(by primary key) while claiming `index` was authoritative — the two must not disagree.

`TS_CS_CHANGE_ITEM_POSITION` (`218`, Epic < 9.6.3) is the drag-and-drop swap: `is_storage` (bool @7) +
`item_handle_1` (uint32 @8) + `item_handle_2` (uint32 @12), 16 bytes. It carries no slot number, so it
can only ever swap two existing items; the bag is a dense list rather than a sparse grid. Both handles
must resolve to one of the character's items, worn or not, otherwise the answer is `NotExist`.
`InventoryService.SwapPositionsAsync` exchanges the two `Idx` values and echoes every item back through
`207`, because the normalization that precedes the swap can renumber the others too.

`TS_CS_ARRANGE_ITEM` (`219`) is the inventory sort button: `is_storage` (bool @7), 8 bytes total.
`InventoryArrange` packs the order into one `ulong` per resource — category order (8 bits) `<< 48`,
`group` `<< 40`, inverted `rank` `<< 32`, then the resource id in the low 32 bits — so the sort is a
single integer comparison per pair, with the item id breaking ties to keep repeated arranges stable.
Every key is precomputed once at startup by `ItemSortCatalog` into a `FrozenDictionary`, so the
comparator never touches the database. Unknown resources sort last. The observed ranges make the packing
safe: `group <= 140`, `rank <= 7`, `id <= 700000886`.

The primary key is the client's own tab order — Equippable, Consumable, Cards, Creature, then everything
else — which is `ItemResource`'s `type` column, mapped by `InventoryArrange.CategoryOrder`: `1`
(25,338 of 25,340 rows wearable) is Equippable, `3` (holds group 99 Consumable) is Consumable, `2`
(groups 10 and 13, Skillcard and Summoncard) is Cards, `6` (group 18, PetCage) is Creature, and `0`,
`4`, `5`, `7` fall into Other. This mapping is inferred from what each `type` contains, not documented;
no Quest category was found in the data, so quest items land in Other.

**Beware the 9.4 `ItemResource` column names**: `class` is the `ItemType` enum (113 OnehandAxe, 200
Armor, 401 Soulstone) and `type` is the coarse tab category, while `group` is the `ItemGroup` enum
(1 Weapon, 2 Armor, 17 Bag). Mapping `type` onto `ItemType` compiles and imports cleanly but silently
produces a nonsensical order.

`is_storage = 1` answers `NotActable` for both packets: the character storage of 211/212 is a
separate path and neither ordering packet acts on it.

`TS_CS_ERASE_ITEM` (`208`) destroys items: a `count` byte @7 then that many 12-byte records of
`item_handle` (uint32) + `count` (int64). A record whose count reaches the stack amount removes the
`ItemEntity`; a smaller one decrements `Amount`. **Removing the item from `character.Items` is not
enough** — `ItemEntity.CharacterId` is nullable, so EF orphans the row instead of deleting it; the
repository's `DeleteItem` is what actually removes it. The bag is renumbered with
`EnsureContiguousIndices` before saving. The answer is `TS_SC_ERASE_ITEM` (`209`, same counted
12-byte layout, carrying the **erased** count), which since EPIC_7_2 replaces the plain `TS_SC_RESULT`
this packet used to get. The client sends `208` **twice** per destroy action, so the second request
finds nothing left and answers `NotExist`; the client ignores it.

**A joinable item received joins the pile already held** (`docs/packet-specs/socle-piles-objets.md`, official
`FindJoinablePair`: same code, enhance and level, `FLAG_JOIN`), in the bag and the storage alike. `ItemPiles` is the only
rule: any new code that puts an item in a bag goes through `AddItemAsync` or calls `ItemPiles.Join`. **The row returned is
then the pile, so its `Amount` is the total, never the count given**; take the count from the request. Bags split before
this are gathered at world entry.

## Database access

**Every operation gets its own `TelecasterContext`.** `CharacterService` asks
`ICharacterRepositoryFactory` for a new `CharacterRepository` (a disposable unit of work) per operation,
and `StorageRepository` opens one per call. Both used to be singletons each holding **one long-lived
context**: every character, item and skill loaded since startup stayed tracked, so each
`SaveChangesAsync` scanned all of them and slowed down with uptime, the memory never came back, the two
contexts could read each other's rows stale (the storage risk), and one context forced **every player's
database work through a single global semaphore**. Entities returned by an operation are detached
afterwards: read them, never mutate one to save it later (the old delete path staged a removal and
relied on a separate unawaited `SaveChanges`; `DeleteCharacterByNameAsync` now saves itself).

**What still has to be atomic is a read-modify-write on the *same* character**: `GameClient` dispatches
handlers fire-and-forget (`_ = HandleXxxAsync(...)`) and the client sends `208` twice per destroy. The
`CharacterGate` singleton serialises by character name (64 stripes, bounded), and **`CharacterService`
and `StorageService` take the same gate**, so a storage move and an inventory operation on one character
still exclude each other while two players no longer wait on each other. Pure reads (`CharacterExistsAsync`,
`CharacterCountAsync`, `GetCharacterByNameAsync`, quests) take no gate. All of them are asynchronous now:
the synchronous ones blocked a thread on `SemaphoreSlim.Wait()`. World entry loads **only** the character
entering (`GetCharacterForWorldEntryAsync`, which also checks it belongs to the account), not every
character of the account with all of their items.

**A context per operation has no identity map to hide a missing `Include`, which is the point.**
`GetCharacterByNameWithItems` once included only `Items` and `character.Skills` was populated anyway,
because login had loaded it into the shared context. `SaveLearnedSkillAsync` relied on exactly that and
now loads `GetCharacterByNameWithSkillsAsync`: without the skills, an already learned skill would be
inserted a second time. There is no lazy loading here: nothing registers `UseLazyLoadingProxies`, so a
`virtual` navigation is only a promise. Load what the operation reads.

`Characters.CharacterName`, `AccountName`, `AccountId` and `Items.AccountId` are indexed
(`Version0009_LookupIndexes`): every character operation resolved its row by name, the lobby by account
and the storage by account, each with a full scan. The indexes are not unique — existing data is not
guaranteed to be.

The original server's ordering could not be recovered exactly. The shipped `Game_bin` PDB proves the
shape — `StructInventory::_ItemArrangeGreater(const StructItem*, const StructItem*)` is a comparator
(so the sort is by item fields, not by name), `StructPlayer::ArrangeItem(bool)` returns a result code,
and `ITEM_ARRANGE_COOL_TIME` with `m_nLastInvenArrangedTime`/`m_nLastStorageArrangedTime` proves a
per-inventory/storage cooldown — but that PDB does not match the shipped executable (RSDS GUID
`8F49E0DD-…` against the PDB's `912BD391-…`, 9 sections against 6), so its addresses are unusable and
the comparator body is unrecoverable without the matching build. The group/type/rank/id order is therefore our own choice.

`ITEM_ARRANGE_COOL_TIME` itself was recovered: the constants live in the PDB as `S_CONSTANT` (`0x1107`)
records, whose payload is the record kind, a type index and a numeric leaf, so the bytes preceding the
name decode to the value. It is **3000**, and the decoding checks out against its neighbours
(`MAX_ACCOUNT_LEN` 60, `MAX_BOOTH_ITEM_COUNT` 8, `DONATE_GOLD_UNIT_COUNT` 10000, `MAX_LAYER` 256).
Spamming is refused with `ResultCode.CoolTime`.

**3000 is in ar_time ticks, so it is 30 seconds** — exactly the delay measured on the client's own greyed
sort button. `InventoryService.ArrangeCooldown` derives it from `ServerClock.TicksPerSecond` rather than
hardcoding it. This file previously read the constant as 3000 **milliseconds** and explained the gap away
with "the server floor is 3 s, the client is simply stricter at 30 s". There was never a gap: one
constant, one clock, read in the wrong unit. Two numbers that refuse to reconcile are a measurement worth
trusting, not an inconsistency to narrate around.

The client's countdown only runs once the clock handshake above has completed; before it existed the
button greyed permanently.

`ItemResources` holds 33,142 rows imported from the 9.4 SQL Server `Arcadia.ItemResource`, with `class`
in `ItemType`, `type` in `ItemBaseType` (the tab category) and `group` in `Group`. Like `MonsterResource`,
the initial import only copied directly mapped scalar columns. `RaceRestriction` and `JobRestriction`
are now filled from the seven Epic 7 `limit_*` columns by the importer and an embedded data migration
(`socle-exigences-equipement.md` §11); `SetPart` maps `set_part_flag` in the Epic 7 importer. Historically the
`NameId`/`SetId`/`SummonId`/`EffectId`/`SkillId`/`StateId` foreign keys are left null because the
referenced resource tables are still empty.

## Client anti-cheat packets

`TM_SC_ANTI_HACK` (`53`) and `TM_CS_ANTI_HACK` (`54`) both carry a fixed 402-byte payload: a `uint16`
`nLength` at offset 7 followed by `uint8 byBuffer[400]` at offsets 9-408, for 409 bytes on the wire.
Neither rzu nor NGemity/Chihiro shows a handler: NGemity has the headers and nothing else, and an
unregistered packet there ends in a DEBUG "Got unknown packet" log. The Epic 7.3 client `SFrame.exe`
imports no anti-cheat module at all, and its incoming dispatcher treats `53` as an explicit empty case,
so the shipped client can neither answer the challenge nor produce the `54` blob. `nLength` semantics
are not established by the reference - do not interpret the value. NavisLamia declares `54`, describes
the frame, and consumes the datagram without any disposition. **Decision of 2026-12-15: 54, 57 and 59 are ignored on purpose**
(read, bounded, logged at Debug; no answer, sanction or disconnect), noted at each dispatch arm. See `docs/packet-specs/socle-anti-triche.md`.

## Auctions (`TM_*_AUCTION_*` family, 1300-1310)

`docs/packet-specs/socle-encheres.md` sets the format of the family; the base is implemented.
Three points not to rediscover:

- A single item structure on the wire is **75 bytes** at Epic 7.3: the base item pattern,
  without `wear_position` / `own_summon_handle` / `index`. The `TM_SC_INVENTORY` inventory adds those
  ten bytes and carries 85; auctions stop at 75. The pattern is written once, in
  `Game/Network/Packets/Game/ItemFixedInfoWriter.cs` (`Size = 75`, `Write`, `FromItem`): the inventory
  goes through it, and every new item family must do the same. rzu calls this pattern
  `TS_ITEM_FIXED_INFO`, NGemity `TS_ITEM_BASE_INFO`.
- The client **reads `appearance_code`** in this pattern (offset 71) although rzu gates the field at
  `>= EPIC_7_4`. The client wins: without those 4 bytes, every auction entry is misaligned by
  4 bytes, and the answers are 4979/3739 instead of **5139/3899**.
- The three answers `1301` (5139), `1303` and `1305` (3899) copy their array as a block, **without
  looking** at `auction_info_count`: `GameAuctionPackets` always writes the 40 slots, empty
  or not, and caps the count at 40.

The three server → client ids (`1301`, `1303`, `1305`) are in `GamePackets` and have a
`log + continue` arm in `GameClient`, like `TM_SC_REGION_ACK`: the client never sends them,
but an enum member without a branch would reach the `throw "Unknown Packet Type"`. The seven
client → server packets of the family (`1300`, `1302`, `1304`, `1306`, `1308`, `1309`, `1310`) are declared,
read and bounded (one sheet each). **The mechanics are the official server's** (`AuctionService`,
`docs/packet-specs/socle-encheres-mecanique.md`): tables `AuctionListings`/`AuctionKeepings`
(`Version0018_AuctionHouse`), an item on sale = an `Items` row with neither character nor account, tax 3/4/5 % for
6/24/72 h, bid taken at once (×1.01), buyout, cancellation, expiry, **all the gold between players goes through the
keeping** (`TM_CS/SC_ITEM_KEEPING_LIST` 1350/1351 of 3,859 bytes, `TM_CS_ITEM_KEEPING_TAKE` 1352, 15 days), only the
actor's gold changes, written in the same transaction. Search by category, English name and "wearable"
(`auction-catalog.73.json`, `tools/export_auction_catalog.py`).

The auction house is **not** ported from NGemity: it implements no handler, no
resource, no mechanics there (`SecRouteAuction = 130107` is an orphan constant). The
validation comes from the client and from the model already in the repository (`AuctionEntity`,
`ItemStorageEntity.RelatedAuctionId`, the nine `StorageType`, the `AuctionCateryResource` table,
read by `AuctionCateryResourceRepository`).

## Player booth (base 700/701)

The 7.3 client opens a booth only through `TM_CS_START_BOOTH` (`700`, `59 + 16×N` bytes: 7-byte header,
49-byte nul-terminated name, `type` 1 or 2, `count` `uint16`, then 16-byte items
`item_handle`/`cnt`/`gold int64`) and `TM_CS_STOP_BOOTH` (`701`, 7 bytes). Both frame
constructors are in `SFrame.exe` (`0x48CBD0` and `0x48CC20`) and give the size directly.

`TM_CS_CHECK_BOOTH_STARTABLE` (`711`, 7 bytes, header only) **has no slot in the 7.3 client's incoming
dispatch**, but the client **builds and sends** the frame (`SFrame.exe 0x48CFD0`, a single
call site `0x49A176`): it is declared, read, logged and left without an answer
(`docs/packet-specs/711-check-booth-startable.md`). No rule follows from it.

While a booth is open, the client itself announces that equipping/using items, using
skills and accessing another shop are refused (`smsg_booth_not_*` in `db_string.rdb`), which
matches the `ResultCode.NotActableWhileUsingBooth` (`55`) already declared on both sides: the base
reuses that existing code instead of inventing one.

The items of `703`/`710` measure **83** bytes per record (stride `0x53` measured in the
client) = 75 + `gold int64`, so the client's item structure **includes** the 4-byte
`appearance_code` rzu gates at `>= EPIC_7_4`; it is the same conclusion as the inventory's 85 bytes, with
which it adds up exactly (75 + 2 + 4 + 4 = 85). Do not rebuild rzu's 71/81 bytes.

---


`TM_CS_START_BOOTH` (700) and `TM_CS_STOP_BOOTH` (701) are declared in `GamePackets` **and** in the
receive loop (`GameClient.OnDataReceived`): a `700` is read by `BoothPackets.TryReadStartBooth`
(59 + 16×N bytes, raw 49-byte name ended at the first nul, `type` at 56, `count` at 57, items at 59
with `item_handle`/`cnt`/`gold int64` at +0/+4/+8), judged by `BoothRules` (type ∈ {1,2}, at least one
item, name of 6 to 40 bytes, level ≥ 10 — in that order, the level last) and stored in
`ConnectionInfo` under its own lock. Refusal = `TS_SC_RESULT` with the code and `request_msg_id = 700`
(`LimitMax` beyond 8 items, `NotEnoughLevel` under level 10, `InvalidArgument` otherwise); an accepted `700`
gets **no** answer and a `701` answers `Success`, idempotent.

While a booth is open, **a single guard** at the head of the dispatch chain (`BoothRules.GateAction`)
answers `55` (`ResultCode.NotActableWhileUsingBooth`) to the actions the client itself announces as
refused: 200, 201, 203, 204, 208, 218, 219, 253, 400, then 281 (equipment set, the gesture of 200) and
251/252 (merchant, "another shop"). `700` and `701` are not on that list. The
guard is not a generic protection: any action added later must be weighed against it.

The `DefinedPackets[header.ID]` guard (`GameClient.OnDataReceived`, a table built once from
`GamePackets`; it was `Enum.IsDefined`, reflection and boxing on every packet) comes before the
chain: an **undeclared** id is logged at `Debug` then ignored, **without an exception**. The
`_ => throw new Exception("Unknown Packet Type")` of the final `switch` is therefore only reached by a
**declared** member without a dispatch arm — the exact reason for the rule "enum and dispatch
change together".

The booth state is neither persisted nor broadcast: no player sees it, not even its owner, and the
validation of the handles against the inventory, the meaning of `type` and the unit of `gold` stay open
(`docs/packet-specs/socle-booths.md` §7 and §12).

### Player booth — visibility (702/703/704)

`TM_CS_WATCH_BOOTH` (702), `TM_SC_WATCH_BOOTH` (703) and `TM_CS_STOP_WATCH_BOOTH` (704) are declared in
`GamePackets` **and** in the receive loop: `702` and `704` are 11-byte frames (7-byte header,
`target uint32` at +7), `703` is the only answer and is `14 + 83 × count` bytes (`target` at +7,
`type uint8` at +11, `count uint16` at +12, records of 83 at +14: the 75-byte pattern of
`ItemFixedInfoWriter`, `appearance_code` included, then the declared price `int64` at +75). The content of `703`
is **resolved** against the owner's inventory (`ICharacterService.GetItemByHandleAsync`), never the
raw triplets of the `700`. The client sends `702` on a click on the booth's name sign (internal message
`SMSG_WATCH_BOOTH`, flag 1 = 702, 0 = 704), never beyond 100 units; `703` is the only frame of
the family it can display.

`BoothWatchService` finds the owner by looking for the session whose `CharacterHandle` is `target`
and which holds an open booth (no handle → session index exists). Choices of this batch, for lack of a reference
(NGemity handles nothing of the family): an unknown or closed booth answers `TS_SC_RESULT(702, NotExist)` with
the handle, a declared item no longer in the bag is **omitted** (the `count` follows), and `704` answers
`Success`. Nothing is sent to the owner or to anybody else; the watching is forgotten on `704` and
with the session. The action lock (`BoothRules.GateAction`) now covers `702`. **Not testable in game
as long as no player sees another**: the booth has to be seen to be clicked. See
`docs/packet-specs/socle-booths-visibilite.md`.

### Player booth — trade (705-710)

`BoothTradeService` (`docs/packet-specs/705-buy-from-booth.md`). Sizes measured in the client: **705 =
13 + 75 × N** (the `13 + 85 × N` of `socle-booths.md`, taken from rzu, was wrong: the client only sends the first 75
bytes of each 703 record), 706 = 19, 707 = 11 + 4 × H, 708 = 11 + 53 × N (`uint32`
count), 709 = 11, 710 = 14 + 83 × N.

- **`type` 1 = selling, 2 = buying**, deduced and not proven (1 is the creation window's default, and 703 only
  keeps `type == 1`, like the `is_sell` of 710): to be confirmed in game through the logged `type=`.
- **The booth is seen through the status**: `ActorStatus.ForPlayer(info)` now composes the booth bit
  (`PlayerSellBooth` 1<<10 / `PlayerBuyBooth` 1<<9) with PK, sitting, battle and walking — the four send
  sites go through this overload. Opening and closing publish a 500 to the owner and its
  observers (`IPlayerVisibilityService.SendToObservers`); 707 gets the names of the open booths.
- **Trade**: the booth must be watched (702). The declared `gold` is a **unit price**. Order: reserve
  the booth's units under `BoothLock` (`ConnectionInfo.UpdateBooth` + `BoothTradeRules`, pure), then the gold under
  each session's `GoldLock` (`TryDebitGold` / `TryCreditGold`, official cap 10,000,000,000, `GoldRules`), then
  `ICharacterService.TransferItemsAsync`: all or nothing, under **both** character locks taken in a
  fixed order (`CharacterGate.RunPairAsync` — a stripe is not reentrant, two names on the same stripe
  take it only once), a whole pile = the same row, part of a pile = a new row with the same attributes,
  **both balances written in the same save**. Any failure gives the gold and the units back.
- **`CharacterGold` now goes through `GoldLock`** (`AddGold` for loot and `/gold`): two simultaneous
  trades would otherwise have spent the same coins.
- Answers: customer ← 1001, 207 or 254/255, `TS_SC_RESULT(705|706, Success, booth handle)`; owner
  ← 1001, 207 or 254/255, 710 (`target` = the customer); open windows ← refreshed 703. Booth sold out, 701,
  lobby and disconnect → `CloseBooth`: status without the bit then 709 to the watchers.
- 705/706 are in the booth's action lock; one trade at a time per customer
  (`BoothTradeInProgress`). No weight is judged.

## Quests — 7.3 cycle (600/601/603/604/605 and NPC dialogs)

- `QuestService` reads the 765 imported definitions and `QuestLinkResource`. On contact, it adds the
  eligible offers to the NPC's dialog; `quest_info(code)` opens `QUEST|code|textID`, title kept,
  types 3/7/8 and the literal buttons `START`, `REJECT`, `NULL`, `REWARD`, `OK`. **The triggers are
  the official ones to the letter** (`QuestTriggers`: `start_quest( %d, %d )`, `end_quest( %d, %d )`,
  `REWARD` = the code): the client rebuilds `end_quest( %d, %d )` itself, and a string without spaces
  was in no advertised menu — the "Complete" button did nothing (sheet, 2026-10-07 review).
- Dialog commands are a closed grammar and must have been advertised. Acceptance
  and hand-in also check the visible NPC and the quest code of the current dialog. A stale asynchronous
  answer cannot reopen a dialog that was closed or replaced.
- Acceptance: cap of 20, OR/AND prerequisites, repeatability, acceptance and repetition delays,
  level, job level, job, race, class and job depth (read from `JobResource`).
- Objectives: 101 total hunt; 102 individual hunt; 103 collection (six pairs); 106/107/109
  hunt items; 201 skills; 301 enhanced worn equipment; 302 enchantment; 401 contact;
  501 job depth/level; 601 chaos; 901 random hunting contracts.
- A monster's death credits the nearby party members. `TryKill` attributes the death only
  once. Negative target groups and the 901 rolls use `RandomPoolResources` (1,637 imported
  targets). The random contract's six `Value` persist its three target/quantity pairs;
  abandoning then taking it again keeps the roll. The reward multiplier follows the catalogue's
  coefficients. Quest items drop for each member concerned and stay personal.
- Each inventory change recomputes the collections and sends 601. Items worn, equipped
  by a creature, stored or on sale cannot be consumed. Losing a required item puts the quest
  back in progress. The type 1 delay is saved and suspended offline; type 2 keeps a UTC
  deadline. Expired quests that cannot be finished go to state 100.
- 605 chooses `-1` or a slot 0..5 that is really filled. A transaction under `CharacterGate`
  consumes the items, creates the rewards (level of the right slot), credits EXP/JP/gold/HuntaHolic
  points, writes `CharacterQuestCompletions` and removes the active quest. Two concurrent hand-ins
  pay only once. Result 605 then list 600; progress is sent in 601.
- **"!" / "?" markers** (`socle-marqueurs-quete.md`): no packet, the NPC's status **as this player sees
  it** (bits 8/9/10: to take, in progress, to hand in; a single one, hand-in first, `GetStatusCode`). `QuestService`
  computes them for every linked NPC (`ConnectionInfo.NpcQuestMarks`), the `ENTER` carries them, a 500 goes to the NPCs in
  view when they change: quest list, a state other than "in progress", level (`ILevelingService.LevelChanged`).
- 600 keeps its 61-byte entries and its two u16 counts; 601 is 40 bytes. 603 removes the quest
  then resynchronizes 600; 604 stays unanswered; 602 is never sent.
- Migrations: `QuestLifecycle` (history, remaining time, deadline, unique index on active quests
  only), `QuestGoldReward` (gold column and backfill of the 765 imported amounts), `RandomQuestPools`
  (table and 1,637 targets). They are applied by the server's existing startup.
- The 52 quests of type 701 are offered and their external progress is persistent through
  `set_quest_status` and `IQuestService.RunScriptAsync`. The particular scenarios stay tied to the
  corresponding dungeon/event systems. Six 901 contracts have too few targets in the level ±4
  range and are refused.
- **Favor and gold cap** (sheet §12): the hand-in credits `favor` to the NPC (group 999) in
  `CharacterFavors` and takes `favor` from the hate group; `limit_favor` is judged at the start (no Epic 7
  quest carries one); a hand-in that would exceed the maximum carried gold answers `END|TOO_MUCH_MONEY|code` and
  consumes nothing. Weight is not judged, as on the official server.
- Verification: `QuestLifecycleTests`, party tests, EF models and an explicit PostgreSQL run
  with the migrations of both contexts and a forced SQL failure during the reward. Detail:
  `docs/packet-specs/socle-cycle-quete.md`, §11.

## GM commands

A chat line whose first character is `/`, on any channel but a whisper, is a command: it is run and
never relayed as chat (NGemity's `WorldSession::onChatRequest` rule). The 7.3 client does forward
such a line — `/position` came back as an echo before this module. `GameClient.HandleChatRequest`
hands it to `GmCommandService` (`Game/Services/GmCommands/`), whose parser, catalogue and argument
rules are pure and tested. Full list, sources and what is deliberately not ported:
`docs/gm-commands.en.md`.

**Staff tiers** (`StaffRoles`, official permission scale): player 0-49, MOD 50-79, GM 80-99, ADMIN 100; any value
outside 0..100 is a player, as `SCheatCommand::CanRun` refuses it. Each `GmCommandDefinition` carries its `MinRole`
(MOD: moderation, GM: movement and self tools, ADMIN: anything that creates value or changes the world or a role).
`ConnectionInfo.CharacterPermission` is read at world entry. A command above the caller's tier answers exactly like an
unknown one, so its existence is not revealed. **A command never acts on a player of the caller's tier or above**: every
command that names a player resolves it through `GmCommandService.FindTarget`, which answers such a player as absent
(`Player not found.`); a new command naming a player must go through it. `/setrole` (ADMIN) changes a lower tier up to
GM, never its own; ADMIN is granted only by `DevConsole --set-role <character> <role>`. From GM up the status carries
`PlayerGm` and global/whisper lines go out as `CHAT_GM` (6) / `CHAT_GM_WHISPER` (7), **not yet seen in the 7.3 client**.
Every command run by MOD+ is logged under the `StaffAudit` context. Answers go to the system chat line, sender
`@SYSTEM`, type `0x1E` (`CHAT_EXP`), NGemity's convention.

**No command has a path of its own**: `/warp` is `WarpService.Warp`, `/doit` is
`ICombatService.ApplyDamage` with the remaining HP, `/level` raises the cumulative exp to the target's
threshold and lets `LevelingService.ApplyExperience` run the ordinary level-up, `/item` is
`CharacterService.AddItemAsync` after an `ItemSortCatalog.Contains` check, `/joblevel` credits each step's
exact JP cost then calls `LevelingService.ApplyJobLevelUp` (JP balance unchanged, the button's own
sequence), `/learn` is `SaveLearnedSkillAsync` with the JP untouched and ignores the job restriction,
`/buff` is `ISkillCastService.ApplyState` after an `IStateCatalog.Exists` check, and `/immortal` is a
session flag `ICombatService.RollMonsterHit` turns into a zero-damage swing. A command
therefore cannot produce a state the game itself cannot. **The client sends `/battle %u` and `/normal %u` itself** (the
character's or a summon's handle) when it draws and sheathes (official `onBattleMode`/`onNormalMode`): they set the stance
and answer nothing. `/sitdown`, `/battle` and `/walk` are session states carried by
`ActorStatus.ForPlayer`, which now composes PK, sitting, battle mode and walking — **every status send
must pass all four**, the mask being a snapshot.

**Not ported, on purpose**: `/run` (executes Lua, which this repository never does), `/suicide` (it
**shuts the server down** in NGemity, `World::StopNow`), `/regenerate` (spawning needs a mutable
`SpatialIndex`, which the monster infrastructure does not have) and the party commands (no party).
The `&`-prefixed command lists found online do not exist in this client: none of their strings is in
`SFrame.exe`.

`/rate` and `/rates` read and drive the server rates; see *Rates* below. `/speed [value]` (privileged) replaces
the session's stat move speed (`ConnectionInfo.MoveSpeedOverride`, read by `StatService.Compute(info)`, so the
client's own walk, the echo and the peers follow; bounded by the wire byte, 255 × 7); no value resets it.
`/ride`, `/unride`, `/titles`, `/title` and `/subtitle` are player commands; `/granttitle` and `/revoketitle` are ADMIN.
`/job <id>` and `/race <name>` go through `IJobChangeService.ForceJobAsync`/`ForceRaceAsync` (the NPC's saves and
frames; `/race` is `SetRace` with a stone id of 0, which `ApplySkillResetAsync` reads as "no stone"), and `/maxskills`
raises the current and left-behind trees to their maximum through `SaveLearnedSkillsAsync`, one save.

## Rates

The server rates are the `Rates` section of `DevConsole/appsettings.{env}.json` — tracked, one per
server, and **read live through `IOptionsMonitor`**, so an edit applies without a restart — multiplied by
the `/rate` event running on that type. A x5 server in a x2 event runs at x10. `IRateService`
(`Game/Services/Rates/`) is the only reader; the keys, their NGemity origin and the GM commands are in
`docs/gm-commands.en.md`, *Rates*.

- **What they touch**: EXP/JP amounts and gold/chaos chances per kill (`CombatService.AwardKill`), the drop chance and the
  summon-card factor (`GroundItemService.DropForMonster` → `DropRoll.Roll`), the monster respawn delay,
  the ground-item lifetime, and the JP cost of a skill level (`SkillCatalog.Evaluate`) and of a job level
  (`LevelingService`). Separate quest and PvP rates are not exposed. `/rate chaos` and `/rate all`
  include `ChaosDrop`.
- **`Jp` follows `Exp` when unset**, which is NGemity's single `EXPRate` (`World.cpp:529`).
- **Amounts are rounded at random** (`RateMath.ScaleRandom`: 7 × 1.5 gives 10 or 11), which is what
  NGemity's `GetIntValueByRandomInt64` means to do — **its test is always true, so it always truncates**;
  the intent is ported, not the defect. **Costs are rounded up** (`ScaleCost`), so only a rate of 0 is free.
- **A job-level cost of 0 was the "tier capped" signal.** A `JobLevelJpCost` of 0 would have read as capped,
  so `ILevelingService.NextJobLevelCost` became `TryGetNextJobLevelCost(level, out cost)`: `false` is the
  capped tier, `cost` is what is really charged, and `/joblevel` credits exactly that.
- **The card factor is judged on the slot, before group resolution**, like NGemity's `World::checkDrop`
  (`code > 0`): a card reached through a drop group does not get it.
- **Events** replace, never stack (x2 then x3 is x3); a duration is required; they are saved with their UTC
  end to `EventStatePath` (`DevConsole/rate-events.json`, ignored by git), so a restart resumes them with
  their remaining time. An event stops counting at its end even before the tick removes it.
- **`RateEventTicker` announces the end and the reminder** and holds `NetworkService` for the client list,
  like `MonsterAiService`. `RateService` must not: `CombatService` and `GroundItemService` depend on it and
  are injected into `NetworkService` — the DI cycle that only fails at runtime.
- Whether the 7.3 client accepts a learn or a job-level request priced **below its own table** is not
  established: it may grey the button on its own figure, and it always displays its own price.

**Periodic save and purge** (`docs/database-maintenance.md`): every character in the world is saved each
`GameRules:AutoSaveSeconds` (300, the official 30 000 ticks) by `PeriodicSaveService`; the exit save waits for one in
flight. At startup `DeletedRowPurge` removes the rows soft-deleted more than `Maintenance:PurgeDeletedAfterDays` (30) ago,
statements built from the EF model, quest history kept.

**One Telecaster per server.** `Database:TelecasterCatalog` (default `Telecaster`) and
`Database:ArcadiaCatalog` (default `Arcadia`) replace the two names `Program.ConfigureDataAccess` used to
hard-code; `InitialCatalog` is still overridden by them. A second game server sets its own
`TelecasterCatalog`, otherwise it shares the characters of the first.

## Current limitations

- Monsters auto-attack (kill + respawn), idle-wander, drop items at authentic rates, **retaliate when
  hit and aggro/chase/attack the player on sight** (aggressive monsters via `FirstAttack`); not
  summons cast their learned active skills with their own MP, stats, range, cast delays and cooldowns;
  `/hold [handle] [on|off]` stops summon actions and gates following. See
  `docs/packet-specs/socle-invocations-competences-actives.md`. Group aggro follows the official rule; **they walk at their `run_speed` and around the
  `.nfa` obstacles** (paths for chase and return), and a death costs experience. **Monsters cast their single-target,
  state, heal, region and multi-hit skills**, including Lua triggers for casts/states, reinforcements
  (`respawn_near_monster`, no automatic respawn after death) and persisted anti-bot flags
  (`set_auto_user`, account-wide clearing). Area damage includes victims outside caster streaming;
  per-observer handles filter packets and death reaches all monster viewers. Area/multi-hit casts
  validate target and weapon range before costs/cooldowns, including Lua; selection uses interpolated
  player positions. The 148 missing trigger profiles are reconstructed with user authorization
  (105 official aliases, 24 inferred skill profiles, 19 without configured skills). Raid speed, Lua
  flag, inherited layer and regular-monster drop suppression are implemented. Active monster states
  replay after ENTER (`socle-progression-monstres-quetes-titres.md`). **Damage, hit, block, critical
  and attack speed follow the official rules on both sides** (`socle-combat-reel.md`), and so do double
  attack, dual wield, bow aiming (arrows spent), additional damage, reflection and mana shield
  (`socle-mecaniques-combat.md`); elemental resistance from equipment, passive 10006 and states reduces
  skills, additional damage and reflections (`socle-resistances-elementaires.md`). A
  player at 0 HP is dead until `TM_CS_RESURRECTION` (513) brings them back in town, in place with a
  resurrection state, an official resurrection potion (effect 114, part of the lost exp back), another
  player's resurrection skill (504/30501) or, for a duel's loser, type 3 (`socle-mort-joueur.md`); items
  drop at death on a PK server only (`GameRules:PkServer`). Kill
  rewards use loaded EXP/JP, gold and chaos with damage contribution, level penalties and stamina.
  An additional dungeon bonus is configurable (default zero); the PC bang bonus follows the official
  rates (`socle-progression-monstres-quetes-titres.md`).
- Ground items are seen by nearby players; monster drops can be taken by the owner and eligible party members
- NPC dialogs render their original text and static follow-up pages, and **`RunTeleport` triggers now
  warp**; shops, the quest lifecycle and advertised Lua objective/title callbacks also execute.
  Other static dialogue actions still require their corresponding gameplay systems.
- **Field props live the official way** (`docs/packet-specs/socle-props.md`): use count, regen and life
  times, one caster at a time with the prop's own casting time, drops into the bag, item/quest/skill/worn/
  nearby-monster conditions, and the Epic 7 Lua script through the NPC script sandbox
- Skill learning, persistence and the **passive stat effects** work, including the 21 `WeaponMastery`
  skills gated on the equipped main-hand weapon, Shield Mastery (shield worn), Avoidance Expert, the master's summon
  passives and the summons' hunting expertise
- **Casting works for buffs, toggle auras, heals, monster debuffs and single-target offensive skills**
  (physical 30001 and magic 231): MP cost, cooldown, cast delay, duration, expiry, damage, death and
  reward, including region/multi-hit offensive skills and timed ground damage 271.
  **Debuffs move the monster's stats.** `cast_range`, debuff resistance, `state_type` stacking
  (`duplicate_group`, `reiteration_count`) and cast interruption (Escape, damage pushback, stun-like
  states, warp) follow the official server (`socle-lancer-competences.md`). Buff persistence, group/summon
  buffs and HP/MP region healing are implemented (`socle-buffs-groupe-invocations.md`); live client
  validation remains outstanding
- Equipping and unequipping work and persist and feed the stats; level, race, class and job depth are
  judged before 200/281 change inventory (`ItemWearRules.IsWearAllowed`, see *Equipment*).
  The Arcadia backfill is tested on disposable PostgreSQL and awaits startup on the real database.
  Lot 3 is delivered (§12 of `socle-exigences-equipement.md`): worn items are judged again at world entry,
  the spare set and the swap (223) work, and summons wear card-form items
- Stats cover job/JLv/level, equipment, the supported passive skills, active buffs and toggled auras;
  main-title effects apply after selection and reconnect. **Titles are a server addition for this client**: the
  official 7.3 server and client have no title system (it arrives with Epic 8), so the chat is their only window —
  `/titles [progress|<id>]` gives names (the client's own, titles 1-99), effects and progress, `/title <id|0>` and
  `/subtitle` wear them, and an acquisition is announced on the system line and **never worn on its own**
  (`onTitleAchieved`). The catalogue is the official table minus the 73 titles no 7.3 player can earn
  (`tools/export_progression_resources.py`, 185 titles); quest/monster/skill/gold (`gold / 10000`)/PK conditions and
  Lua `update_title_condition` unlock them, and the summon and crafting events too
  (`socle-titres-secondaires-evenements.md`), and so do the official hooks: the highest level reached (9002001, never
  lowered, at world entry and on `LevelChanged`), the Vulcanus boss clears (9002002) and its entrance (5101001, a repository
  decision), the items held (2001, re-read after an `IInventoryChangeFeed` change only when a watched item moved) and the
  cards of one creature on the belt (3801). All 174 non-GM titles have every condition counted in game, Lak Trader
  (9002003, the lak of **one** exchange with a lak trader) and Pet Stacker (3801) included; the 11 GM titles are
  staff-granted. **Card belt (`Game/Services/Belt/`, 214/215/216)**: `TM_CS_PUTON_CARD` (214) puts a bound creature
  card (enhance >= 1/2 on slots 2/3) or one boss card (`GROUP_EQUIPMENT_ON_BELT`, level-checked) onto an open belt slot
  (`BELT_SLOT` + first socket, 0..6), `TM_CS_PUTOFF_CARD` (215) empties a slot, and both send stats then
  `TM_SC_BELT_SLOT_INFO` (216); taking off or replacing the belt empties its cards, world entry revalidates them, and a
  card cannot be both formed and on the belt. Creature belt passives (`EF_BELT_ON_*`, 10035-10038 flat and 10042-10045
  amplifiers) cap each amplified stat at 30% then add +1% per card from two cards on (`BeltRules.Combine`, up to 36%
  with six cards); boss card options and on-hit state procs (`belt-equipment.json`, `tools/export_belt_equipment.py`)
  count while the boss card is within its level range and not worn out (the five skill-granting boss cards' granted
  skills are not modelled). The former `CardSocketService` reading of 214 as soulstone socketing was removed. Migration
  `Version0013_CharacterTitles` persists ownership and counters.
  `ParameterB` resistance bits 0..6
  work for items and states; other B bits remain undecoded. **Stats drive combat**: attack, defence,
  elemental resistance, accuracy, avoid, block, critical and
  attack speed all reach the damage and the swing interval
- Inventory sorting and drag-swap work; the character storage (211/212) moves items and gold between the
  bag and the account storage, capped at 1 000 stacks (`socle-entrepot-or.md`), and the sort order follows the client's tab categories rather than the original
  server's comparator
- The client clock is synchronized and `game_time` carries Unix time, but movement still applies
  `ClientClockOffset` by hand rather than trusting the sync
- **Arcadia holds only what the 7.3 client knows** (2026-10-05, `docs/packet-specs/filtre-ressources-73.md`): items,
  skills, monsters, NPCs, summons and quests filtered against the client's own `db_*.rdb`, states and stats against the
  Epic 7 dump, a row still referenced kept; replay `tools/prune_to_client73.py` after any new `import_epic7.py`
- **Known gaps are listed in one place**: `docs/packet-specs/inventaire-client-73.md`, *Trous connus* — the packets the
  client reads and the server never sends, the combat procs still missing, small gaps, open decisions and what a public
  server still needs. Strike a line there when it is done.
- Features beyond login, character handling, world entry, movement, chat, stats and object streaming
  remain POC work

## Packets

### Event areas (7.3): `TM_CS_ENTER_EVENT_AREA` (15) and `TM_CS_LEAVE_EVENT_AREA` (16)

The retail client loads the event-area polygons itself (`.nfe`, one file per map tile next to the
location/attribute files) and has compiled enter/leave notifications for them, but **no reference
proves that the Epic 7.3 client actually emits 15 or 16**; the client's packet name table has no name
for any id in 14..19. Treat these packets as a redundant trigger, never as the only one: the server
already loads the same polygons (`MapService._eventAreaInfo`, `.nfe`, read as id + polygon list only)
and knows the session position, so it checks containment itself instead of trusting the claim.
`EventAreaService` (`Game/Services/EventAreaService.cs`) does it, from the two dispatch branches in
`GameClient.OnDataReceived` *and* from every position change (move request, region update, change of
location); the packet is 15 bytes: header (7) + `event_area_id` (int32, offset 7) + `area_index`
(int32, offset 11).

Containment is `PolygonF.IsIncluded` (`Game/Maps/X2D/PolygonF.cs`, bounding box + crossing parity),
**not** `PolygonF.Contains`, which only compares against the vertex list. Two port errors in
`LineF.IntersectCcw` made `IsIncluded` answer `false` for every point inside any polygon and had to be
fixed against NGemity (`src/X2D/Linef.cpp`): the crossing test compared `ccw123` against itself instead
of `ccw124`, and the Y precheck compared `l2MinY` against its own maximum instead of `l1MaxY`. Also
`PointF` has no value equality, so the reference's "point equals a vertex" shortcut never fires on a
zone corner; and never test a `PolygonF` against `null` — its `==` overload compares to `null` through
the same operator, so `polygon != null` recurses until the stack dies (`ReferenceEquals` instead).
`new PolygonF(BoxF)` throws `NullReferenceException` because it calls `Set` on the null elements of a
`PointF[]` (dead code path today, `MapService` only clones polygons).

Neither rzu nor NGemity has any server packet for event areas, and NGemity has no handler at all
(15/16 fall into its "unknown packet" debug log). The server therefore sends **nothing** back.
`EventAreaInfo`'s other fields (times, level/race/job limits, six activation conditions,
`count_limit`, enter/leave scripts) are not in the `.nfe`: they mirror the `EventAreaResource` table of
`ArcadiaSchemaPSQL.sql`, which nothing imports, so they are all zero/empty today and
`EventAreaInfo.IsActivatable` stays `false`. NGemity's `Telecaster.EventAreaEnterCount`
(player_id, event_area_id, enter_count) shows the retail server kept a per-character, per-area entry
counter, but the socle persists nothing.

The full spec (offsets, sources, version gating, NGemity deltas, scope, open questions) is in
`docs/packet-specs/socle-zones-evenement.md`.

### Packet 57 — `TM_CS_CHECK_ILLEGAL_USER`

- Client frame of **11** bytes: 7-byte header + `log_code` `uint32` at offset 7. Fixed size, no
  padding, a single field.
- `log_code` is an **rzu** name; the client only sends `0` on the only known emission path.
  Its semantics and what the server does with the packet are not established: deduce nothing from it.
- **No answer**: no server → client frame of this family exists (neither in rzu, nor
  NGemity, nor `op_codes.md`), and the 7.3 client's incoming dispatcher puts 57 on the default
  path. The rzu proxy **drops** the packet.
- Gating: 57 at Epic 7.3, `1057` only from `EPIC_9_6_3` — **do not declare 1057**.
- The 7.3 client **emits** 57 from its internal monitoring (event `game_security_msg`, never an
  action of the player) and shows a message box from the `msgboxdetect_*` /
  `smsq_protect*` vocabulary. What triggers that event is not in the extracted client (anti-cheat
  module missing, `data.000` ciphered): do not conclude that it is never sent.
- Handling: `GameActionPackets.TryReadCheckIllegalUser` (exactly 11 bytes, any other length
  refused and logged at `Warning`), then `log_code` logged at `Debug` and dropped — **no
  answer, no sanction, no disconnect**. Any policy (record, sanction) is still to be
  decided.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Packet 59 — `TM_CS_XTRAP_CHECK`

- Client frame of **135** bytes: 7-byte header (`Length` 135, `ID` 59, checksum 194) + `pCheckBuffer`
  `uint8[128]` at offset 7, **with no length field**. Constant size, no padding, no
  variant: do not align it on `TM_CS_ANTI_HACK` (54), which carries an `nLength`.
- rzu gating: **59** at Epic 7.3, `1059` only from `EPIC_9_6_3` (`0x090603` > `0x070300`)
  — **do not declare 1059**. Its pair is 58 (`TM_SC_XTRAP_CHECK`, same anatomy, checksum 193),
  **not declared**: this server never emits it.
- **No producer of 59 in the 7.3 client** (`SFrame.exe` sha256 `41e0af2e…`: no constructor
  of id 59, the name string is referenced only once, by the id→name table) and **no handler in
  rzu or NGemity**: there is **no logic to port**, only an input bound to hold.
- Handling: defensive read only (`GameXtrapPackets.TryReadXtrapCheck`, exact length, buffer
  returned intact) then dropped — **no answer, no sanction, no disconnect**. The content of
  `pCheckBuffer` is **not established** and is **never** logged: a valid frame only leaves its
  length and the buffer size, at `Debug`; a frame of another length, its length alone, at
  `Warning`, and it is consumed entirely to keep the next one aligned.
- The 7.3 client **parses 58 in an empty `switch` branch**: any answer would have no observable
  effect. "The client does not react" does not mean "the packet is useless": a patched client,
  another region or a third-party module can emit 59.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Packet 60 — `TM_CS_REQUEST` (client → server)

The only **variable** frame of the family: `t` (`uint8`, offset 7) + `command` (`endstring`, offset 8,
`L` bytes + **1 terminal NUL**), **`Length = 9 + L`**, checksum = sum of the first 6 bytes. Gating:
**60** for `version < EPIC_9_6_3`, 1060 beyond — Epic 7.3 keeps **60**; no field has a gating of
its own. Real bound: 32768-byte receive buffer → `L ≤ 32759`.

`endstring` has **no length prefix**: the end of the field is the end of the **datagram**, so
`L = packet.Length - 9`, never "up to the first NUL" and never "up to the end of the buffer". A
frame whose last byte is not the NUL, or of less than 9 bytes, is refused.

The 7.3 client neither names nor emits 60, and has no receive arm (a frame of id 60 falls there into
"unhandled message"): **the server never answers with a frame of id 60**. Neither rzu nor Chihiro has
a consumer; the only known producer is NGemity's supervision tool, which sends `t = 'u'` and
an SQL query, zlib compressed then simply ciphered, hex encoded — it is an
**operator/SQL** channel, not a game channel.

Rule held by `GameRequestPackets` / `GameClient.HandleRequest`: **read and bound, log
`Length`, `t` and the length of `command`, run no command, do not answer, do not
sanction, never log the content**. `t` is **1 byte** — it is **not** a
`ResultCode`. Allow-list and answer stay open policies.

### Chat and regeneration

- **Chat** (`GameClient.HandleChatRequest`, rules of NGemity's `WorldSession::onChatRequest`): normal and
  shout (`TM_SC_CHAT_LOCAL` 21) to the sender and the peers in view; global (4) to everyone; party (0x0A) to the
  players of the same `PartyId` (held by `PartyService`) and guild (0x0B) of the same `GuildId`; **whisper (3)**: the
  target is read **up to the first NUL in its 21 bytes** (`request_id` follows, a nonzero byte was appended to the
  name), the line goes to it alone and the sender gets `TS_SC_RESULT(20, Success | NotExist)`, **never an echo**.
- **Regeneration** (`PlayerRegenerationService`, started by `Application`): every 3 s,
  `(max × percentage / 100 + points) × 3 / 60`, doubled when sitting, at least 1, nothing for a dead player — the
  formula of `Unit::regenHPMP` (`et / 6000` on a 300-tick step). `TS_SC_REGEN_HPMP` (516, **27 bytes**:
  handle, `hp_regen`, `mp_regen`, `hp`, `mp`, all `int32` at Epic 7.3) goes to the player and its
  observers, as the reference broadcasts to the region. NGemity's "3 % or full" accumulation is not
  taken over: one frame per step that changes something.

### Party — chat commands and `@PARTY` lines

- **No opcode**: the 7.3 party window sends `/pcreate`, `/pinvite`, `/pjoin %d %d`,
  `/pleave`, `/pkick`, `/ppromote`, `/pdestroy`, `/pshare`, `/plist` as chat and reads `TS_SC_CHAT`
  of **type 100** (`ChatType.PartySystem`) from sender `@PARTY`. `PartyService` receives them **before** the
  GM commands (`/pk`, `/position` are not among them).
- **Formats of the official server** (`CaptainHerlockServer.exe` from the Part 4 dump, read with its PDB), **not** of
  NGemity, which simplified them: `CREATE|party|leader|0|`, `INVITE|inviter|party|id|password|`,
  `PINFO|id|party|leader|share|max lv|min lv|type|` + one entry per member
  (`handle|name|race|job|HP%|MP%|x|y|2|`, offline `0|name|level|job|0|0|0|0|0|`), `MINFO|`+entry,
  `NEW`, `JOIN`, `LEAVE`, `KICK|party|member|`, `PROMOTE`, `DESTROY`, `MODE`, `LOGIN|party|member|`,
  `LOGOUT`. Rules: only the leader invites/kicks/promotes/disbands/shares, **the leader cannot
  leave**, 8 members, `/pjoin` requires the invitation's password. HP/MP as a percentage truncated to
  the byte, **1 as long as it is nonzero**; `MINFO` broadcast again when a percentage changes (HP, MP, regeneration).
- **Persisted** (`socle-groupe.md` §6): a party survives its members' exit (LOGOUT, then LOGIN and PINFO
  on their return) **and the restart**: `Parties` + `Characters.PartyId` like the official `Party` table and
  `Character.party_id`, written by a single queue after each change (`IPartyStore`), read back before the network opens
  (`IPartyService.LoadAsync`, rules of `PartyManager::loadPartyList`). Only ordinary parties are stored; the
  invitation password is drawn again on reload. `ConnectionInfo.PartyId` always comes from the service. The members
  online within 540 units of the monster share experience, JP and chaos. Gold is shared at
  pickup among members within 400 units of the picker, whatever the mode. Party members
  can pick up the monster's loot; `monopoly` gives it to the picker, `random` draws a
  nearby beneficiary and `linear` rotates among the nearby beneficiaries.
- Sheet, addresses of the official functions, deviations and `UNESTABLISHED`: `docs/packet-specs/socle-groupe.md`.

### Friends and block list — chat commands and `@FRIEND` lines

- **No opcode**, like the party: `/add_friend`, `/del_friend`, `/add_denial`, `/del_denial`, and `TS_SC_CHAT`
  from sender `@FRIEND`, type **140** for `FLIST|name|status|…` (1 online, 0 offline, **2 online but blocking
  the reader**), `DLIST|name|…` and `FSTATUS|name|1|`/`0|`, type **13** for the messages (`@467\v#@friend_name@#\vName`).
  Rules of the official server (`GameMessage.cpp` `onAddFriend`…, `DB_Friends.cpp`): 25 entries, name 4-18,
  `@482`/`@481`/`@478`/`@469`/`@473`, world entry = `FLIST` + `DLIST` + `FSTATUS` to the players who have you as a friend
  (except those you block), exit = `FSTATUS 0`, whisper from a blocked player = `TS_SC_RESULT(AccessDenied)`.
- `FriendService` (in-memory lists of the players in game), `FriendStore` on **`CharacterFriends`** (character ids,
  not the official's names: renaming and deletion follow by themselves; `Version0023_CharacterFriends`).
- **Character deletion**: only a name from the **authenticated** account's list is accepted; before, any
  character could be deleted by its name, and the 2001 list followed the account named in the frame.
- Sheet: `docs/packet-specs/socle-amis.md`.

### Carried weight

- **An item weighs `weight` × quantity, a worn item weighs nothing**; the max (`10 × (level + strength)`, bags,
  states) was already in `StatCalculator`. `ConnectionInfo.CarriedWeight` follows the bag: **`CharacterService`
  publishes after each inventory operation** (`RunInventoryAsync` / `RunPairInventoryAsync` →
  `IInventoryChangeFeed`), the storage too, and `CarriedWeightService` re-reads the online player's bag. A
  new item operation in `CharacterService` must go through these two methods, otherwise the weight
  misses it.
- Effects, all of them the official server's: **walk ×0.5 from 75 %, ×0.1 at 100 %** (`ConnectionInfo.MoveSpeed`,
  for the echo, the peers and the position estimate — no longer the `EchoedMoveSpeed` constant alone; the wire's speed
  byte is the speed ÷ 7, as for monsters, `socle-vitesse-echo.md`);
  **`TooHeavy`** at pickup, purchase (value = code), storage withdrawal, trade and withdrawal from the
  bag. Sheet: `docs/packet-specs/socle-poids.md`.

### Packet 280 — `TS_TRADE` (trade between players)

- **A single 97-byte frame in both directions** (`TM_TRADE`): `target_player` @7, `mode` @11, then
  the 85-byte inventory record @12 — the item is **named by its `uid` @20**, the count (and
  the gold) is @28. Modes 0-11 confirmed by the jump table of the official server's `onTrade`; 2 (`BEGIN`) and
  9 (`PROCESS`) are answers, ignored on input; 11 (`MODIFY_COUNT`) does not exist in NGemity.
- Rules of the official (`CaptainHerlockServer.exe`, §3 of the sheet): target within `g_nRegionSize` (here
  `WorldVisibility.RegionSize`, 180) otherwise `TooFar`, absent → `NotExist`, already trading → `AccessDenied`;
  offer and gold bounded by the pile and the balance; confirmation with both windows locked; weight → `TooHeavy`;
  gold cap → `TooMuchMoney` (53). **The echo of an offer carries the count offered**, not the pile's (an NGemity
  defect).
- Execution: the gold under each session's gold lock, then **`CharacterService.ExchangeItemsAsync`, both
  directions judged before any move and applied with both balances in one save**; any failure
  gives the gold back. **Deviation**: an acceptance must answer a request (the official opens anybody's
  window). PK rule and open storage not modelled. Lobby and disconnect close the trade.
- Sheet: `docs/packet-specs/280-trade.md`.

### Packet 102 — `TM_SC_CANT_ATTACK` (attack refusal)

- **19-byte** frame: `attacker_handle` @7, `target_handle` @11, `reason` **i32** @15
  (`GameStateResultPackets.CantAttack`); id 102 under `EPIC_9_6_3`, no gated field.
- Order of `onAttackRequest` (official source `GameMessage.cpp`): dead attacker → nothing; **3** `NOT_OWN`;
  **1** `NOT_EXIST` and **5** `NOT_ACTABLE` (replaced by an `EndAttack` if an attack is in progress); **32**
  `NOT_ENOUGH_BULLET` (bow/crossbow **of a player** without arrows); a sitting player stands up; **6** `ACCESS_DENIED`
  if `IsAttackable` is false (mount, casting, fall 9001, `EF_MEZZ`/`EF_TRANSFORMATION`/`EF_MISC` states listed
  in `AttackMechanics.BlocksAttack`, fear). 32 and 6 leave through `Connection.Send` whatever the session state.
- In the middle of a volley, the last arrow stops the attack **silently**. The 7.3 client only shows a message for
  32 (no. 334). Sheet: `docs/packet-specs/102-cant-attack.md` (§10 for case 6).

### Packet 203 — `TM_CS_DROP_ITEM` (item dropped on the ground)

- **`TM_CS_DROP_ITEM` (203) is implemented**: fixed frame of **15 bytes** — 7-byte header, `item_handle`
  `uint32` at offset 7, `count` `int32` at offset 11 (rzu gating `version >= EPIC_4_1`, so
  `int32` at 7.3; the packet moves to 1203 only from `EPIC_9_6_3`). No position is
  sent: the ground item is created at the player's position (`ConnectionInfo.X/Y/Z/Layer`), without
  scatter, with the lifetime of monster drops (120 s).
- **Answers**: `TM_SC_DROP_RESULT` (205), **12 bytes** — `item_handle` copied back then `isAccepted`
  `uint8` — preceded on success by `TM_SC_ENTER` (70 bytes, ground item, `BuildEnterItem`) then
  by `TM_SC_ERASE_ITEM` (209, 20 bytes for one `handle`/`count` pair, `BuildEraseItem`). The removal
  goes through `CharacterService.RemoveItemAsync`, which judges the refusals and bounds the count **in the same
  exclusive section** as the removal (an equip handled in between cannot slip in), and
  returns what was really removed: `isAccepted = true` is only acknowledged in that case (NGemity acknowledges `true`
  even when `popItem` failed — a defect not to replicate). No success `TS_SC_RESULT`, no 254/255.
- The dropped item is seen by the players around and has an **empty pickup order**, as on the official (only a
  monster's loot gets an order, `StructMonster::SetPickupOrder`): anybody takes it at once
  (`socle-partage-objets-sol.md`, 2026-10-05 rereading).
- **Verifiable caveats** (sheet §7): the emission of 203 by the 7.3 client is not proven (partial annotation
  table); the emitting gesture (no `SInput*Drop*` class); the droppability flag
  (`flag_drop` / `item_use_flag` bit 15) is not usable in the repository and **no "not
  droppable" refusal is implemented** — the client already refuses locally (`smsg_dump_fail`); `count > pile`
  is bounded (a settled choice, NGemity refuses as a whole).
- **A worn item is refused** (`WearInfo != None` → `205 { handle, 0 }`,
  `GroundItemDropRules.IsEquipped`): no reference does it, but without this refusal the row is
  deleted while neither 202 nor 287 leaves, and the model and the stats keep the worn item.
- NGemity's "bound summon card" guard is ported: `ItemGroup.Summoncard = 13` matches
  `GROUP_SUMMONCARD = 13`, and the guard tests **bit 31** of the retail bitset
  (`GroundItemDropRules.SummonFlagMask = 0x80000000u` = `ITEM_FLAG_SUMMON`). Beware the trap:
  `ItemFlag.Summon = 31` is the bit's **index**, not the mask, and `ItemFlag.None = -1` is every
  bit once read as `uint` (it is excluded explicitly). The guard stays inert as long as nothing
  writes that bit (`AddItemAsync` sets no flag).
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Packets 211 / 212 — character storage (`TM_SC_OPEN_STORAGE` / `TM_CS_STORAGE`)

- **The character storage (`TM_CS_STORAGE` 212 / `TM_SC_OPEN_STORAGE` 211) is implemented.** The
  `212` (client → server) is a fixed frame of **20 bytes**: 7-byte header, `item_handle` `uint32` at
  offset 7, `mode` `uint8` at offset 11 (0 = items inventory→storage, 1 = storage→inventory,
  2 = gold inventory→storage, 3 = gold storage→inventory, 4 = close) and `count` **`int64`** at
  offset 12 (rzu gating `version >= EPIC_4_1_1`). The `211` (server → client) is **7 bytes at
  7.3, header only**: rzu's `maxStorageItemCount` field only appears from `EPIC_7_4`
  (`0x070400`), so its default `10000` is **not** a 7.3 capacity. Both ids move
  to 1211/1212 only from `EPIC_9_6_3`.
- **Trigger: a dialog action, not a client window.** 20 NPCs of the 7.3 catalogue
  (`DevConsole/npc-dialogs.73.json`, contacts `NPC_Storage_*`) offer a menu entry whose
  trigger is `open_storage()`, and the 7.3 client carries that literal itself. The server must therefore
  recognize it in `NpcDialogService.Select`, as it already recognizes `RunTeleport`, then send
  `211` + the content as `TM_SC_INVENTORY` (207, same chunks as the inventory) + the
  `storage_gold` property. No Lua is executed.
- **The storage belongs to the account, not to the character**: rzu (`DB_StorageItem.cpp`) and
  NGemity (`CharacterDatabase.cpp:93-97`) both write
  `account_id = ? AND owner_id = 0 AND auction_id = 0 AND keeping_id = 0` on the **same** item
  table as the inventory (which is `account_id = 0 AND owner_id = ?`). The repository's `ItemStorageEntity`
  is the **auctions'** storage (`StorageType` 1..4/30..34), not the counter storage.
- **Answers and refusals**: no success acknowledgement for the 212 (NGemity only does `Save(true)`) — the
  item frames (207/255/254) and the gold properties are what informs the client; refusals are
  `TS_SC_RESULT` carrying id **212** and a copied `item_handle`, with NGemity's real codes
  `NotActable` (5), `NotExist` (1), `AccessDenied` (6), `TooMuchMoney` (53), `NotEnoughMoney` (10).
  **Correction of a premise**: NGemity declares `NOT_ACTABLE_WHILE_USING_STORAGE` (51) and
  `TARGET_IS_USING_STORAGE` (88) but **never** sends them; the 7.3 client can display them, so
  using them stays possible, but it would be a repository choice and not a port.
- **Verifiable caveats** (sheet §7): the 7.3 client's tolerance to a payload after the header of the
  `211` is not established (the strict 7-byte form is sent); the storage's **maximum capacity**
  at 7.3 is established by no source (rzu's `10000` is ≥ 7.4, the client's layout
  is not extracted) and **no server bound is invented**; the exact gesture that emits the
  `212` was not identified; mode 4 (close) must be accepted without an error but must not
  be the only path that releases the server state; the persistence of the storage gold is still to
  be decided (NGemity diverts an item row of code 0 — a visible defect not to replicate).
- **Delivered since (2026-10-02, `socle-entrepot-or.md`)**: capacity of **1 000 piles** (`StorageRules.Capacity`,
  refusal `TS_SC_RESULT(212, 11)`), gold modes **2/3** judged like the official (`NotEnoughMoney` then
  `TooMuchMoney`, caps `GoldRules`: 10 000 000 000 carried, 100 000 000 000 stored), the stored gold **per
  account** in `AccountStorageGolds`, written with the carried gold in one save, and sent as `storage_gold`.

### Packet 253 — `TM_CS_USE_ITEM` (using an item)

- Client frame of **47** bytes: 7-byte header, `item_handle` at 7, `target_handle` at 11,
  `szParameter` on 32 bytes at 15. The parameter is consumed for its size only: its
  content is not established.
- A success consumes **one unit**, except for type `ItemBaseType.Use` (6, reusable, 404
  resources) like NGemity's `Player::UseItem`. The pile update leaves **before** the result:
  `TM_SC_UPDATE_ITEM_COUNT` (255, `item_handle` + `count` int64, 19 bytes) or, on the last
  unit, `TM_SC_DESTROY_ITEM` (254, `item_handle`, 11 bytes) and the row deleted through
  `DeleteItem`.
- Then the answer in **two** frames, in this order: `TS_SC_RESULT` (253, `Success`,
  `item_handle`) then `TM_SC_USE_ITEM_RESULT` (283), which sends both handles back.
- Only the item's level is judged: `use_min_level` → `LimitMin`, `use_max_level` → `LimitMax`,
  the cap tested before the floor as in NGemity's `Player::IsUseableItem`. An unknown
  or unowned handle gives `NotExist`.
- **`ItemResources.ItemUseFlag` is the `item_use_flag` bitset** (`ItemBase::Flag`, `ItemLoader.cpp:176`) and the
  members of the `ItemUseFlag` enum are **bit indices** (`ItemUseRules.HasFlag`), not masks — established by
  the data: the 12 items with bit 23 (`UsableInOnlyHuntaholic`) are the "Bear Road exclusive" items. Only
  bits 22/23 (HuntaHolic, `socle-huntaholic.md` §7) and 24/25 (Deathmatch) are judged; `ItemUseCatalog.UseFlags`
  reads them from the table.
- NGemity's `ACCESS_DENIED` refusal on the item type is **dead code**
  (commented `&& false`, `WorldSession.cpp:1327`): do not port it.
- **Applied effects** (`ItemUseService.ApplyEffects`, after the result): `IncHp`/`IncMp` (1/2, flat
  value), `IncHpPercent`/`IncMpPercent` (101/102, `var1` is a **ratio**: 0.10 = 10 %), `AddState` (6,
  `state_id`/`state_level`/`state_time` in seconds), and `Skill` (5): a recovery skill
  `AddHpByItem`/`AddMpByItem` (509/510, amount = `var3`) gives HP/MP back, otherwise `ISkillCastService.ApplyItemSkill`
  casts a buff or a heal without the learning guard. `DevConsole/item-use.73.json`
  (`tools/export_item_use_catalog.py`, 1 788 Epic 7 consumables) overrides the database fields and carries
  these recovery skills. **Bags** (effect 94 `GenerateItem`, 982 items): content drawn **before** the consumption
  (item, drop group or rupees), unknown content = `NotActable` and the bag kept (sheet, *Sacs*).
- **Return scroll and feathers** (sheet, end): their spell (6007/6020/6021, `SkillCastKind.Return`) is **cast** by
  `ISkillCastService.CastItemSkill` before the consumption (`CastSkill` of `onItemUseEffect`), the scroll is spent at
  use, a feather at the moment of the spell (`ReturnItems`), which leaves a way-back feather (910009, position in
  sockets 0-2). **Every item skill with a cast time, a target or an effect outside the direct path is
  cast** (`IsCastItemSkill`: debuffs, damage, 401 `RemoveBadState`, 304 `CastingCancel`, 6 `RespawnMonster`, 314
  `StateByItem` paid in items); an item spell is never learned and has no spell cooldown (`!m_hCastItem`).
  Instant buffs, heals and resurrections keep `ApplyItemSkill`.
- **Mount by item** (`docs/packet-specs/socle-monture-objet.md`): effect `TOGGLE_STATE` (8) wears the item in
  `WEAR_RIDE_ITEM` (22) and sets its `EF_RIDING` (200) state without an end, or removes it if this worn item set it;
  refusal `AccessDenied` to a rider or in a dungeon, **before** the acknowledgement. `Riding.ItemRiding` (speed
  `value_0 ÷ 7`, no more attack or spell, fall on death, on a hit, in a forbidden place, when the item is taken off) is
  derived from `ConnectionInfo.ItemRide` **and** `ActiveBuffs`: a state removed by any path dismounts.
- **Reuse delay**: by `cool_time_group` **1 to 40 only**, `cool_time × 100` ticks, like
  NGemity (`Player.cpp:2091-2092`, `2165-2166`); a group 0 arms no delay (18 Epic 7 items have a
  `cool_time` without a group: a delay the client cannot display would refuse a use it
  shows as ready). Refusal = `CoolTime`. `TM_SC_ITEM_COOL_TIME` (217, **40 × `uint32` of remaining time**,
  167 bytes, group `g` at index `g − 1`) leaves at each arming and at world entry.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Crafting and enchanting base — `TM_CS_MIX` 256, `TM_CS_SOULSTONE_CRAFT` 260, `TM_CS_REPAIR_SOULSTONE` 262, `TM_CS_TRANSMIT_ETHEREAL_DURABILITY` 263 / `…_TO_EQUIPMENT` 264

Full sheet and references: `docs/packet-specs/socle-artisanat-objets.md`.

- **Structural base**: `CraftingSocleService` reads the frame at its 7.3 size, bounds it, resolves each
  nonzero handle against the character's inventory, then **refuses** (`InvalidArgument`, value 0) — the
  crafting engine does not exist. No rate is rolled, no socket is touched. Since the
  resources lobe (next section), 256 is **resolved** against `MixResource` before that same refusal.
- **7.3 sizes**: 256 = `15 + 6N` (`N <= 9`) · 260 = 27 · 262 = 31 · 263 = 11 · 264 = **11**.
  The `target` field of 264 and the `type` field of 257 are gated `EPIC_8_1`: the 8.1 frame of 264
  is 12 bytes and **must stay refused**.
- **256, offset 13 = number of material slots** (length of the array written by the sender), not
  a recipe id; the base compares it with `(Length - 15) / 6` and refuses a divergence.
- **Null sentinels**: empty slots (4 stones of 260, 6 handles of 262, absent target of
  256) are written `0` and are **never** resolved — a zero is not a missing item.
- **257 and 261 are server → client** (`SessionPacketOrigin::Server`): their receive arm
  logs and drops them. A `GamePackets` member without an arm reaches the final `throw
  Unknown Packet Type` of `GameClient.Receive`, which **breaks the receive loop**:
  enumeration and dispatch change together.
- **259 has two directions**: rzu and NGemity declare `TS_SC_SHOW_SOULSTONE_CRAFT_WINDOW` there (server → client),
  `op_codes.md:86` and `ClientPackets.h` put `TM_CS_DONATE_REWARD` (client → server). Only the second
  is declared (`docs/packet-specs/259-donate-reward.md`); the socketing window is not emitted, and 260
  (`SoulstoneCraftService`, `docs/packet-specs/260-soulstone-craft.md`) cannot be tested end to end
  without the NPC contact trigger.
- **Still to be decided before any engine** (detail at the end of the sheet): success rate, fate of the
  sockets on failure, `price / 10` cost, unit of 264's `rate`, relation between
  `mix_type` 801/802/803 ↔ 263/264.

### Crafting base — resources and resolution (lobe A) — `MixResource` / `EnhanceResource`, 256 and 257

- Delivered: `MixResourceEntity` + Arcadia migration `20260926132113_AddMixResource`, `MixResourceCatalog`,
  `EnhanceResourceCatalog` (`EnhanceResources` table, present since `Version0001`), `ItemMatchCatalog`,
  `MixResourceMatcher`, wired into `CraftingSocleService`. A 256 is **resolved** against the table then
  **refused as before** (`InvalidArgument`): a rule found is logged at `Warning` ("resolves to
  mix rule N … effects not implemented"), a frame without a rule at `Debug`. **No 257 frame is sent**
  as long as the effects do not exist. The catalogues are loaded at startup, after the migrations.
- **Both tables are empty until they are imported**: the delivered import goes through `MigrateDatabase`
  (SQL Server), but the local CSV export carries `MixResource.csv` and `EnhanceResource.csv`, importable like
  the skill columns. Without data, every 256 ends as "no rule".
- **Resolution = mechanics, not policy**: walk `MixResource` in table order,
  `sub_material_count == N`, check the target, match the materials and post-arrange (code 19).
  **Trap**: the reference matches **by position** (`MixManager.cpp:263`, same index); the
  **permutation** matching of the port comes from `getProperMixInfoSub` (`:300-318`), **never called** — dead code,
  like `CreateItem`. Position or permutation is **not established** at 7.3: to be settled by a client test.
- **109 columns of `MixResource` read by position**, never by an isolated name (`ArcadiaSchemaPSQL.sql:471-582`,
  `ObjectMgr.cpp:1108-1146`); `sub_material_count` is exactly the number of nonzero groups. Keys:
  `MixResource.id` unique (754/754, without a key in the reference schema); `EnhanceResource` with the composite key
  `(enhance_id, local_flag)`, the dump's unique index on `enhance_id` alone being contradicted by its content.
  **Plural** table names (the EF migrations are the authority, `ArcadiaSchemaPSQL.sql` is only a reference).
- **257 at 7.3 = 11 + 4M bytes** (count `u32` @7, handles @11+4j); `type` is gated `>= EPIC_8_1`.
- **Traps of the reference, not to be ported**: the infinite loop of `procEnhanceFail`
  (`MixManager.cpp:459-501`), `max_enhance = 0` over the whole data (the enchantment cannot succeed),
  `mix_value_02/03 = 0` for the 154 rows of type 101 although the code draws `irand(value[1], value[2])` from them.
  `CHECK_*` codes: **11, 12 and 15-18 refused**, **8, 9, 13, 14 implemented**, **19 and 20 decided at the
  post-reordering** (20 by a constant `false`, like the reference); the frame's quantity is
  replaced by 1 when no code 10 checked it, like NGemity.
- **Engine (batch L2, §14-15 of the sheet)**: `CraftingEngine` (pure) runs 101 (cube, gain drawn in
  `[mix_value_02, mix_value_03]`, chance `percentage[enhance]`, failure by `fail_result`: 1/0/4 → `FAILED` bit
  and sockets kept, 2 → destroyed at +3 or less otherwise −3, 3 → −3 with a floor of 0), 103 (cube + powder, +1,
  failure −1), 311 (bit 0 := `mix_value_03`) and 501 (clears bit `mix_value_01`, 3 = `FAILED`); 102 combines two cards
  of the same skill and enhancement (retail conditions 24/25), consumes the cube and produces a separate unit
  at +1; failure `SkillCard`: destroyed up to +3, otherwise a new unit at −3. **601
  `MIX_CREATE_ITEM`** (2 610 recipes) creates items, drop groups included (`socle-titres-secondaires-evenements.md` §4).
  **All the other Epic 7 types follow the official `MixManager`** (`socle-artisanat-objets-officiel.md`): creature
  cards 104/105, level 2xx/3xx, recycling 401/402, appearance 603, elements 701/702, sockets 703/704, ethereal
  durability 801-806 (the character's ethereal stone included). It **replaces** the NGemity choices of 2026-09-29:
  materials **arranged** and not matched by position, conditions 11-38 judged, all the materials of 101/103 consumed,
  the official `procEnhanceFail` (1 empties the sockets except on a belt, 0 and 4 do nothing). A plan carries mutations,
  copies, creations and the stone, applied in one save (`ApplyMixAsync`). An item is born at its maximum ethereal
  durability and **wears in combat** (`EtherealWear`, `socle-usure-chute-scripts-pnj.md`); the inherited 0s were filled
  once (`Version0021_EtherealDurabilityBackfill`), so **0 means worn out** (no more stats). The application writes
  everything in one save, **only if the target is still in the state the craft was decided on**. Answer: 255/254 per
  pile, 207 for the target, then 257 (target on success, empty on failure). Matching **by position** in that first
  version.
  `Crafting:LocalFlag` = 1; data through `tools/Import-CraftingResources.ps1` (9.4 CSV), `Percentage` up to 25.
  Sheet: `docs/packet-specs/socle-artisanat-ressources.md`.
  Supplement for 102: `docs/packet-specs/socle-artisanat-cartes-competences.md`; a pile can supply both
  cards, the remaining units keep their enhancement, 257 reports the new handle only
  on success. `ItemMatchFields.SkillId` comes from the resource, the quantities and states of the materials
  are checked again under the inventory lock before any change.

### Packet 304 — `TM_CS_SUMMON` (summon request by card)

- **The 7.3 client does not emit it**: summoning goes through the creature summoning spell
  (`db_string.rdb:34762`, skill 4001, `EF_SUMMON = 601`; unsummon 4002, `602`), so through
  `TM_CS_SKILL` (400). The client *names* 304 in its id → name table but has no message class
  to build it, while it has one for 303, 323 and 452. NGemity does not handle it either
  ("Got unknown packet").
- 7.3 layout: 7-byte header + `int8_t is_summon` (7) + `ar_handle_t card_handle` (8-11), **12 bytes**.
  The meaning of the two fields is not established: they are read raw (`GameActionPackets.TryReadSummon`,
  a frame under 12 bytes refused, a longer one read on its first 12) and only
  logged at `Debug`. **No answer**, no summoning, no card consumption.
- `1304` is this packet's 9.6.3 id (`version >= EPIC_9_6_3`). At 7.3, `1304` is
  `TM_CS_AUCTION_BIDDED_LIST`: it must **never** be declared as a summon request, and a
  test ensures it — it may be declared under its auction name.
- Detail and caveats: `docs/packet-specs/304-summon.md`.

### Packet 324 — `TM_CS_GET_SUMMON_SETUP_INFO` / answer `TM_EQUIP_SUMMON` (303)

- 7.3 = id **324**, **8 bytes**: 7-byte header + `show_dialog` (1 byte at offset 7). rzu remaps it to
  1324 from `EPIC_9_6_3`; the 7.3 client hard-codes the id (`0x144` at VA `0x48c662`,
  `Length = 8` at `0x48c66d`).
- The client emits it when the **creature formation window opens** (Alt + R, button
  `button_formation` or `button_common_quick_creature_edit`, interface command
  `req_summon_formation`). Before this batch the id was not declared: each opening left an
  `Undefined packet ID: 324` and the window without an answer.
- `show_dialog` is not constant (negation of client setting 44): the server reads it and returns it in
  `open_dialog`, never sets it itself.
- **Answer: 303 alone**, 32 bytes, `open_dialog` at offset 7 then six handles at offsets 8, 12, 16,
  20, 24, 28 (NGemity `WorldSession.cpp:692-695`, `Messages.cpp:122-135`). No database write.
  `BuildEquipSummon(slots, openDialog)` serves both sites: world entry passes `false`.
- The six handles (**card** handles) come from `ConnectionInfo.SummonSlots`, set by
  `CreatureService` at world entry (translated from the summon sids of `CharacterEntity.SummonSlotItemIds`)
  and at each formation, emptied by `ClearCharacterSession`. The world-entry 303 leaves **after** the
  301s of the formed summons (`SendCharacterInfo`), so from `CreatureService.OnWorldEntryAsync`, no longer
  from the `GameActions` bootstrap.
- **303 goes both ways.** The client also emits 303 (constructor VA `0x48cd10`, 32 bytes,
  `open_dialog = 0`, six `card_handle`) when the player confirms the formation; without an arm, it reached the
  `throw` (observed in game: two `Unknown Packet Type` right after the window opened).
  `GameClient.HandleEquipSummon` reads it (`TryReadEquipSummon`, exactly 32 bytes), logs it and
  hands it to `CreatureService.EquipAsync`, a port of `StructPlayer::EquipSummon`: only the player's cards
  carrying `ITEM_FLAG_SUMMON` (bit 31, tamed card) are bound, within the limit of Creature
  Control (1801), a summon that is out cannot be removed, and the resulting formation is
  **always** sent back with the `open_dialog` received.
- The final `throw` now carries the id (`Unknown Packet Type 303`): the error names the orphan packet.
- **A bound card names its creature at offset 71 of the item record** (`Items.AppearanceCode`, the
  official's `summon_code`): the 7.3 client reads every creature portrait there. Written at taming, at
  evolution and resynchronized at world entry (`CreatureRules.SyncCardSummonCodes`, sheet §16).
- Detail and caveats: `docs/packet-specs/324-get-summon-setup-info.md`.

### Passives that put a state in combat (2026-10-05)

`Combat/StateProcs` loads skill effects 10048..10062 and reads the triggers of the
active states 26, 36..39, 3201..3211 and 3311. `CombatService.NotifyHit` receives the hits, criticals,
evasions and blocks of players, summons and monsters; death/kill stay in the existing damage
and reward paths. Conditions shared with the energy in
`AttackProcConditions`: weapon, integer probability, HP, mask, element; `_KILL_TAG` for death.
`CastInterrupts.ApplyCombatState` joins the existing stacking, stats and broadcast engine,
with the right source/pulse and the official MP cost. No DI cycle, no migration, no new opcode.
Trigger 314084 puts 314085, whose end raises the dead player where they fell (3321, `AfterPlayerStatesRemoved`).
Sheet and limits: `docs/packet-specs/socle-passifs-etats-combat.md`. Tests: `StateProcsTests`,
`EnergyProcsTests`, `ServiceGraphTests`.

### Packets 450/451/452 — skill levels of the cards

452 (11 bytes, card handle at +7) now answers **451**, from
`GameMessage.cpp:9919-9945` of the official 2015 server: base levels really learned,
empty list for a card without a summon, NotExist result for an absent handle.
451 = **9 + 5 × count**, no handle and no cooldown; 403 stays the loading/learning one.
**450 is commented out in the official**: declared and consumed without effect, no structure or
answer invented. Details: `docs/packet-specs/450-skill-level-list.md`,
`451-skill-level-list.md`, update at the head of `452-summon-card-skill-list.md`.

### Packets 322/323 — renaming a summon

322 = **11 bytes**, a single handle; window opened by the tamer's official Lua,
owned target kept in session, borrowed mounts refused (`RidingKind = 2`).
323 = **26 bytes**, name only, authorization consumed once. Price `level × 1000`,
name of 4 to 18 ASCII characters and banned words checked; name/gold saved together,
refund on failure. Property 507 to the master, name 30 to its observers if the summon
is out. An old progress save no longer rewrites its name.
Details and `UNESTABLISHED`: `docs/packet-specs/322-show-summon-name-change.md`.

### Packets 512/514 — target and SP

512 = **11 bytes**, the single target of the receiving player. `GameClient.SetTarget` sends it to the player alone but
no longer has a caller: `/passist` only writes the official ASSIST line (with the monster handles translated),
like `onPartyAssist`, whose C++ does nothing else. No 511/512 echo loop.
514 = **15 bytes**, handle + two int16 (SP/maxSP), to the master alone: loading,
recalculation, evolution and SP change. Base 1000, the master's 10031/10032 bonuses,
options/states of bit 23 read as MaxSP on the summon. SP saved in
Summons.Sp, Lua setter bound and bounded. Sheets: `512-target.md`, `514-sp.md`.

### Packets 3003/3004 — Lua windows

Official functions `dlg_special(window, trigger, argument[, name])` and
`dlg_general(text[, name])` bound to the NPC/props/areas sandbox. 3003 = **13 + W + A + T**,
3004 = **9 + L**: UTF-8 lengths in bytes, no NUL sent, total limit 1024.
Sent after the script and its save succeed; callback 3001 advertised exactly,
consumed once, usable without an NPC. An input window that adds parameters to the
callback still needs its own validation. Sheets: `3003-show-window.md`,
`3004-general-message-box.md`. This 7.3 SFrame routes 3004 despite rzu's "Since 7.4" note.

**Native windows** (`socle-fenetres-script.md`, `ScriptWindows`): `secret_dungeon_confirm_window`,
`instance_dungeon_confirm_window`(2), `dungeon_raid_confirm_window`, `recall_feather_confirm_window` (item 112,
`RecallFeatherService`) and `number_input_window` (`show_channel_set`), callbacks measured in `SFrame.exe` and accepted
by strict equality, once. **`warp_to_instance_dungeon`/`warp_to_secret_dungeon` teleport without a window**;
only `enter_instance_dungeon`, `enter_secret_dungeon`, `leave_instance_dungeon` and the raid of `enter_dungeon`
open one (`NpcDialogService.OpensConfirmation`), and no Epic 7 Lua calls the first three.

### Taming and summoning creatures — step 0 (sheet `docs/packet-specs/socle-apprivoisement-invocation.md`)

- The three creature spells are **4001** (summon, effect 601), **4002** (unsummon, effect 602) and **4003**
  (taming, effect 603): the ids are settled by the *effects* and the *numbers* (the 9.4 export and the
  7.3 client's table give the same `cost_mp` 60/5/80 and the client carries on 4003 the two taming
  coefficients 0.06/0.03). **Trap:** the 7.3 client's labels are shifted by one
  (`50004001` = "Recall Creature", `50004002` = "Creature Taming") and "Summon Creature" is an orphan there
  (`40065065`); never deduce a spell's id from its name. `4004` (a second spell of effect 603) does not exist
  in the 7.3 client.
- `TM_SC_TAMING_INFO` = **310** at 7.3 (`1310` from `EPIC_9_6_3`, not to be declared), 16 bytes:
  `mode` @7, `tamer_handle` @8, `target_handle` @12. Modes: 0 start, 1 abandon, 2 success, 3 failure. It is
  **broadcast to the monster's region**, not to the tamer alone.
- The bound card is an item of group 13 (`Summoncard`) whose `flag` field (@34 of the 75-byte item
  pattern) carries **the retail mask** `0x8000_0000` (`ITEM_FLAG_SUMMON`); a taming in progress uses
  `0x2000_0000` (`ITEM_FLAG_TAMING`). `ItemFlag.Summon` is 31 (a bit index): writing the member instead of the
  mask breaks the reading of `GroundItemDropRules` and the client.
- The card a target requires comes from `MonsterResource.taming_id` → `SummonResource.card_id`.

### Taming, formation and summoning — delivered (sheet §15, official server)

- **Source: the official server** (`GameProc.cpp` `SetTamer`/`ClearTamer`/`ProcTame`/`AllocNewSummon`,
  `StructPlayer::EquipSummon`/`DoSummon`), not NGemity. Data: `DevConsole/creature-catalog.73.json`
  (`tools/export_creature_catalog.py`: 147 Epic 7 summons and their stats, prefix/suffix names, names of the
  2,037 tameable monsters), `ICreatureCatalog`. Service: `Game/Services/Creatures/CreatureService.cs`,
  pure rules in `CreatureRules`.
- **4003**: official codes in order (5, 90, 91, 92 HP not full, 93 no empty card, 70 already in progress),
  310 to each player who sees the monster with **its own** handle and a `TAMING_*|name|` line (type 100, `@PARTY` or
  `@SYSTEM`), a **5 min window renewed by each hit** of the tamer, abandoned (310 mode 1) beyond it or
  when the monster goes home. At death: 500 units at most, draw `taming_percentage × (var0 × lv + var1 × enh
  + 1)`; **success = no loot** and a new bound card (`ITEM_FLAG_SUMMON`, `Taming = 18`) with its
  `Summons` row, in one operation; failure = one card consumed.
- **`CombatService` does not depend on the creatures**: it calls `ICreatureEvents` (`CreatureEvents`, a mediator
  `CreatureService` attaches to), otherwise the injection cycle would only fail at startup.
  `Tests/Host/ServiceGraphTests.cs` builds DevConsole's container with `ValidateOnBuild` to catch it.
- **4001/4002** target the formed **card**; the main summon is sent back before the next one, comes back at
  login (noise 50) and follows the warp. Walk (`TM_CS_MOVE_REQUEST` on its handle, `speed_sync`) and
  attack (`TM_CS_ATTACK_REQUEST` on its handle): its damage goes through `ApplyDamage` **in the master's name**.
  **The server never makes a summon walk to its target**: out of reach it sends the master a 102
  `TOO_FAR` (1 per second, `StructSummon::onCantAttack`), on which the client starts the creature's attack again and
  walks it there (`SCreatureStateMachine::OnNetInput`); without it the creature did not move (`102-cant-attack.md` §11).
  **The reach is the player's** (`CreatureRules.SummonInReach` → `CastRules.InRange`, ×1.2 or ×1.5), and a creature
  still walking is not judged (§12): without the margin, a creature stopped at the edge got TOO_FAR forever.
- Deviations (sheet §15.5): `Summons` row created at the taming, `ITEM_FLAG_TAMING` kept in session.
- **Follow-up delivered** (`socle-invocations-progression.md`): official stats (`stat_id`, `CreatureEnhance`,
  `CreatureLevelBonus`, coefficient 0.7 + Creature Mastery, the master's combat level), hunting experience
  shared within 525 units and JP per level, hits taken, death (penalty, recalled after 60 s, dead until its
  resurrection) and regeneration; skill trees per summon (402 on its handle, 403 at loading and 452→451 at the flip,
  `SummonSkills` table); `/ride` mount (320/321, Creature Riding 11001, 30 % fall); taming card
  mirror; evolution at 50/100 (307); pages of the creature keeper. **Equipment** (200/201 on a
  summon handle, `socle-equipement-invocation.md`): card-form items (bit 0), at the summon's
  level, `CreatureEnhance.slot_amount` slots; the item keeps its summon slot in
  `WearInfo` with `EquippedBySummonId`, so **every player-side read goes through
  `ItemWearRules.IsWornByPlayer`/`IsWornByPlayerAt`** — otherwise a summon's item at slot 0 passes for
  the player's weapon.

### Pet — 350-352, world entry, filter 355

- `TS_SC_ADD_PET_INFO` (351) is **42 bytes at 7.3**, while rzu and NGemity declare 38: the
  client reads a 5th `int32` after `code` (`SFrame.exe` @`0x66f600`, window `packet+7`…`+0x29`), a method
  calibrated on the 301, whose read window is exactly rzu's 39 bytes. This 5th field is named
  by no source (`unknown`), and `code` is **not** unified with `pet_code`: no reference says so.
- The pet enters the world through `TS_SC_ENTER` (3), `type = ET_NPC (1)`, `objType = EOT_Pet (7)`:
  **95 bytes**, `master_handle` @64, `pet_code` @68 (8 bytes `EncodedInt<EncodingRandomized>`, the same
  writer as `npc_id`/`summon_code` — checked in `TS_SC_ENTER.h`), `name` @76 on 19 bytes. The summon's
  `enhance` (@95) **does not exist** for a pet.
- It leaves through `TM_SC_UNSUMMON_PET` (350), 11 bytes, `handle` @7: the client finds the actor, checks
  `objType = 7` and removes it itself. `TM_SC_REMOVE_PET_INFO` (352) has the same shape but **closes the
  creature window**: the two are not interchangeable. The `TS_SC_LEAVE` (9) sent after the 350
  is there by symmetry with the summons, without proof that it is needed.
- 350, 351 and 352 are server → client (the client builds none of them), but each one has a
  "log + drop" arm in `GameClient.cs`, without which a declared id would reach the final `throw`.
- `PetWorldService.Enter`/`Leave` sequence 351 → 3 and 350 → 9 and **decide nothing**: placement,
  stats (`max_hp` is not `hp`), `race`, `pet_code`, `cage_handle` and the two open `int32` of
  the 351 come from `PetWorldEntry`, supplied by the caller.
- **Its caller is the cage** (`PetSummonService`, sheet §15). A cage (group 18, type `Use`,
  reusable) carries the `SummonPet` effect (90) **without a pet in its values**: the pet is the row
  of `db_pet.rdb` whose `cage_id` is the item. **Source: the 7.3 client's table**, 106 pets and 106 distinct
  cages, exported by `tools/export_pet_catalog.py` to `DevConsole/pet-catalog.73.json` — **not**
  the 9.4 export, which reuses 27 cages for two pets. After the acknowledgement of the 253, one pet at
  a time: the same cage puts it away, another cage swaps it. It appears at its master's feet, `cage_handle`
  = handle of the cage used, `pet_code` = the client's `id`; it follows a teleport (`FollowWarp`), not the
  walk.
- **The flow is the official one** (sheet §18, `StructPlayer::Login`/`AddPet`/`SummonPet`/`onSetPetName`): the 351
  **registers** an owned pet in the client's registry (@`0x4be8d0`), which will bind the `TS_SC_ENTER` of that
  handle. One 351 per cage of the bag at login (`SendPetInfoAsync`), the handle kept for the session
  (`ConnectionInfo.PetHandles`), `code` = the pet's id; a new cage is registered at its first
  use. Calling it now only sends the 3 under that handle. The earlier batches sent 3 then 351 with
  `code = 0`, which would explain the "not summoned" pet of §17.4. **The crash measured at §16 (351 then 3,
  `code = 0`) stays the risk to check first in game.** The values without a source (level 1, HP 100, MP 0,
  `unknown` at 0) are in `PetSummonDefaults`. `SummonWorldService.Enter` sends 301 then 3.
- `ActorStatus.ForPet()` is 0, like the summons.
- **It follows, picks up and has a name** (sheet §17). `PetBehaviorService` (250 ms, `NetworkService` for the
  client list alone) makes the pet walk towards **its master's destination**
  (`ConnectionInfo.DestinationX/Y`, last waypoint of the `TM_CS_MOVE_REQUEST`), within 2 m, without
  sending a `TS_SC_MOVE` again as long as the target has not drifted by 3 m, and recalls it beyond 540 units.
  **The pickup radius comes from the "Collect Items" skill (effect 10047, `var1` in metres: 5/10/15)**,
  **× 12 units per metre** (NGemity's rule for every skill range); the pet takes its master's
  loot through the manual pickup, **`item_taker` = the pet and no `TS_SC_RESULT`**. **Filter
  355 follows the client's rule** (sheet §19, `PetPickupFilter`): one bit per item `type` — Consumable 0x01
  (`Supply`), Soulstone 0x02, Cube 0x04, Card 0x08, Gear 0x10 (`Armor`), Etc 0x20 —, `0x3f` "All" compared for
  equality (the only one to let `Charm` through), `Use` always picked up, default `0x1f`. No official server reads
  the 355: the client filters its own collection and sends a 204 whose `taker_handle` is the pet, which
  `GroundItemService.TakeAsync(client, taker, item)` judges from the pet (`onTakeItem`). The name lives in `Pets` (one row
  per cage); a pet never named gets the **353 on its handle** **instead of coming out**, item 920010
  (`RenamePet`, 120) opens it again, refused **before consumption** without a pet out; the 354 is only accepted
  for a handle that was offered (`PetNameOffers`), with **the rule of character names** (4-18 letters/digits,
  banned words); refusal = `@1105`/`@1106` + `TS_SC_RESULT(354)`, success = `TS_SC_CHANGE_NAME` (30, 30 bytes,
  `handle` @7, `name[19]` @11) to the master and the observers, then the result.
- `TM_CS_SET_PET_FILTER` (355, 15 bytes, `handle` @7, value @11) is emitted by the client's "Pickup Filter"
  window (`PET_PICKUP_FILTER`); declared and read, no answer.
- 353/354 (the pet's name) have their own sheet and their own branch.
- Detail and caveats: `docs/packet-specs/socle-familier-pet.md`; tests: `Tests/Game/PetWorldTests.cs`.

### Packet 408 — `TM_CS_REQUEST_REMOVE_STATE` (cancelling a state)

- **`TM_CS_REQUEST_REMOVE_STATE` (408) is implemented**: fixed frame of **15 bytes** — 7-byte header,
  `target` `uint32` at offset 7 (handle of the creature whose state window is displayed),
  `state_code` `int32` at offset 11 (the `StateId`). No field gating: rzu only versions
  the id (408 for `< EPIC_9_6_3`, 1408 beyond), so **408 at 7.3**. The click on a state icon
  in `window_main_state_h_effect.nui` emits it (the 9.4 tooltips say "double-click to
  cancel"), and the client only builds it for a state whose flag word carries `1 << 5` —
  `StateTimeType.EraseOnRequest = 32`, the same bit as NGemity's `AF_ERASE_ON_REQUEST`. **That flag
  was read by no projection of the repository**: `StateEffectFields` only carries
  `Id`/`EffectType`/`Values`, and `StateCatalog` only loads the states with a stat effect (`EffectType`
  1 or 2) while `ActiveBuffs` holds others — hence the second projection
  `GetEraseOnRequestStateIds` → `IStateCatalog.IsEraseOnRequest`. The packet's knowledge lives in
  `docs/packet-specs/408-request-remove-state.md`.
- **`state_time_type` had never been imported**: `StateResources` carried `0` on all 1,949
  rows, like all its scalar columns except `EffectType`/`Values` (the NOT NULL literals trap,
  once more), so the guard refused **everything**. `tools/Import-StateResourceColumns.ps1`
  (modelled on `Import-SkillResourceColumns.ps1`, from the CSV) imports the 20 scalar columns: 63
  states carry bit 32, 350 are `IsHarmful`. Trap: `StateTimeType` is a `short` enum
  (`smallint`) and state 201085 is `33150` (bit 15, beyond any declared flag) — the script
  stores the 16-bit pattern as is (two's complement), which keeps every bit for the `&` test.
  **No aura and almost no castable buff carries the bit**: in game it is tested through `/buff`.
  **Validated in game on 2026-09-23** with 164401 (Strength Boost): icon, double-click on the icon →
  removal and stats restored; 13472 (without the bit) does not cancel. 41102536 (Guardian of Gaia)
  applies its stats but **shows no icon** in this client (a 9.4 id unknown to 7.3, see
  *Buffs*): it therefore cannot be cancelled through the window, and the removal of `max_hp`/`max_mp` through the 408
  was not observed — only that state of the cancellable set touches max HP/MP.
- **Answer**: `TM_SC_STATE` (505), **63 bytes**, `state_level`/`end_time`/`start_time` at zero —
  it is exactly `BuildStateRemoval`, already validated in game at expiry; NGemity encodes the removal
  the same way (`Messages.cpp:1105-1123`). Followed by `SendStatRefresh` (`RefreshBuffs` +
  `TM_SC_STAT_INFO`/`TM_SC_PROPERTY`), then `TS_SC_RESULT` tagged 408 `Success` (a repository choice, isolated
  in `SkillCastService.RemoveState(client, request)`). On failure, `TS_SC_RESULT` tagged 408
  (`NotExist`/`NotActable`, `InvalidArgument` for a frame of another length) without any side
  effect: the packet has no dedicated answer in the whole protocol.
- **An aura cancelled this way must be undone like an aura**: cut `ActiveAuras` and
  send `TM_SC_AURA` (407) with `false`, as `RemoveAura` does at the toggle. Without it, the client
  keeps the aura icon lit although the server removed it. **The aura group of the plan is an
  `int?`**: group `0` is a real group (see *Toggle auras*), and the first version, which used it
  as "no aura", left an aura of group 0 on in `ActiveAuras`.
- No broadcast: the states only leave to the connection of the player concerned, here as for
  expiry and toggling (NGemity broadcasts to the region — an assumed deviation).
- **Verifiable caveats** (sheet §7): the actual emission of the frame by the client is not
  proven by reading alone (the last hop internal message → socket is not resolved, the opcode
  appears in no immediate of the `.text`); the exact triggering gesture; whether a third-party
  target is legitimate (`window_target_state_h_effect.nui` exists) — decision: only accept one's
  own handle; no sentinel value "all states" — decision: unknown code =
  `NotExist`; the client judges bit 32 on **its own** state data, which nothing has read.

### Death and respawn of the player character

The Epic 7.3 client **declares** `TM_SC_DEAD` (504) but its dispatcher frees it **without effect**
(no handler: the id→name table of `SFrame.exe` maps 504 to `TM_SC_DEAD` and the case `cmp $0x1f8`
jumps straight to the freeing tail). No server→client death packet therefore exists:
the player is dead when its hit points are at 0, published by `TS_SC_ATTACK_EVENT` (`target_hp`)
and by the `hp` property. This file's earlier sentence ("there is no TS_SC_DEAD in this
version") must be read that way.

The client asks to respawn with `TM_CS_RESURRECTION` (513): fixed frame of **12
bytes**, `handle` (uint32) at offset 7 and `type` (int8) at offset 11. At 7.3, `type` replaces the
pre-6.1 pair `use_state`/`use_potion` (which would make 13 bytes): 0 = respawn in town,
1 = by state, 2 = by item, 3/4 = competition/deathmatch. NGemity compiles as `EPIC_4_1_1`, so
its `WorldSession::onRevive` reads `use_state`/`use_potion` and ignores `type`: to be translated, not
copied.

`TM_SC_STATUS_CHANGE` (`500`) with `1 << 8` is the dead flag **of a monster**: for a player
handle the same bit is `TCS_FlagSitdown`. Never send 500 + `1 << 8` for a player.

The full sheet (client-side sequence, NGemity deviations, split, caveats) is in
`docs/packet-specs/socle-mort-respawn.md`.

The base is in place: `TM_CS_RESURRECTION` (513) is decoded (12-byte frame, any other size
refused rather than read), the character respawns at its **return point** (`rx`/`ry`, see *Return
point*) on layer 0 with its HP/MP at the maximum,
and a monster drops a target fallen to 0 HP (a player's HP no longer has a floor of 1). The
server still emits no death packet.

**The "state" way (513 type 1, `RT_UseState`) is delivered** (`docs/packet-specs/socle-effets-resurrection.md`):
a port of NGemity's `Unit::ResurrectByState`. The dead player must carry a state of effect `SEF_RESURRECTION`
(**109**, `StateEffectType.Resurrection`) put while alive — state 13472 of buff 3472 (job 112),
or `/buff 13472` to test. The state of the **highest level** is kept, HP given back
`(value_0 + value_1 × level) × max HP` (floored at 1, borrowed from `Unit::Resurrect`), MP
`(value_2 + value_3 × level) × max MP` added to the MP kept, then the state is **consumed**
(`ISkillCastService.RemoveState`) and 513 answers `Success`. **In place, without `Warp`**, unlike
the town. Without a state: `NotActable`. Death removes no state here, so the state put before death
is still there.

**The "item" way (513 type 2, `RT_UsePotion`) is delivered**: the dead player consumes a resurrection
item from the bag and comes back **in place**. The item → skill link is neither
`ItemResources.SkillId` (empty, and reserved for skill cards) nor `ItemEffectInstant.Resurrection`
(4, on no item): it is the effect slot `ItemEffectInstant.Skill` (5), `var1` = skill,
`var2` = level (NGemity `Unit::onItemUseEffect`). The Resurrection Scroll 603002 carries
`opt_type_0 = 5`, 6001, level 1 — **10 % of max HP** (`SKILL_RESURRECTION`: `max HP × var0 ×
level`, `max MP × var1 × level`; 30501 has its own formula). `ResurrectionItemCatalog` only keeps
skills 504/30501 that target a character (`UseOnCharacter`, column `tf_avatar`): on the
real data, 603002 is the only item. Answer: 255 (or 254 on the last unit), `hp`/`mp`, then
513 `Success`; without an item, `NotActable`. `ConnectionInfo.ResurrectionInProgress` refuses a second
request while the first awaits the database, otherwise two grouped requests would consume two
scrolls. In-game test: `/item 603002`, `/die`. **Ways 3 and 4 are not arenas**: the
battle arenas (4701+) are all `Since EPIC_8_1` and do not exist at 7.3
(`socle-arenes-bataille.md`); `RT_Compete` belongs to the duel (4500, delivered) and `RT_Deathmatch` to the
Deathmatch (4250, delivered): each answers `NotActable` outside its own place.

### Return point, start by race and town teleporters

Sheet: `docs/packet-specs/socle-point-de-retour.md` (Epic 7 Lua `Live`/`trunk`, `GetLastTownPosition`).

- **The return point is the official pair of flags `rx`/`ry`**, stored in `Characters.FlagList`
  (`rx:6650`, an existing column, no migration), held in session in `ConnectionInfo.RespawnX/Y`
  (`RespawnLayer` = 0) and **written as soon as it changes** (`ICharacterService.SaveReturnPointAsync`). A type 0
  resurrection goes back there, `/home` too. `ReturnPointRules` (pure) carries all the official coordinates,
  `ReturnPointService` applies them.
- **Creation** (`on_first_login`): start on the Island of Trainees by race (Deva 164474/52932, Asura
  168356/55399, Gaia 164335/49510), return = start ±30. **Login** (`on_login`): without `rx`/`ry`, the
  race's town. **Level 5** (`on_player_level_up`, once per gain with the level reached): the island's camp.
  The Lua's "level 18" branch is dead code (a string compared with a number) and is not ported.
- **Town teleporters**: their dialogs were missing from the catalogue. `tools/export_town_teleporters.py`
  adds them from the Epic 7 Lua (9 contacts + Gaia chatter, NPCs linked by the Epic 7 `contact_script`);
  the island's teleporter (3005) is built by `TownTeleportRules.BeginnerTeleporter` (quest 1025, job
  depth). `Binding_*` sets the return point and answers through `message()` (`@SCRIPT`, type 40). `RunTeleport`,
  `RunTeleport_Begin_TO_City` and `RunTeleport_City_To_Camp` **charge their cost** (`PropAction.Cost`,
  `@90010008` without enough gold) and scatter the arrival by 10 or 100 units. The shortcut to the guild
  dungeon is omitted (trigger not served), the island's channels are not modelled (layer 0).
- **No world-entry cutscene can be triggered**: the 7.3 client's `SGameCutScene` player is
  only built by the loading screen and the lobby (sheet §4), and neither the official server nor the protocol
  has a trigger.

### Packet 550 — `TM_CS_GET_REGION_INFO` / answer `TM_SC_REGION_ACK` (11)

- 7.3 = ids **550** (CS) / **11** (SC): rzu remaps to 1550/1011 from `EPIC_9_6_3`
  (`TS_CS_GET_REGION_INFO.h:9-11`, `TS_SC_REGION_ACK.h:11-13`); `EPIC_7_3 = 0x070300` is under
  `0x090603`. NGemity compiles as `EPIC_4_1_1` and confirms the low branch.
- **15 bytes on both sides**: 7-byte header, `x` (float) @7 and `y` (float) @11 for the request
  (size confirmed by the client constructor VA `0x684b60`, `Length = 0xf`); `rx` (int32) @7 and
  `ry` (int32) @11 for the answer. No other field, no handle.
- The 7.3 client builds the 550 itself in `SGameWorld::Process`, at each **region border
  crossing** — not at each step: it is not a stream, and the client does not ask again
  as long as its pair of indices has not changed (caches `0xc4f6e0` / `0xc4f6dc`).
- **Divisor: `WorldVisibility.RegionSize` (180)**, the value announced at login in
  `TS_SC_LOGIN_RESULT.RegionSize` (`GameActions.cs:128`). **Never** `WorldOption.RegionSize`
  (150): it is the client's pre-login default (global `.data` `0xc20508`), and using it makes
  the client's visibility window drift by a factor 6/5.
- Division **truncated towards zero** (`(int)(x / 180f)`), never rounded; **do not** cast to `uint`
  (a negative position would become a huge index).
- `rx`/`ry` are the indices of **the client's** region grid (7 × 7 window, radius 3), not
  terrain block ids. They are computed on the `float`s **received in the 550**, not on
  `ConnectionInfo.X/Y` (which can lag by one move).
- Answer **to the requesting client alone**, never broadcast. `Length != 15` → log + drop, without
  `TM_SC_RESULT`; `ConnectionInfo.CharacterHandle == 0` → log + drop.
- NGemity never reads the 550 (`WorldSession.h:59-122`) and pushes the 11 on its own initiative
  from `World::enterProc` (`World.cpp:287-302`): an assumed deviation, the push stays out of scope.
- Still open (see the sheet): is the 11 indispensable, does it ask again after a warp,
  150 vs 180, size check on the client side.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Actor status and PK mode (sub-base)

`status` — the creature information of `TM_SC_ENTER` (3, offset 26) and `TM_SC_STATUS_CHANGE`
(500, `handle` @7 then `status` @11, 15 bytes) — is a **complete snapshot of the actor, never
a delta**: publishing a single bit turns all the others off. It is therefore no longer composed by hand:
`ActorStatus.ForPlayer(bool pkModeOn)` / `ForMonster(bool dead = false)` / `ForNpc()`
(`Game/Network/Packets/Game/ActorStatus.cs`) is the single point of the four send sites
(`GameActions` twice — world entry and frame 500 —, `CombatService` at the monster's death, and
`GameSpawnPackets.BuildEnterCreature`, whose status became a parameter). The bits live in
`CreatureStatus` (`Game/Network/Packets/Enums/CreatureStatus.cs`) with their rzu source:
`PlayerPkOn = 1 << 11` is the **only** bit of the PK mode, and `1 << 8` means "dead" for a monster and
"sitting" for a player — never send a death mask on a player handle.

`ConnectionInfo.PkMode` carries the session state: read from `Characters.PkMode` in
`GameActions.OnLogin`, set back to `false` by `ClearCharacterSession`, written by
`CharacterService.SaveProgressAsync` (hence the `bool pkMode` parameter). No migration: the
column has existed since `Version0001_TheBeginning`. The protocol has **no PK server packet** —
`800` and `801` (header-only frames) follow the official countdown (`PkModeService`, 10 s to
turn it on in a PK field, 30 s to turn it off, a second request cancels; `socle-pk-compte-a-rebours.md`),
each with its `TS_SC_RESULT`, then `PkMode` changes and the mask goes out again through
`GameClient.SendActorStatus`, which goes through `ForPlayer(info)` and also reaches the observers. The PK mode
opens combat between players only if both are in a PK field (`PkFieldService`, `.nfl` polygons
and `WorldLocation.LocationType`). An unknown place is protected; `GameRules:PkFieldsEverywhere` stays a
debug option, off. Offensive skills, areas, immorality and the PK/DK counters are delivered:
see `docs/packet-specs/socle-pvp-terrains-competences-immoralite.md`. Bloody starts at 100 points,
Demoniac at 1,000; the `immoral` property carries the points multiplied by 10,000. The three values
are saved with the progress in the existing columns, without a PvP migration.

The offset tests of both frames are in `Tests/Game/PkModeStatusTests.cs`.

### Location and weather — 900/901/902/903 (`TM_CS/SC_CHANGE_LOCATION`, `TM_SC_WEATHER_INFO`)

Sheets `docs/packet-specs/901-change-location.md` and `902-weather-info.md`. `PlayerLocationService` ports
`StructPlayer::ChangeLocation` and `WorldLocationManager` of the official server:

- **901** (15 bytes, `prev_location_id` @7, `cur_location_id` @11) leaves **at each** check, location changed or not:
  on the 900 (the client's position kept within 120 units of the estimate, otherwise the estimate), at world entry,
  at the end of a warp and every 30,000 ticks. The location comes from `MapService.GetLocationId` (`.nfl` polygons, lowest
  priority), held in `ConnectionInfo.LocationId`.
- Location changed and known: **902** with its weather, PK mode cut outside a PK field (`IPkModeService.LeavePkField`: at
  once in a deathmatch/arena, 30 s elsewhere, a pending activation cancelled), duel ended out of the field (2) and on a
  battlefield (5).
- **Weather**: `weather_change_time` is in **minutes** (× 6000 ticks, `LocationLoader`); draw 0..99 on
  `weather_ratio[slot][weather]`, slot = a 12 h cycle of the local time of `game_time` (2:30 dawn, 4:00 day,
  8:30 evening, 10:00 night); a change goes **only to the players of the location**. The 903 answers with the current
  weather.
- The 902's `region_id` is a `WorldLocation.id` (`x × 10000 + y × 100 + n`), never a visibility region
  index; the table has one row per `(id, weather_id, time_id)`, folded by `WorldLocationService`.

### Packet 1202 — `TM_CS_EMOTION` (emotion)

- 7.3 = ids **1202** (CS) / **1201** (SC): rzu remaps to 2202/2201 from `EPIC_9_6_3`
  (`TS_CS_EMOTION.h:8-10`). NGemity compiles as `EPIC_4_1_1` and does not see that gating.
- Client frame of **11** bytes: 7-byte header, `emotion` (int32) at 7. Answer of **15** bytes:
  7-byte header, `handle` (uint32) at 7, `emotion` (int32) at 11. No array, no string.
- The emotion value is **opaque**: the 7.3 client resolves it itself (14 animations `emote_*`,
  14 icons `icon_emotion_0001..0014`, 11 client messages `smsq_emotion_*` id 700…710). The server
  sends it back as is — **never** write an emotion → animation table or an interval
  bound: the order of the ids is not established (the interface asset is in the archives
  `data.001..008`, absent).
- The server answers with a plain **echo**: `handle` = `ConnectionInfo.CharacterHandle`,
  `emotion` unchanged, checksum recomputed. **No `TM_SC_RESULT`** is identified for 1202, and
  no refusal is invented on the value.
- The receive loop only guarantees `Length`/`Checksum`: the size guard (11 bytes) is
  in the handler, and it answers with a `Warning` alone.
- Scope: the 1201 goes to the actor **and** its observers (`SendToObservers(…, includeSelf: true)`),
  since players see each other.
- No handling in NGemity or rzu (0 occurrences): nothing to port. Not to be confused with
  `CHAT_EMOTION` (0x5, a chat type received by the gateway, `IrcClient.cpp:189`), which is not the
  emotion's vehicle.
- Still open (see the sheet): does the client emit 1202 or a `CHAT_REQUEST` of type
  `CHAT_EMOTION`; the real range of the 1201.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Instance games base — 4250-4253 and the HuntaHolic family 4000-4012

**17 opcodes, all `X(<id>, true)` in rzu: none is renumbered at 7.3.** They only exist
from `EPIC_6_3` (4250-4253, 4011, 4012), and `EPIC_7_3 = 0x070300 > EPIC_6_3`, so all are
valid. Full sheet: `docs/packet-specs/socle-instances-jeu.md`.

**The trap of this family is the gating of 4253's fields**:
`TS_SC_INSTANCE_GAME_SCORE_REQUEST` carries five `version >= EPIC_8_1` fields
(`battle_arena_point`, `battle_arena_mvp_count`, `battle_arena_record_classic/slaughter/bingo`,
32 bytes in all). At 7.3 the packet is **23 bytes**, not 55: `holicpoint` at 7,
`bearroad_ranking` at 11, `deathmatch_kill_count` at 15, `deathmatch_death_count` at 19. The 7.3
client reads 16 bytes of payload — it is the source of truth.

**Sizes to hard-code** (source: rzu + the 7.3 client's constructors):
4250 = 11, 4251 = 7, 4252 = 7, 4253 = 23; 4000 = 11, 4001 = 23 + 38·N, 4002 = 45,
4003 = 56, 4004 = 28, 4005 = 7, 4006 = 48, 4007 = 15, 4008 = 7, 4009 = 11, 4010 = 7,
4011 = 7, 4012 = 7. The strings of 4003/4004 are **fixed** buffers of 31 and 17 bytes
(NUL included); the `ar_time_t` of 4009 is **4 bytes**; the stride of 4001's array is **38**.

**`TM_CS_INSTANCE_GAME_ENTER` (4250) is an answer of the client**: the client copies into its
payload an `int32` read from the incoming message that triggers it. The server can therefore not
provoke it as long as that message is not identified (`UNESTABLISHED` (b) of the sheet).

**Do not port NGemity**: the 17 opcodes are declared there and never handled, and the block
`Skill.cpp:1418-1433` (`INSTANCE_GAME_ENTER`, `WARP_TO_HUNTAHOLIC_LOBBY`, `INSTANCE_GAME_EXIT`)
is entirely commented out. Skills 64818 and 64827 are defined but never called.

**Already in place in Navislamia**: `CharacterEntity.HuntaholicPoint` /
`HuntaholicEnterCount` (`CharacterEntity.cs:51-52`), `PartyType.HuntaholicParty`,
`StateTimeType.EraseOnQuitHuntaholic`, `ItemEffectInstant.IncHuntaholicPoint`,
`ItemUseFlag.CantUseInHuntaholic`, and the HuntaHolic/InstanceDungeon resource tables
(`ArcadiaSchemaPSQL.sql`). The work is purely protocol.

**Minimum base**: 4250/4251/4252 + 4253, the only opcodes without state and testable alone. Split
into 6 packages (S1…S6): §5.4 of the sheet.

**Batch S1 implemented** (`3fc8b8c`): the 4 ids `TM_CS/SC_INSTANCE_GAME_*` are in `GamePackets`
**and** routed in `GameClient.OnDataReceived` (none reaches the final `throw`), the sizes
11 / 7 / 7 / 23 are in `Game/Network/Packets/Game/GameInstanceGamePackets.cs` and locked
by `Tests/Game/InstanceGamePacketsTests.cs`.

**Deathmatch is implemented** (`Game/Services/Deathmatch/`, `docs/packet-specs/socle-match-a-mort.md`, 2026-12-18):
an embedded catalogue of the 8 zones (`deathmatch-resources.json`, `tools/export_deathmatch_catalog.py` from
`DeathmatchResource.csv`: 7 ranked brackets `type=1` 1–300 + 1 free zone `type=2`, a single layer 0), detection by a
location of type 11 (`WorldLocation`), `4250` types 1/2 → spells `64816`/`64817`, `4251` → `64827`.

- **Entry** is refused as `onInstanceGameEnter` does (secret dungeon, instance, siege or raid, attack team with a member
  in one, Abaddon; **the PK mode does not refuse**). It keeps the HP/MP and the position (flags `hx`/`hy` of `FlagList`,
  `ConnectionInfo.DeathmatchEntry`), **removes for good** the states without `NotErasableOnEnterDeathmatch` (bit 10)
  except the auras, then gives full HP/MP + `PROTECTING_FORCE_OF_BEGINNING` (`201085`, 20 s blocking attacks both ways).
- **Exit and reconnection** clean the `EraseOnQuitDeathmatch` states (bit 9) and the `UsableInOnlyDeathmatch` items
  (bit 25), give back the HP/MP only and **bring the player back where the entry spell was cast**, at the return point
  when that is not known. `PlaceAtLoginAsync` receives the placement already decided (HuntaHolic lobby, unknown position)
  and only changes it in the arena.
- **In combat** every player is an enemy, there is no EXP/loot/immorality loss, the killer heals 30 %, wear is 5 % on both
  sides, the announcement `@9244` (`CHAT_NOTICE`) goes to the players who see the loser, and the counters `kill`/`dead`
  are persisted in `Characters.FlagList` and served by `4253`. Resurrection `513` type 4
  (`ResurrectionType.Deathmatch`) stays in the arena with `201085`.
- **Guards**: items bits 24/25, states bit 11 (`NotActableOnDeathmatch`), party
  (`ERROR_IN_DEATHMATCH`/`ERROR_TARGET_IN_DEATHMATCH`), duel, recall feathers, booth. The static healing props `126001`
  (`64815`, `REGION_HEAL_BY_FIELD_PROP`) are handled by `SkillCastService.PropHeal`.

**HuntaHolic is delivered** (`docs/packet-specs/socle-huntaholic.md`, `Game/Services/Huntaholic/`, a port of
`HuntaholicManager`), its lobby (4000 → 4001/4002) included: rooms of a type 3 party (`name<N_h>`, `/p*` commands ignored), hunt on the layer of the
room number (`MonsterWorldState.SpawnInstanceMonster`), score 1/5/10/150, maximum, end, rewards (points
`ceil(advantage × score)`, EXP/JP, items), abandon penalty (an entry and state 313205), exit by warp, official
disconnection and resurrection, 4250/4251 through the spells **cast by the server** 64818/64827 (`SkillCastKind.InstanceGame`),
NPC `go_to_huntaholic` (1 000 gold) and JP boxes. Points and 12 entries/day (06:00) in session, saved with
`Characters.LogoutTime`. `WarpService.Warp(client, x, y, layer)` changes layer; `IHuntaholicEvents` links combat,
warp, spells and resurrection without an injection cycle. 4008 is declared (its own arm). **Leaving HuntaHolic** goes back
to the return point `rx`/`ry`, removes the `EraseOnQuitHuntaholic` states and gives the entry HP/MP back; items with bits
22/23 of `item_use_flag` are refused inside / outside (sheet §7). **Healing props** (§8): placed on the room's layer at
the start (`IDynamicFieldProps`, layer props `FieldPropService` streams), single use, back after `regen_time`,
erased at the maximum and at the end; their spells 64807 (9502, 30 % of HP to allies) and 64806 (9503, area 5 %/3 s for
30 s) are `SkillCastKind.PropHeal`.

### Packets 240 / 250 — NPC market (`TM_SC_NPC_TRADE_INFO` / `TM_SC_MARKET`)

- 7.3: **240** is the echo of **a single** transaction — `is_sell` (`int8` at 7), `code` (`int32` at
  8), `count` (`int64` at 12), `price` (`int64` at 20), `huntaholic_point` (`int32` at 28, present because
  `>= EPIC_5_2`), `target` (`uint32` at 32): **36 bytes**, without `arena_point` (`>= EPIC_8_1`).
  **250** opens the window — `npc_handle` (`uint32` at 7), `uint16` count at 11, then rows of
  **16 bytes** (`code` `int32`, `price` `int64` absolute, `huntaholic_point` `int32`): `13 + 16n`.
  **Compact** form: rzu adds `4n` ungated final bytes the client does not need
  (`count << 4` from `+0xd`, `0x66ffa5`).
- Both ids are **strictly server → client**. Like `TM_SC_REGION_ACK` (11), they have in
  `GameClient.cs:803-811` an "anomaly" arm that logs at `Warning` and does `continue`: never
  let them reach `_ => throw new Exception("Unknown Packet Type")`.
- **240 is produced by the purchase (251, `MarketTradeService`) and the sale (252, `MarketSellService`)**.
  The gold goes through `TryDebitGold`/`AddGold`; the purchase sends the pile bought as 207 before the result.
  The sale does not check that a merchant is open (sheet 252).
- The merchants' trigger is the **truncated** literal `open_market(` (176 entries of
  `DevConsole/npc-dialogs.73.json`): `PropScript.Parse` accepts it **with or without** the closing
  parenthesis and returns `PropActionKind.OpenMarket` with the market name, empty in the truncated form.
  `NpcDialogService.Select` routes to `MarketService` and **leaves the current dialog**.
- `MarketService` only sends 250 if the name resolves a **non-empty** catalogue; otherwise it refuses at
  `Warning` — never an empty window, no known producer of a 13-byte `250` (`n = 0`).
- The catalogue comes from `DevConsole/market-catalog.73.json` (section `"MarketCatalog"`, 4 404 rows,
  90 markets) through `MarketCatalogOptions` / `MarketCatalog`: grouped by `name`, sorted by
  `sort_id` (tie = file order), ordinal comparison, rows with a null `code` left out.
  `price` is the **absolute** price, not the database's `price_ratio` (multiplied by the base price at
  opening, `ObjectMgr.cpp:851`); `huntaholic_point` = `trunc(huntaholic_ratio × ItemResource.huntaholic_point)`
  (official `onMarketInfo`): the `bearload_*` shops are paid in points, debited with the gold
  (`NotEnoughHuntaholicPoint` 58).
- **Data: `tools/export_market_catalog.py`**, from the Epic 7 Part 4 SVN repository (see *Source data*).
  The rows come from `MarketResource.rdu`, price = `floor(price_ratio × ItemResource.price)` of the same
  era, rows whose item is absent from the 7.3 client's `db_item.rdb` left out (104). Each dialog's
  market name comes from the server Lua (`open_market( 'name' )`, 20 dialogs) or from a naming rule
  written in the tool (30); the `flat_sum_*` variant (server without a paid shop,
  `cash_usable_server == 0`) replaces its twin, and the names are compared case-insensitively like the original
  `_CI_` collation. 34 dialogs stay without an identifiable market (8.1 arena, rank accessories,
  `astarot`/`island`/`sealine`, HuntaHolic…) and keep their truncated trigger, refused.
  `PropScript` strips the quotes from the name.
- A packet's durable knowledge goes in its sheet `docs/packet-specs/<id>-<name>.md`, not here.

### Security number — 9004/9005, auth 40001/40000

Official port: `docs/packet-specs/socle-numero-securite.md` and individual sheets.
`GameRules:UseSecurityNo`, `UseSecurityNoForStorage`, `UseSecurityNoForDeletingCharacter`
= false; `CheckStorageSecurityAlways` = true (`GameRule.cpp:106-109`).
Storage mode 1, deletion mode 2: wait for the positive auth answer; result 18 tied
to 9005 or 2003 on a wrong code (`GameMessage.cpp:11499-11545`).
**Never convert the code to a string and never log it.** MD5(salt + code) comparison
in constant time; dedicated column `Accounts.SecurityNoHash`, an auth migration idempotent
on the old EnsureCreated schema, `PasswordHash` preserved. `SecurityNo:Salt` on the AuthServer side.
The frames received AND the buffers sent through `Connection.SendSensitive` are wiped.
An answer only resumes the operation of the session it came from; local delay of one minute.
First code / replacement / removal: the AuthServer tool `--security-no-set <account>`
(masked input), `--security-no-clear <account>`, without starting the listeners.
The client management 9006-9012 exists in SFrame but the official 2012 handlers are not
established and the 2015 block is commented out: bounded sizes, wiping and a NotActable refusal,
no auth write transport invented. See the sheet's caveats.

### Commercial storage base — `TM_SC_COMMERCIAL_STORAGE_INFO` (10003), `TM_SC_COMMERCIAL_STORAGE_LIST` (10004), `TM_CS_TAKEOUT_COMMERCIAL_ITEM` (10005)

- 7.3 = **10003 / 10004 / 10005**: rzu moves this family to 9003/9004/9005 from
  `EPIC_9_6_3` (`TS_SC_COMMERCIAL_STORAGE_INFO.h:12-13`, `…_LIST.h:20-21`,
  `TS_CS_TAKEOUT_COMMERCIAL_ITEM.h:12-13`) and `EPIC_7_3 = 0x070300` is under `0x090603`.
  **Trap**: at 7.3, 9004 and 9005 already mean the "security number" family
  (`op_codes.md:270-271`) — never use them as ids of this base. No field of these three
  packets is gated by version.
- Sizes, as delivered: 10003 = **11 bytes** (`total_item_count` u16 @7, `new_item_count`
  u16 @9) and 10004 = **9 + 10 × n** (`count` u16 @7, then n entries of 10 bytes = `uint32`
  `commercial_item_uid` @0, `int32 code` @4, `uint16 count` @8, first entry at offset 9) in
  `Game/Network/Packets/Game/GameCommercialStoragePackets.cs`; 10005 = **13 bytes** (`uint32`
  `commercial_item_uid` @7, `uint16 count` @11) read by `GameActionPackets.TryReadTakeoutCommercialItem`,
  the only accepted length. `TM_SC_COMMERCIAL_STORAGE_INFO` is sent as `0/0` at world entry, like
  rzu, followed by an empty 10004 (9 bytes, `count = 0`) — that second line is a Navislamia
  decision, rzu does not send it, and it is removed in one line (`GameActions.cs:259-260`).
- The 7.3 client **never cross-checks** the 10004's `count` with `Length`: write exactly
  `9 + 10 × count` bytes. An empty list (9 bytes, `count = 0`) is a state the client handles
  explicitly.
- **The server never emits 10005.** The client's only 10005 frame is an outgoing one (client frame
  constructor VA `0x48ce60`, called once from the emitter VA `0x49dc59`), and the only
  identified handling of an internal message `0x2715` on reception is sending a `TM_CS_LOGOUT`
  (`27`). On the server: strict read (`Length == 13`), logging, no answer.
- No client request opens this container: the window is local to the client (commands
  `/cshop` / `/cstorage`, resource locks `commercial_shop` and `cash`). The server **pushes** the
  10003 at world entry, like rzu (`Character.cpp:308-311`, as `0/0`).
- **No reference implements the container's logic**: NGemity handles nothing, rzu only emits
  a constant 10003. Without a shop, the container is **empty by construction**; invent
  nothing about the withdrawal (cost, cap, result code, acknowledgement) — decisions open in
  the sheet.
- The three dispatch arms are placed near `TM_SC_REGION_ACK`, never at the anchor of the final `switch`.
  The container itself is batch 2, below.
- This base's durable knowledge is in `docs/packet-specs/socle-stockage-commercial.md`, not here.

### Commercial storage base — batch 2: persisted container (10003/10004) and real withdrawal (10005)

- The content comes from a table **`PaidItems`** (Telecaster migration `Version0010_PaidItems`), modelled on
  `Telecaster.PaidItem` of the official dump (`reference/ngemity/Database/Telecaster.sql:419-439`):
  `item_code` → `code`, `rest_item_count` → `count`, `taken_*` stamped at the withdrawal. The repository's
  "kept" container (`ItemStorageEntity`, `StorageType` auctions/mail) **is not** this container.
- `commercial_item_uid` is **written by the server** (`(uint)row.Id`) and copied back by the client: the
  resolution **always** carries the owner (`AccountId` + target `CharacterId` null or equal) and
  compares the `Id` on **64 bits** (`row.Id == uid`), never `(uint)row.Id == uid`.
- At world entry, `CommercialStorageService.SendContainerAsync` **reads** the table then emits the pair
  10003/10004. Empty table = batch 1's pair (11 bytes as 0/0, then 9 bytes). **If the read fails, the same empty
  pair leaves anyway**: the entry sequence keeps its two frames.
- The withdrawal (10005) puts the item in the bag (`ICharacterService.AddItemAsync` + inventory frames),
  decrements `rest_item_count`, stamps `taken_*` and sends the pair again. The server **never emits 10005**,
  sends **no `ResultCode`** and invents no cost, no cap and no acknowledgement.
- **One withdrawal at a time per session** (`ConnectionInfo.CommercialTakeoutInProgress`): resolution,
  delivery and consumption are three steps, and `CharacterGate` cannot cover them — it is not
  reentrant and `AddItemAsync` takes the same key, so holding it around would block the withdrawal forever.
  Without this flag, two 10005 sent together resolved the full row and **delivered twice**
  (reproduced by a test at the 2026-09-29 review); the second one is now dropped.
- The producer is **outside the code** (an external web shop, 10001): without a shop or an administration tool,
  `PaidItems` stays empty. Sheet: `docs/packet-specs/socle-stockage-commercial-conteneur.md`.
- **Replaced on 2026-10-11**: the withdrawal answers like the official (`TS_SC_RESULT(10005, SUCCESS, code)`,
  `ACCESS_DENIED` otherwise, a non-stackable item one per unit) and the shop exists, below.

### Item shop — 10000/10001, `/cshop`, `/cstorage` (2026-10-11)

`docs/packet-specs/10000-open-item-shop.md`, *Delivered item shop*. The client asks for the shop with **`/cshop`** and for the
list of the storage with **`/cstorage`**, **only when started with `/cash`** (`launch-client.ps1` passes it, with
`/shop.url:`). `ItemShopService` answers the 10001 (51 bytes) with a single-use password kept in memory; the
client opens `shop.url?server=…&id=…` (id from Gala Lab's `ItemShopUrlEncoder`) in its IE window. The page is
served by `DevConsole/ItemShopWebHost` (Kestrel, `ItemShop:Url`, HTML without scripts, token in the URL). Catalogue
`DevConsole/item-shop.73.json` (permanent `FLAG_CASHITEM` items, the repository's prices), currency = points per account
(`AccountCashPoints`, `/addcash`, `/cash`), a purchase = a debit + an account `PaidItems` row in one save, then
a notice and a 10003 to the player in game. **`/cstorage` only sends the 10004 back**: the client answers a 10003 with a
`/cstorage` when the window is open.

### Player competition base — 4500-4506 (`TM_CS/SC_COMPETE_*`)

**Seven opcodes, all `X(<id>, true)` in rzu: no version gating, no gated field.**
`true` is not a "valid everywhere" convention but the **literal C++ condition** substituted
in `if(condition_) id = id_;` (`PacketDeclaration.h:585-588`): the seven ids are therefore identical
at 7.3 and in every version. Full sheet: `docs/packet-specs/socle-competition-joueurs.md`.

**Sizes to hard-code** (source: rzu + the 7.3 client's constructors and readers):
**4500 = 39**, 4501 = 39, **4502 = 9**, 4503 = 40, **4504 = 43**, 4505 = 39, **4506 = 71** bytes.
The strings of `requestee` / `requester` / `competitor` / `winner` / `loser` are **fixed 31-byte
buffers** (NUL included); the handle of 4504 is at offset **39** and the second name of
4506 at offset **40** — the two independent proofs of the width 31.

**Direction: the client routes 4501, 4503, 4504, 4505 and 4506, and routes NEITHER 4500 NOR 4502** (they
fall into the incoming dispatcher's "unhandled message" log). The server must never
emit these two ids; it **receives** them.

**What the player does**: `4500` leaves from the window control `request_compete` (the target's name,
`compete_type = 0`), `4502` from the controls `battle_start` (`answer_type = 0`) and `battle_reject`
(`answer_type = 1`), plus a default branch (`answer_type = 2`).

**Refusals**: through `TS_SC_RESULT` (id 0) with `RequestMsgID = 4500` or `4502`. Navislamia already has the
frame (`TS_SC_RESULT.cs`, `ushort + ushort + int` = 15 bytes) and the emitter
(`GameClient.SendResult`). The family's codes are already declared without a reader:
`ResultCode.cs:74-81` (61-68). Careful: `66` has **no** box for 4500, and `63`/`66`/`67`
none for 4502 — the refusal would be silent; the mapping exists at `0x4774dd`-`0x4776f7`.

**Do not port NGemity**: the seven ids and structures are declared there and **never handled**
(`Chihiro` only has `CRT_COMPETE`, `AF_ERASE_ON_COMPETE_START`, `AF_NOT_ACTABLE_IN_COMPETE`,
`REVIVE_COMPETE`). Neither does `librzu`. It is pure protocol, like the instance games base.

**The duel is delivered (C2…C4, 2026-10-02)**: `CompeteService` ports the official server's `CompeteManager` —
rules and codes of the request, 60 s to answer, 10 s countdown, 900 s within a radius of 500 around
the starting point, ends 0-5, frames 4501/4503-4506 sent, resurrection 513 type 3 of the loser (10 % of HP),
hits and skills between duellists through `CombatService` (`StructPlayer::IsEnemy`). Combat in PK mode
outside a duel now uses the real fields and immorality: see the sheet
`socle-pvp-terrains-competences-immoralite.md`. Detail of the duel: §10 of its sheet. What follows describes
the first batch, replaced when the service is present:

**Minimum base (C1), delivered**: `4500` and `4502` are read, validated and refused — 39 bytes required
for the first with a NUL-terminated name in its 31 bytes, 9 for the second; a malformed
frame is logged without an answer. The refusal leaves as `TS_SC_RESULT(4500, 64)`
(`NotInCompetablePlace`) and `TS_SC_RESULT(4502, 62)` (`NotInCompete`), two codes the client
**displays** (box 1633): the base plays no duel, so it states its real situation and invents
no rule. Both ids are declared in `GamePackets` **and** routed in `GameClient.cs`
(cross-cutting rule no. 4); the five server → client ids (4501, 4503-4506) are not declared
as long as they are not emitted. Success (4501/4503) requires a registry of visible players,
absent (`ConnectionInfo.cs:47-60`, `SkillCastService.cs:284-287`, `CombatService.cs:42-50`) — hence
the border with the PK base 800/801, which shares this prerequisite without sharing an opcode. Split
C1…C4: §5.5 of the sheet; implementation decisions: §9.1.

**Undecided**: `compete_type` (only observed value 0, never validated), `answer_type` (0/1/2,
out of range logged then refused with code 62), `end_type`, the countdown's duration,
`handle_competitor`, the duel policy. None of these values is guessed. The choice of the two
refusal codes and whether to answer a `4500` at all (§7m) stay Killian's call, and
both are one-line constants.


### Player rankings base — 5000/5001 (`TM_CS/SC_RANKING_TOP_RECORD`)

**Two opcodes, both `X(<id>, true)` in rzu: no version gating, no gated field.**
`true` is not a "valid everywhere" convention but the **literal C++ condition** substituted
in `if(condition_) id = id_;` (`PacketDeclaration.h:587-589`): `5000` and `5001` are therefore
identical at 7.3 and in every version. The range 5002-5999 is empty in rzu as in
NGemity. Full sheet: `docs/packet-specs/socle-classements.md`.

**Sizes to hard-code** (source: rzu + the 7.3 client's constructor and parser):
`5000` = **8** fixed bytes (`int8 ranking_type` at offset **7**); `5001` = **20 + 41 × n**
bytes, that is **20** when empty — header, `int8 ranking_type` (7), `uint16 requester_rank` (8),
`int64 requester_score` (10), `uint16 records` (18), then `records` entries of **41** bytes
starting at offset **20**: `uint16 rank` (+0), `char[31] ranker_name` (+2),
`int64 score` (+33). **No padding** between the counter and the first entry.

**The 7.3 client does emit `5000`**: frame constructor `0x48d160` (length `8`), called from
the single site `0x49d2de`, with `ranking_type = 0` written in clear (`0x49d2e9`). It leaves from the
UI command registered under the name `Ranking_Top_Record` (window `window_donation_ranking.nui`).
No other `ranking_type` can be reached. The client **routes `5001`** (incoming dispatcher
`0x67e7bc`, `cmp $0x1389`, parser `0x671660`) and does not route `5000`.

**Three obligations the client puts on the server, which no reference writes**: (1)
`records` equals the real number of entries — the client loops `records` times and never reads
the length header; (2) **`records ≤ 10`** — the client's internal message is 442 bytes,
that is 32 of header + 41 × 10, and nothing bounds the counter on the client side; (3) each
`ranker_name` contains a **NUL within its 31 bytes** — the client's copy is a `strcpy`
(`0x671700`). Finally, **both `score` are divided by 10 000 by the client** before any use:
the wire value is the displayed value **× 10 000**.

**Do not port NGemity**: both structures are declared there and **never handled** (`Chihiro`
has no `Ranking`). Neither does `librzu`. It is pure protocol, like the competition and
instance games bases.

**Minimum base (K1)**: `5000` declared in `GamePackets` **and** routed in `GameClient.cs`
(cross-cutting rule no. 4), `Length == 8` required, then the answer `5001` with `records = 0` (20 bytes,
`ranking_type` copied, `requester_rank`/`requester_score` at zero) built with
`CreatePacket` + `WriteChecksum` (`GameCharacterPackets.cs:19`, `:382-388`). `5001` is declared
because it is emitted. No ranking data, no metric, no refresh rate: the source
of the data is batch K2, and it belongs to Killian. Split K1…K3: §5.5 of the sheet.

**Undecided**: the range of `ranking_type` (the client only emits `0`; the window is called
`donation_ranking`, the only clue), the metric and scale of the `score`, the actual number of entries
(≤ 10 is a protocol bound, not a choice), the rank and score value of an unranked
player, the source of the data, the refresh rate, the refusal of a malformed frame, the perceived effect of an empty
list. None of these values is guessed.

### Creature farm base — 6000-6008

- The nine ids are `X(<id>, true)` in rzu under "Since EPIC_7_3": 7.3 keeps the bare ids, no field
  is gated. The client's five frames and the four answers (6001, 6003, 6005, 6007) are declared.
- **The base is in place** (`docs/packet-specs/socle-ferme-creatures-officielle.md`, logic: the official 2015
  source checked against the 2012-11 binary; NGemity has nothing, rzu only the structures): table `CreatureFarms`
  (`CreatureFarmEntity`, Telecaster, `Version0026_CreatureFarm`) — one row per deposited summon, 0-based `slot`,
  unique index `(CharacterId, Slot)` filtered on `DeletedOn IS NULL` —, card flag **bit 27**
  (`CreatureFarmRules.FarmedSummonMask`, the other bits preserved), and `6000` → `6001` filled at each request
  (`CreatureFarmService`, `8 + 120 × N`, empty farm = 8 bytes). EF trap: bind the navigation by name,
  `HasOne(f => f.Character)`, otherwise the convention makes up a second, phantom relation.
- **7.3 constants measured, not those of 2015**: 3 slots of which 1 ordinary, cap **100**, forms 60/115, cracker
  ×1.5, EXP/h 137 700 and 347 264; the EXP is only applied at retrieval. `refresh_time` = first 06:00 (local
  time) **after the last nursing** minus now, 0 if never nursed; `elasped_time` is counted in UTC
  (`timestamptz` read back in UTC). The farm's NPC is **11467** (`NPC_Creature_Farm_contact`).
- **Deposit, retrieval and nursing are delivered** (PR #84-#87, 2026-10-07 review): 6002 → 6003
  (`CreatureFarmDepositService`, `6002-foster-creature.md`, cost from `creature-farm-costs.73.json` read from the 7.3
  `db_creaturefarm.rdb`, `socle-cout-tickets-ferme.md`), 6004 → 6005 (`RegainSummon`, `6004-retrieve-creature.md`, also
  for an expired entry read by 6000), 6006 → 6007 (`NurseSummon` then `NPC_Creature_Farm_nurse_handler` ported: one
  chance in two of an item 710009, `6006-nurse-creature.md`). The window opens through `show_creature_farm_window()`
  (3000 type 9, `CreatureFarm`). 6008 opens the market `creature_farm` (250, `npc_handle = 0`, tickets 710005/710006),
  kept as the purchase market of the 251 (`CreatureFarmService.OpenMarket`). The deposit also refuses a card of limited
  duration (`decrease_type` 1/2) or with its ethereal durability worn out (maximum = `CreatureEnhance.card_durability`).
- **A farmed card leaves the client's bag** as on the official (`PopItem`): 254 and 302 at the deposit, 301 and 207 at the
  retrieval (`ICreatureService.OnCardFarmedAsync`), no 207 shows it (`BuildInventory`), and `HeldItemRules` as well as the
  formation refuse it; the `Items` row keeps its owner, only bit 27 marks it. **The farm's times are written
  in UTC** (`CreatureFarmStore`): Npgsql 8 refuses a local time in a `timestamptz`.
- `card_info` reuses the 75-byte item pattern (`ItemFixedInfoWriter`); in an entry, `using_cash`/
  `using_cracker` are relative to the entry (+43/+44). Frame formats: `docs/packet-specs/socle-ferme-creatures.md`.

## Ethereal wear, fall 9001, "item obtained", NPC scripts (2026-10-04)

`docs/packet-specs/socle-usure-chute-scripts-pnj.md`. The wear is judged **in memory** (`ConnectionInfo.EtherealGear`,
set by `StatService`) and written in batches, one write in flight per player: **never read the database on each hit**.
The fall (9001, 3 s) forbids attacking, casting, using items and walking. The @253/@254 line follows `IsJoinable` and only
the official sites send it. The stamps/events/gifts/`max_item_durability`/`tp_skill`/`random_item_change_menu` dialogs
run the **embedded official Lua** in a sandbox (MoonSharp), on an advertised trigger only.
**`EnableRetryOnFailure` refuses transactions opened by hand**: a service that opens some takes
`TelecasterOptions.WithoutRetry` (auctions, guilds), otherwise it fails on the real database while the tests pass.

## Periodic states, energy, impossible attack, official commands (Codex batch of 2026-10-04)

`docs/packet-specs/socle-etats-periodiques-energie.md`. **406** (36 bytes): a state whose `base_effect_id` is nonzero
hits or heals every `fire_interval × 100` ticks, base damage **frozen when it is put**, through the ordinary damage
path, persisted (`CharacterStates.PeriodicBaseDamage`/`RemainingFireTicks`, `Version0024`). **515** (13 bytes):
energy 10 at most, capacity = level of 1082, 30 min each; cost `cost_energy`, refusal `NotEnoughEnergy`; produced by
2631, the damage effects 125/30003 and the passives 32262/32263 (`EnergyProcs`, on each hit that lands). **102** (19 bytes):
refusals of `onAttackRequest` (`NotOwn`, `NotExist`, `NotActable`). Commands `/passist`, `/change_name` (official messages,
removed from the others' friend lists) and GM `block_chat`, `check_auto_user`, `force_warp`, `invisible`, `kick`, `rebirth`,
`lv` (`docs/gm-commands.en.md`).

## Dungeons, guilds, alliances, raids and sieges (Codex batch of 2026-10-03)

- **Dungeons** (`docs/packet-specs/socle-donjons-instances-secrets.md`, `Game/Services/Dungeons/`): embedded regional
  catalogue (`tools/export_dungeon_resources.py`), `enter_dungeon`/`exit_dungeon` judged (level, regional hours,
  closing), Vulcanus (20 keys) and Cubric, **the only instances of 7.3** (40000-70000 are 9.4: removed, and the Vanguards'
  menu no longer offers them), raids and sieges, secret dungeons; private rooms on
  layers 2-127 (`DungeonRooms`), released by the exit, the warp, the resurrection and the disconnection. A private layer
  found in the database at login sends back to the public spawn point.
- **Guilds** (`docs/packet-specs/socle-guildes-alliances-sieges.md`, `Game/Services/Guilds/`, migration
  `Version0017_GuildsAndSieges`): creation at an officer (windows 650/660, 100 000 gold), `/g*` commands, ranks,
  alliances (`/ga*`, three guilds), attack teams (`/rp*`), raid registration and ranking, sieges (core,
  titles), taxes of the owned dungeon. `@GUILD`/`@ALLIANCE`/`@RAID` lines. **To be checked in game.**
- **Guild officers and siege managers: official Lua** (`docs/packet-specs/socle-dialogues-guilde-siege.md`,
  `GuildService.Lua.cs`) — Epic 7's `NPC_CreateGuild.lua` and `NPC_QuestClient.lua` (`tools/export_guild_dialogs.py` →
  `guild_dialogs.json`), engine functions of `ScriptGuild.cpp`/`ScriptPlayer.cpp`. Run under the guild lock then
  the character's, in one transaction; `NpcDialogService` renders the page. **Do not go back to a menu written in the
  code**; a guild or alliance name created by an officer follows `IsValidName` (1-16 letters or digits).
- `WarpService.Warp(…, layer)` goes through `DungeonRooms.OnWarp` then takes the layer: the HuntaHolic rooms (layer = room
  number, another area) and the dungeon rooms coexist.

## Source data (9.4 SQL Server export)

The 9.4 resource database lives in a local SQL Server (`localhost\SQLEXPRESS`, database `Arcadia`) that
is stopped by default and needs an administrator to start. **Nothing needs it running any more**:
`tools/Export-SqlServerData.ps1` wrote every table (115 tables, 1 460 707 rows, ~180 MB) to
`data/sqlserver/Arcadia/<Table>.csv` with `_manifest.json` (columns, SQL types, row counts). The folder
is **git-ignored**: it is local data, regenerated by re-running the script while SQL Server is up.

The CSV is what PostgreSQL's `\copy … WITH (FORMAT csv, HEADER)` reads as is: header row, NULL as an
empty unquoted field and every string quoted (an empty string stays distinct), invariant numbers, UTF-8
without a BOM (the Korean and Chinese string tables survive). An import script loads the whole file into
a temporary table of `text` columns and copies the mapped ones — `Import-SkillResourceColumns.ps1` is the
model. `Import-MonsterResourceColumns.ps1` and `Import-MonsterSpawns.ps1` still query SQL Server
directly. The other databases of that instance (`CHARACTER_01_DBF`, `ACCOUNT_DBF`, `RANKING_DBF`,
`LOGGING_01_DBF`) belong to another game, not to Rappelz: they are not exported and nothing here reads
them.

## Source data (Epic 7 Part 4 SVN dump)

`A:\Rappelz Kiff\Epic 7 Part 4` (outside the repository, 8 GB) is Gala Lab's own SVN tree of the Epic 7
era, 2011-2012 — the closest data to the 7.3 client this project has. What it holds, mirrored on the
pipeline VPS under `/srv/navislamia/reference/epic7part4` (see its README):

- **The official game server with its symbols**: `branches/Binary/Server/CaptainHerlockServer.exe` + `.pdb`
  (x64, branch `gameserver_release/2011-12-12`, GUIDs matching), and in `branches/telnet 보안/` a later build
  plus `PrincessAuroraServer` (the auth server). The PDB names ~4 100 functions: party, guild, quests,
  taming, trade, regeneration, damage.
- **Server resource tables** as `.rdu` files: complete, self-describing dumps of the SQL Server tables
  (`MarketResource`, `QuestResource`, `MonsterSkillResource`, `InstanceDungeon*`, `ItemResource`…).
  `tools/rdu.py` reads them (150 of 152 files consume exactly; the two left are damaged copies of
  `MixResource`/`EnhanceResource` whose other copies read) and writes the same CSV as the 9.4 export.
  Format traps it encodes: a nullable column carries a leading indicator byte, and a decimal is a 16-byte
  OLE `DECIMAL`, not a length-prefixed value.
- **Server Lua in clear** (42 scripts: merchants, quest clients, job change, guild creation, login and
  level-up hooks, monster respawn) — only the scripts these branches changed, not the whole set.
- **Client builds with matching PDBs** (`SFrame_Release.exe` + `.pdb`, 2011-09 → 2012-10). **None of them
  is our client**: ours links the Visual Studio 2010 ATL (`AtlAxWin100`), every dump build the 2005 one
  (`AtlAxWinLic80`). By content it sits closest to the builds of November 2011 - January 2012 (string-set
  Jaccard 0.93): it has what they lack (instance dungeon windows, mount info, pet pickup filter 355, the
  end-quest window) and lacks what the Part 4 branch adds (mission windows, guild member list renewal,
  chat type table) — a 7.3 retail line, not the Part 4 development branch. Use these PDBs for meaning,
  never to carry an address over to our `SFrame.exe`.

The 7.3 client's own `db_item.rdb` (on the VPS, `reference/client73/`) is a community rebuild
("Written by Archemedes v0.1.0", 2025-12-07): 28 265 items, a 128-byte header, a `u32` count and records
of 6 256 bytes, item id first. It is what tells an item the client can render from a 9.4-only one.

**The Epic 7 tables are loaded into Arcadia** and win over the 9.4 import. `tools/rdu.py` writes them to
`data/epic7/*.csv` (git-ignored, like `data/sqlserver/`); `tools/import_epic7.py` (`--plan` prints the
mapping) overwrites every mapped column of an existing row, inserts the Epic 7 rows a table lacks, and
**keeps the 9.4-only rows** (nothing the 7.3 client knows points at them). Columns map by name, case and
underscores aside, plus the overrides the name cannot derive (`vf_*`, `uf_*`/`tf_*`, `str`→`Strength`,
`form`→`EvolveType`…); an array takes its numbered source columns, a NULL element becoming 0 (Npgsql
refuses an array holding a NULL). Foreign keys are written last, only when the target row exists. Result:
`ItemResources` 33 146 (3 499 9.4-only), `SkillResources` 2 721 (619), `StateResources` 1 950 (421),
`MonsterResources` 7 431 (929), `NpcResources` 1 456 (369), `StatResources` 3 899 (3 016), and from empty:
`StringResources` 102 256, `SummonResources` 147, `QuestResources` 765, `QuestLinkResources` 908,
`WorldLocations` 5 937. `MixResources` (3 965) and `EnhanceResources` (260) come from
`tools/Import-CraftingResources.ps1 -SourceDirectory data\epic7`: 20 percentages at that epic, and the
test row `enhance_id 100` (`fail_result = '-'`) is left out. Datetimes in an `.rdu` are OLE `DATE`
doubles. `pg_dump` Arcadia before re-running: the import cannot be undone row by row.

**The 9.4-only rows are then removed** (`tools/prune_to_client73.py`, `filtre-ressources-73.md`): the 7.3 set is the
client's own table where it has one (`tools/client73_ids.py` reads `db_item`, `db_skill`, `db_monster`, `db_npcresource`,
`db_creature`, `db_quest`), the Epic 7 dump for states and stats. A row something still points at stays (Telecaster, a
kept row, a catalogue, the Lua, a literal of the code). The counts above are before it: 9 908 rows went, leaving
`ItemResources` 28 254, `SkillResources` 2 171, `MonsterResources` 6 581, `NpcResources` 1 195, `StateResources` 1 579,
`StatResources` 920.

## Logging

Serilog is configured in `DevConsole/appsettings.json`, which is **local and not tracked** (it carries the
database credentials). Its console and file sinks must sit inside an `Async` sink
(`Serilog.Sinks.Async`): the Windows console is slow and writes synchronously, and at `Debug` every sent
and received packet is a line, so a synchronous console stalled the network and tick threads that logged.
Keep `System` at `Warning`. A log call with more than three properties allocates an `object[]` and boxes
its arguments **before** Serilog checks the level, so a per-packet one is wrapped in
`_logger.IsEnabled(LogEventLevel.Debug)` (`GameClient.SendMessage` and the receive loop do).

## Load test (`tools/LoadTest`, `docs/packet-specs/test-de-charge.md`)

Headless bots play the real 7.3 protocol (auth, one-time key, lobby, creation, world entry, walk, local chat, combat,
resurrection) through the server's own `CipherConnection` used client-side. `seed` creates `load001…` in the auth
database; `run --stages 50,100 --hold 120` writes a Markdown report. Attached to a local `DevConsole` over EventPipe,
it also reads CPU, runtime counters, lock contention (with durations) and the **`Navislamia` meter**
(`Game/Network/ServerMetrics.cs`): one tick per periodic loop (`ServerMetrics.Tick("name")`), synchronous handling
per received frame (`FrameTimer` in `GameClient.OnDataReceived`), visibility passes and the queue-to-socket send
delay. Instruments are disabled without a listener; **a new periodic loop wraps its tick the same way** and gets its
interval in `Report.LoopBudgetMs`.

## Change guidelines

- Preserve the 7-byte header, little-endian layout and exact client packet sizes.
- Keep world-object enter decisions inside the 540-unit view.
- Use `MonsterResource.id` for monster enter packets.
- Keep resource queries no-tracking and project only fields required at runtime.
- Add tests for packet offsets, encodings, spatial boundaries and spawn expansion.
- Do not edit generated EF migration designer files manually unless the migration itself changes.
- A newly handled client packet gets a sheet in `docs/packet-specs/` (see Solution layout), and
  its id must be added to the `GamePackets` enum and to the `GameClient.Receive` dispatch chain
  **in the same change**: a declared id with no dispatch arm reaches
  `_ => throw new Exception("Unknown Packet Type")` and kills the receive loop.
- That rule covers client packets. An id the server only ever emits needs no arm in
  `GameClient.Receive`, so `GameSummonPackets`' seven strictly server-to-client ids are
  declared in `GamePackets` with no dispatch entry; 33 `TM_SC_*` members already had none.

## Renames in the registers (2026-10-05, uscT2HaQ)

`/change_name` saves the seller/leader names with the character, then refreshes the party,
the guild and the auctions. Lock order: auctions then CharacterGate; never the reverse.
`@GUILD CHANGE_NAME` is official (`GuildManager.cpp:885`); `@ALLIANCE GLEADER_CHANGE`
for a renamed leader is an adaptation of the format of `GameMessage.cpp:4767`, documented in the sheet.

## Persisted attack teams (2026-10-05)

`PartyService` stores 0/1/2; `Parties.LeadPartyId` is the main id for the teams.
At startup, load the parties then `IGuildService.LoadAsync()` before the network; the registry
`_teams` and the guilds must come back together. Sheet: `socle-equipes-attaque-persistance.md`.
For the siege dialogs, the labels come from the official Lua; an entry without an established
id is omitted and recorded as `UNESTABLISHED` (`socle-donjons-instances-secrets.md`, xHHwc9Z2).


### 7.3 filter: semantic references and strings (2026-10-05, RlwjZDsY)

Never protect a family of resources by every number found in the code or the Lua.
`tools/resource_reachability.py` follows the published entry points and typed arguments;
`docs/packet-specs/audit-litteraux-73.md` cites the 134 decisions and their sources.
`StringResources` is bounded to the codes declared in `db_string.rdb`, with no exception outside the client.
Optional FKs to removed strings are set to NULL in the transaction;
an unknown mandatory FK blocks the filter. Arcadia backup then a verified restore
before any new cleaning of the data. The plan stays read-only.


### Epic 7 import and mandatory filter (2026-10-05, lbQQRm8S)

`tools/import_epic7.py` validates the client files before any write then replays the
7.3 filter after resolving the FKs, even for a partial import. Supply `--client-dir`
or `NAVIS_CLIENT73`. `--plan` stays entirely read-only; its filter describes
the current database. Do not add an option that allows a successful import without filtering.


### PostgreSQL maintenance delivered, explicit installation (2026-10-05, CkEncmJM)

`tools/Backup-PostgreSql.ps1` backs up Arcadia/Telecaster/auth in custom format, reads the catalogue,
publishes the archive and its SHA256, then applies a 14-day rotation after the three databases succeed.
Secrets only through the process environment, restored in finally. The installer
`tools/Install-PostgreSqlMaintenance.ps1` requires an explicit administrator run
(Automatic service, daily SYSTEM task at 02:30); delivering it does not mean it is installed.
Both scripts accept -WhatIf. Never change the machine's configuration automatically
for a task that only asks to deliver these scripts.
