# Navislamia

[![Build Status](https://github.com/KillianDoubre/Navislamia/actions/workflows/build.yml/badge.svg?branch=master)](https://github.com/KillianDoubre/Navislamia/actions/workflows/build.yml)

## Foreword

Navislamia is an open-source, cross-platform C# reimplementation of the **Rappelz Epic 7.3** server stack (Auth, Upload, and Game servers). It is built for preservation, research, and private play without any commercial intent.

## Architecture

| Service | Default Port(s) | Project | Role |
|---|---|---|---|
| **Auth & Upload Server** | `4502` (GS), `4601` (client), `4616` (upload) | `AuthServer/` | Epic 7.3 client login (RSA + XRC4, account verification, server list, one-time keys), game-server registration, guild emblem upload |
| **Game Server** | `4515` (game), `4680` (item shop HTTP) | `DevConsole/` (`Game/`) | World simulation, combat, skills & states, creatures, quests, dungeons, guilds, trading, auction house, crafting, channels |

At startup, the Game Server connects to the Auth and Upload servers as a client and registers itself (with automatic exponential-backoff reconnection if `AuthServer` restarts).

## Technology Stack

- **.NET 11 / C# 15** (`global.json` pins SDK `11.0.100`, `runtime-async` enabled)
- **Entity Framework Core 11 + PostgreSQL 18** (`Arcadia`, `Telecaster`, and `auth` databases)
- **MoonSharp (Lua 5.2)** for NPC dialogs, quests, event areas, and monster triggers
- **Serilog** for structured console and rolling file logging
- **NUnit + FluentAssertions + FakeItEasy** (4,500+ automated unit & PostgreSQL integration tests)

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download) (x64)
- PostgreSQL 18 with `Arcadia`, `Telecaster`, and `auth` databases
- Local configuration files (ignored by Git):
  - `AuthServer/appsettings.json`
  - `DevConsole/appsettings.json`

## Building & Running

### Quick start (Windows)

From the repository root:

```powershell
.\start-server.ps1
# Or optimized Release build:
.\start-server.ps1 -Configuration Release
```

`start-server.ps1` verifies PostgreSQL, builds `AuthServer` and `DevConsole`, starts `AuthServer`, waits for ports `4502` and `4616`, and launches the Game Server. Closing `DevConsole` stops `AuthServer` cleanly.

### Manual run

```powershell
# Terminal 1 — Auth & Upload servers
dotnet run --project AuthServer -c Release

# Terminal 2 — Game server
dotnet run --project DevConsole -c Release
```

### Docker Compose

```bash
POSTGRES_PASSWORD=changeme docker compose up --build
# Optional pgAdmin UI:
POSTGRES_PASSWORD=changeme PGADMIN_PASSWORD=changeme docker compose --profile tools up --build
```

## Testing

```powershell
dotnet build Navislamia.sln -c Release
dotnet test Tests/Tests.csproj -c Release --no-build
```

## License

See [LICENSE](LICENSE).
