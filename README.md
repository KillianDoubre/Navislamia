# Navislamia

[![Build Status](https://github.com/KillianDoubre/Navislamia/actions/workflows/build.yml/badge.svg?branch=master)](https://github.com/KillianDoubre/Navislamia/actions/workflows/build.yml)
[![License: AGPL v3](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)](LICENSE)
![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)
![PostgreSQL 18](https://img.shields.io/badge/PostgreSQL-18-336791)

Navislamia is a free, open-source server for **Rappelz Epic 7.3**, written from scratch in C#. It is played with the real
7.3 client (`SFrame.exe`) and runs on Windows and Linux. One script installs everything it needs.

It is a non-commercial project, made for preservation, research and private play.

- [What works](#what-works)
- [Quick start](#quick-start)
- [Official scripts](#official-scripts)
- [Connecting the client](#connecting-the-client)
- [Running a server](#running-a-server)
- [Configuration](#configuration)
- [Performance](#performance)
- [Tests](#tests)
- [Architecture](#architecture)
- [Contributing](#contributing)
- [Origin and credits](#origin-and-credits)
- [Vibecoded with Claude](#vibecoded-with-claude)
- [License and legal notice](#license-and-legal-notice)

## What works

The server covers the systems of the 7.3 client, from the login screen to guild sieges:

| Area | Systems |
|---|---|
| World | 85 maps with their obstacles, nearly 35,000 monsters, NPCs and their dialogs, portals and props, channels, day and night, weather |
| Combat | Physical and magical damage, 1,179 learnable skills, buffs and debuffs, auras, monster skills, aggro and patrols, death and resurrection |
| Characters | Three races, job changes up to the master classes, talents, quests, titles, stamina, return points |
| Creatures | Taming, formation, evolution, equipment, active skills, mounts, creature farm, pets |
| Items | Equipment, enhancement and crafting, soul stones, ethereal durability, limited-time items, belt cards, storage |
| Trade | NPC shops, player trade, booths, auction house, item shop |
| Groups | Parties, attack teams, guilds, alliances, emblems, friends |
| Competition | Duels, PK and immorality, dungeons and dungeon sieges, secret dungeons, deathmatch, HuntaHolic |
| Administration | 60+ in-game commands, three staff ranks, server-wide events, bot jail, automatic saves and backups |

Known limits of this release:

- Part of the NPCs, guild creation, some quests and the spells of monsters need script files that this repository does not contain. See
  [Official scripts](#official-scripts).
- Almost everything is checked by automatic tests that speak the real protocol. Not everything has been looked at on screen
  with the real client yet: if something displays wrongly, please [open an issue](https://github.com/KillianDoubre/Navislamia/issues).
- A full server refuses new players. The client's waiting queue is not implemented.

## Quick start

You need Git, an internet connection and about 2 GB of free disk space. **You do not need to install .NET, C# or PostgreSQL**: the
setup uses the ones of your machine, or downloads its own into the project folder.

**Windows** (10 or later, 64-bit)

```powershell
git clone https://github.com/KillianDoubre/Navislamia.git
cd Navislamia
.\setup.cmd
powershell -ExecutionPolicy Bypass -File start-server.ps1 -Configuration Release
```

You can also double-click `setup.cmd`.

**Linux and macOS**

```bash
git clone https://github.com/KillianDoubre/Navislamia.git
cd Navislamia
./setup.sh
./start-server.sh
```

The server is ready when the console shows `Listening for clients`. `Ctrl+C` stops everything.

| System | State |
|---|---|
| Windows 11 x64 | Tested |
| Ubuntu 22.04 x64 | Tested |
| Other Linux distributions, x64 or ARM64 | Should work with glibc 2.35 or later (Debian 12, Fedora 36, Ubuntu 22.04) or musl; not tested |
| macOS, Intel or Apple silicon | Should work; not tested |

### What the setup does

1. **.NET 11 SDK**: used if present, else downloaded from Microsoft.
2. **PostgreSQL 18**: a private server in the project folder, on the first free port from 5432. It only listens on your machine and
   gets a generated password. A PostgreSQL already on the machine is left alone.
3. **Settings**: writes `appsettings.json` for both servers.
4. **Game data**: installs the resource database and the maps from the data pack.
5. **Build**, first **account**, then one start of both servers to check that everything works.

It took under two minutes on the machine described in [Performance](#performance). It is safe to run again: it completes what is
missing and never replaces your settings, databases or accounts.

Everything it downloads goes into `.runtime/`, without administrator rights. There are two exceptions, and it asks first: the Microsoft
Visual C++ runtime on a Windows that lacks it, and the ICU and OpenSSL packages on a Linux that lacks them.

### Setup options

```
setup [install] [options]      Install and configure the server
setup pack [--output <zip>]    Build the data pack from this machine
```

| Option | Effect |
|---|---|
| `--yes` | Asks nothing and takes the default answers |
| `--data <path or url>` | Data pack (`.zip` or folder) or Arcadia dump (`.dump`) to use |
| `--client <folder>` | Extracts the maps from an Epic 7.3 client, the folder that holds `data.000` |
| `--address <ip>` | IPv4 address the players connect to (default: `127.0.0.1`, this machine only) |
| `--server-name <name>` | Name shown in the server list |
| `--account <name>` | First game account to create |
| `--pg-host`, `--pg-port`, `--pg-user` | Use an existing PostgreSQL 18 or later |
| `--reconfigure` | Writes the settings again |
| `--skip-check` | Does not start the servers at the end |

Passwords are never read from the command line, where other users could see them. The setup asks for them, or reads
`NAVISLAMIA_PG_PASSWORD` and `NAVISLAMIA_ACCOUNT_PASSWORD`.

### The data pack

The game data is not in the repository. The setup looks for `navislamia-data.zip` beside itself, then in the
[latest release](https://github.com/KillianDoubre/Navislamia/releases/latest). The pack holds `Arcadia.dump`, the database of items,
monsters, skills and quests, and `Maps/`, the map files of the client.

Only use a pack you trust: restoring a database dump can run code on your database server.

### Uninstalling

Stop the server and delete the project folder. **The characters and accounts of the private PostgreSQL are in `.runtime/pgdata`**: back
them up first if you want to keep them. To remove only what the setup downloaded, delete `.runtime/` and the two `appsettings.json`.

## Official scripts

Some behaviour of the game was written by Gala Lab in Lua scripts. **That code is not ours to share: this repository, its releases and the
data pack do not contain it, and we do not provide it.** The server builds and runs without it, and says so when it starts. If you
have your own copy of the official server sources, one command extracts what the server needs.

Without these scripts, the following is missing:

- the NPCs whose page decides or acts: some NPCs of the towns do not answer, among them the healer, the blacksmith's upgrades and
  repairs, the guides to the flea market and the lak trader;
- creating a guild or an alliance, and the pages of the dungeon sieges;
- the scripts of quests, such as parcels to deliver, and the quests done by reaching a place or by a creature they call;
- the spells of monsters, which keep their ordinary attacks;
- the entrance of some dungeons, such as Vulcanus.

### Files to get

From the official server sources:

| File | Used for |
|---|---|
| `.lua` files | Dialogs and pages of the NPCs, guilds, quests, event areas, spells and deaths of monsters |
| `MonsterResource.rdu` | Which monster runs which script |
| `NPCResource.rdu` | Which NPC runs which script |
| `QuestResource.rdu` | Which quest runs which script |
| `EventAreaResource.rdu` | Which place runs which script |

### Extracting them

With Python 3, from the project folder:

```bash
python tools/export_official_scripts.py --help     # where each file is expected
python tools/export_official_scripts.py
```

If a folder or a table is missing, it names it and writes nothing. Otherwise it writes seven files in `Game/Scripting/Scripts`:
`npc_dialogs.json`, `npc_pages.json`, `guild_dialogs.json`, `quest_scripts.json`, `event_area_functions.json`, `monster_deaths.json` and
`monster_triggers.lua`. Run the setup again to build the server with them.

Git ignores these files. **Do not commit them, publish them or attach them to a pull request**, and do not share a server built with them.

## Connecting the client

You need your own **Epic 7.3 client** able to start without GameGuard. The project does not provide one.

Start it from its folder:

```
SFrame.exe /country:US /locale:windows-1252 /notenc /auth_ip:127.0.0.1 /auth_port:4601 /cash /shop.url:http://127.0.0.1:4680/login.aspx
```

The setup prints this line with your address. Each argument matters: without `/cash`, for example, the item shop does not open.

## Running a server

The commands below use `dotnet`. If the setup downloaded the SDK, use `.runtime\dotnet\dotnet` (Windows) or `.runtime/dotnet/dotnet`
(Linux, macOS) instead. The server must be running.

**Create an account.** The password is asked for and not shown.

```bash
dotnet run --project AuthServer -c Release --no-build -- --create-account <name>
```

**Appoint an administrator.** Create the character in game first. It takes effect the next time the character enters the world.

```bash
dotnet run --project DevConsole -c Release --no-build -- --set-role <character> admin
```

The roles are `player`, `mod`, `gm` and `admin`. An administrator can then use `/setrole` in game for the first three.

**In-game commands.** Type `/help` to list the ones you may use. Some examples:

| Command | Effect | Role |
|---|---|---|
| `/notice <text>` | Announces a message to everyone | mod |
| `/kick <name>` | Disconnects a player | mod |
| `/warp <x> <y>` | Teleports you | gm |
| `/level <level>`, `/job <id>`, `/maxskills` | Changes your character | admin |
| `/item <code> [count]`, `/gold <amount>` | Gives you an item or gold | admin |
| `/rate` | Starts a server-wide rate event | admin |
| `/backup` | Saves every character and backs up the databases | admin |

**Open the server to other players.** Give the setup the address of your machine on their network, then open the TCP ports `4601`
(login), `4515` (game) and `4680` (item shop) in your firewall. Keep the other ports closed.

```bash
./setup.sh --address 192.168.1.10        # or: .\setup.cmd --address 192.168.1.10
```

Behind a router with port forwarding, the machine does not own its public address: put that address in `Network:Game:Ip`, which is what
the players are told, and `0.0.0.0` in `Network:Game:ListenIp`. Do the same with `Client:Ip` (`0.0.0.0`) in `AuthServer/appsettings.json`.

**Back up and restore.** The server backs up its three databases every 6 hours into `DevConsole/backups` and keeps them for 14 days.
To restore one, stop the game server and run PostgreSQL's own tool:

```bash
pg_restore --clean --if-exists --host 127.0.0.1 --port <port> --username postgres --dbname Telecaster <file>.dump
```

The port and the password are in `DevConsole/appsettings.json`. With a private PostgreSQL, the program is in `.runtime/postgres/bin`.

If the database fails while a player leaves, the server writes the character to a file in `DevConsole/rescue` and says so in its log.
Nothing reads that file back: copy the values into the database by hand.

**Update.** Stop the server, run `git pull`, then the setup again. The game server updates the databases when it starts.

## Configuration

| File | Content |
|---|---|
| `DevConsole/appsettings.json` | Game server: name, addresses, database, rates, rules, backups. Written by the setup, ignored by Git |
| `AuthServer/appsettings.json` | Login server: addresses, database. Written by the setup, ignored by Git |
| `DevConsole/appsettings.Dev.json` | Choices of this project, which win over the first file: exploration quests on, invisible anti-bot trap monsters off |

The settings you are most likely to change, in `DevConsole/appsettings.json`:

| Setting | Default | Meaning |
|---|---:|---|
| `Rates:Exp`, `Rates:Jp` | 1 | Experience and job points per kill (`Jp` follows `Exp` when it is not set) |
| `Rates:Gold`, `Rates:ItemDrop`, `Rates:ChaosDrop` | 1 | Chance of gold, items and lak |
| `Rates:CreatureCardDrop` | 1 | Extra factor on the chance of a creature card |
| `Rates:MonsterRespawnSeconds` | 10 | Time before a killed monster comes back |
| `GameRules:MaxLevel` | 180 | Level cap |
| `GameRules:AutoSaveSeconds` | 300 | Time between two saves of a character |
| `GameRules:PkServer` | false | PK server rules, where a player can lose items on death |
| `GameRules:UseAutoJail` | true | Sends detected bots to jail |
| `Backup:IntervalHours`, `Backup:RetentionDays` | 6, 14 | Automatic backups |

Changes to the rates apply without a restart.

## Performance

Measured on 26 December 2026 with the project's own load generator (`tools/LoadTest`). Simulated players log in, walk, chat, form
parties, fight, cast spells and handle items through the real protocol.

| Test machine | |
|---|---|
| CPU | AMD Ryzen 5 3600, 6 cores / 12 threads, 3.6 GHz |
| Memory | 16 GB DDR4-3200 (2 × 8 GB) |
| Storage | Project and test databases on a 1 TB external USB drive; Windows on a Kingston A2000 NVMe SSD |
| System | Windows 11 Pro, .NET 11, PostgreSQL 18 |

The load generator, both servers and PostgreSQL shared this one machine. Latencies are the time between a request and its answer, over
the local network interface: they do not include an internet connection.

### 500 players online

Medians of 3 runs of two minutes. In *crowd*, all 500 stand in the same place and see each other, the worst case for a server. In *combat*, they hunt in
groups of 8 across 25 hunting grounds.

| | Crowd | Combat |
|---|---:|---:|
| Players still connected at the end | 500 / 500 | 500 / 500 |
| Game server CPU, share of the whole processor | 9 % | 6 % |
| Game server memory | 656 MB | 791 MB |
| Messages sent per second | 68,000 | 20,000 |
| Walking, median / 99th percentile | 0.9 / 6.8 ms | 0.5 / 1.9 ms |
| Casting a spell, median / 99th percentile | 1.2 / 5.7 ms | 0.5 / 2.0 ms |
| Chat, 99th percentile | 5.9 ms | 1.7 ms |
| Equipping an item, median / 99th percentile | 5.5 / 15.7 ms | 3.8 / 11.9 ms |

The game server starts in about 6 seconds.

### Loading characters

32 players going back and forth between the character list and the world without a pause, on a database already holding 20,000 characters
and 800,000 items. Medians of 2 runs, measured on 25 December 2026.

| | No equipment | Fully equipped | Equipped, 500 items in the bag |
|---|---:|---:|---:|
| Characters loaded per second | 325 | 320 | 216 |
| Entering the world, median | 59 ms | 60 ms | 97 ms |
| Entering the world, 99th percentile | 92 ms | 92 ms | 169 ms |

These figures come from one desktop computer. Expect others on your hardware, and measure again with `tools/LoadTest/bench.py`.

## Tests

| Suite | Count | What it checks |
|---|---:|---|
| Unit tests | 5,609 | Packet layouts, game rules, formulas, data loading |
| End-to-end scenarios | 436 | Real login server, game server and PostgreSQL, driven by simulated clients through the 7.3 protocol |

Together they ran 91 % of the lines of the servers when last measured, on 24 December 2026. The scenarios include players who try to
cheat: forged requests, duplicated items, impossible moves, actions out of range.

At every push, GitHub is set up to build the project and run the unit tests on Ubuntu, with a real PostgreSQL, to run the tests of the data
tools on Windows, and to build the Docker images. It also runs the scenarios when the repository variable `E2E_DATA_PACK` holds the
address of a [data pack](#the-data-pack).

These counts are those of a build with the [official scripts](#official-scripts). Without them, as on GitHub, the 105 unit tests and
37 scenarios that run one are skipped.

```bash
dotnet build Navislamia.sln -c Release
dotnet test Tests/Tests.csproj -c Release --no-build
```

The tests that need PostgreSQL are skipped unless `NAVIS_POSTGRES_TEST_CONNECTION` holds a connection string. Give them a server you can
throw away, never the one of your characters.

The end-to-end suite runs on Windows. It needs the maps, the programs of PostgreSQL 18 and an Arcadia dump, and it uses databases and ports
of its own:

```powershell
$env:E2E_PG_BIN = "$PWD\.runtime\postgres\bin"      # not needed when PostgreSQL is installed on the machine
$env:E2E_ARCADIA_DUMP = "C:\path\to\Arcadia.dump"   # the one of the data pack
.\run-e2e.ps1                                       # everything, about 3 minutes
.\run-e2e.ps1 DuelTests                             # some scenarios only
```

## Architecture

```mermaid
flowchart LR
    Client["Rappelz 7.3 client"]
    Auth["AuthServer<br/>login and server list"]
    Game["DevConsole<br/>game server"]
    DB[("PostgreSQL<br/>Arcadia, Telecaster, auth")]
    Client -- "4601" --> Auth
    Client -- "4515, item shop 4680" --> Game
    Game -- "4502, 4616" --> Auth
    Auth --> DB
    Game --> DB
```

| Folder | Role |
|---|---|
| `AuthServer/` | Client login, accounts, server list, registration of the game servers |
| `DevConsole/` | Host of the game server, with its generated data files |
| `Game/` | Networking, packets, database access, world, combat, scripting |
| `Configuration/` | Settings |
| `Tests/`, `E2ETests/` | Unit tests and end-to-end scenarios |
| `tools/` | Setup, load tests, importers and exporters of the game data |

| Database | Content |
|---|---|
| `Arcadia` | Game resources: items, monsters, skills, quests |
| `Telecaster` | Characters, their items, guilds, auctions |
| `auth` | Accounts |

Built with .NET 11 and C#, Entity Framework Core, Npgsql, MoonSharp for the Lua scripts, and Serilog. The tests use NUnit,
FluentAssertions and FakeItEasy.

For development, `.\start-server.ps1 -Watch` applies most code changes while the client stays connected (Windows).

The repository also has a `docker-compose.yml`. It is **experimental and untested** with a client. Run the setup first: it writes the
settings and extracts the maps, but `Arcadia` still has to be restored into the container's PostgreSQL. Then set `POSTGRES_PASSWORD` and
run `docker compose up --build`: the compose file passes the password and the addresses of the containers itself.

## Contributing

Bug reports and pull requests are welcome.

- For a bug, say what you did, what you expected and what happened, and attach the matching lines of `DevConsole/Logs`. Remove account
  names and addresses first.
- For a change, add tests, and run the unit tests before opening the pull request.
- [`CLAUDE.md`](CLAUDE.md) gathers the rules and pitfalls of the code base. It is written for Claude, and is just as useful to people.
- Never commit an `appsettings.json`, a data pack or [official code](#official-scripts).

## Origin and credits

This project continues **[Navislamia by rzLabs](https://github.com/rzLabs/Navislamia)**, started in May 2021. Its authors designed the
project, its name, its architecture and its first network, database and scripting layers. Thank you to:

- **[iSmokeDrow](https://github.com/iSmokeDrow)**, founder and main author of the original project, and author of
  [DataCore](https://github.com/rzLabs/DataCore), which reads the files of the client
- **[Nexitis](https://github.com/Nexitisyo)**
- **[Aodai](https://github.com/Aodai)**

This version has been developed by **[Freezeraid](https://github.com/KillianDoubre)** since July 2026.

It also relies on the work of the Rappelz emulation community:

- **[rzu](https://github.com/glandu2/rzu)** by glandu2, the reference for the packet formats
- **NGemity**, a reference for many game mechanics
- everyone the original authors thank in the banner shown when the server starts

## Vibecoded with Claude

Since July 2026, this version has been **vibecoded with [Claude](https://claude.com/claude-code)**, the AI assistant made by Anthropic.
AI writes most of the code, the tests, the tools and this documentation.

What that means for you:

- The tests and benchmarks above exist to check that work against the real protocol. They reduce the risk of mistakes; they do not remove it.
- No independent security audit has been made. Read the code before you open a server to the internet.

## License and legal notice

Navislamia is distributed under the [GNU Affero General Public License v3.0](LICENSE). If you run a modified version that other people
play on, you must offer them its source code.

Rappelz is a trademark of its respective owners. This project is not affiliated with, endorsed by or supported by Gala Lab or any publisher
of the game. The names, texts and data of the game belong to their owners and are not covered by the license of this project. It is
non-commercial and comes without any warranty.
