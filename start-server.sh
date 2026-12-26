#!/usr/bin/env bash
# Starts the whole server on Linux and macOS: the private PostgreSQL when setup.sh installed one, the AuthServer, then the
# game server in this terminal. Ctrl+C stops everything. Usage: ./start-server.sh [--no-build]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
runtime="$root/.runtime"
cd "$root"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false

step() { printf '\033[36m==> %s\033[0m\n' "$1"; }
fail() { printf '\033[31mERROR: %s\033[0m\n' "$1" >&2; exit 1; }
listens() { (exec 3<>"/dev/tcp/$1/$2") 2>/dev/null; }

[ -f DevConsole/appsettings.json ] && [ -f AuthServer/appsettings.json ] || fail "The server is not configured: run ./setup.sh first."
if ! dotnet --version >/dev/null 2>&1; then
    export DOTNET_ROOT="$runtime/dotnet" PATH="$runtime/dotnet:$PATH"
    dotnet --version >/dev/null 2>&1 || fail "The .NET SDK is missing: run ./setup.sh first."
fi

auth_pid=''
postgres_started=''
stop() {
    trap - EXIT INT TERM
    if [ -n "$auth_pid" ] && kill -0 "$auth_pid" 2>/dev/null; then
        step 'Stopping the AuthServer'
        kill "$auth_pid" 2>/dev/null || true
        wait "$auth_pid" 2>/dev/null || true
    fi
    if [ -n "$postgres_started" ]; then
        step 'Stopping PostgreSQL'
        "$runtime/postgres/bin/pg_ctl" stop -D "$runtime/pgdata" -m fast -w -s || true
    fi
}
trap stop EXIT
trap 'exit 130' INT TERM

for port in 4502 4601 4616; do
    if listens 127.0.0.1 "$port"; then fail "Port $port is in use: a server is still running."; fi
done

if [ -f "$runtime/pgdata/PG_VERSION" ] && ! "$runtime/postgres/bin/pg_ctl" status -D "$runtime/pgdata" >/dev/null; then
    step 'Starting PostgreSQL'
    mkdir -p "$runtime/logs"
    # In a session of its own where the system can: Ctrl+C is for the servers, PostgreSQL stops after them.
    detach=''
    if command -v setsid >/dev/null; then detach='setsid -w'; fi
    $detach "$runtime/postgres/bin/pg_ctl" start -D "$runtime/pgdata" -l "$runtime/logs/postgres.log" -w -t 60 -s \
        || fail "PostgreSQL did not start, see $runtime/logs/postgres.log"
    postgres_started=1
fi

if [ "${1:-}" != --no-build ]; then
    step 'Building'
    for project in AuthServer DevConsole; do
        dotnet build "$project" -c Release --nologo -v quiet -tl:off /clp:ErrorsOnly
    done
fi

step 'Starting the AuthServer'
mkdir -p "$runtime/logs"
(cd AuthServer && exec dotnet bin/Release/net11.0/AuthServer.dll) >"$runtime/logs/auth-server.log" 2>&1 &
auth_pid=$!
for port in 4502 4616; do
    for ((i = 0; ; i++)); do
        if listens 127.0.0.1 "$port"; then break; fi
        kill -0 "$auth_pid" 2>/dev/null && [ "$i" -lt 180 ] || { tail -n 15 "$runtime/logs/auth-server.log"; fail 'The AuthServer did not start.'; }
        sleep 0.5
    done
done

step 'Starting the game server (Ctrl+C to stop)'
cd DevConsole
DOTNET_ENVIRONMENT="${DOTNET_ENVIRONMENT:-Dev}" dotnet bin/Release/net11.0/DevConsole.dll
