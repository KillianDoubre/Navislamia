#!/usr/bin/env bash
# Installs and configures the Navislamia server on Linux and macOS. Options: ./setup.sh --help
#
# This script only finds the .NET SDK (C# included), or downloads it into .runtime/dotnet without administrator rights.
# Everything else, the same on Windows, Linux and macOS, is done by tools/Setup.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
local_dotnet="$root/.runtime/dotnet"
cd "$root"

step() { printf '\033[36m==> %s\033[0m\n' "$1"; }
fail() { printf '\033[31mERROR: %s\033[0m\n' "$1" >&2; exit 1; }

fetch() {
    if command -v curl >/dev/null; then curl -fsSL --connect-timeout 20 --max-time 120 "$1" -o "$2"
    elif command -v wget >/dev/null; then wget -q --timeout=20 --tries=2 "$1" -O "$2"
    else fail "curl or wget is needed to download the .NET SDK."
    fi || fail "Could not download $1: check the network, or HTTPS_PROXY behind a proxy."
}

# "dotnet --version" fails when no installed SDK satisfies global.json.
has_sdk() { command -v dotnet >/dev/null && dotnet --version >/dev/null 2>&1; }

use_local_dotnet() {
    export DOTNET_ROOT="$local_dotnet" PATH="$local_dotnet:$PATH"
}

has_library() {
    if command -v ldconfig >/dev/null && ldconfig -p 2>/dev/null | grep -q "$1"; then return 0; fi
    [ -n "$(find /lib /usr/lib /lib64 /usr/lib64 -name "$1*" -print -quit 2>/dev/null)" ]
}

# The system libraries .NET needs on Linux: ICU (languages) and OpenSSL (downloads). Desktop systems have them.
install_libraries() {
    [ "$(uname -s)" = Linux ] || return 0
    if has_library libicuuc.so && has_library libssl.so; then return 0; fi
    local install
    if command -v apt-get >/dev/null; then install='apt-get update && apt-get install -y ca-certificates libicu-dev openssl'
    elif command -v dnf >/dev/null; then install='dnf install -y ca-certificates libicu openssl-libs'
    elif command -v yum >/dev/null; then install='yum install -y ca-certificates libicu openssl-libs'
    elif command -v zypper >/dev/null; then install='zypper --non-interactive install ca-certificates libicu-devel libopenssl3'
    elif command -v pacman >/dev/null; then install='pacman -S --noconfirm --needed ca-certificates icu openssl'
    elif command -v apk >/dev/null; then install='apk add ca-certificates icu-libs icu-data-full libssl3 libstdc++ libgcc'
    else fail "Install the libraries ICU and OpenSSL of your system, then run the setup again."
    fi

    step ".NET needs the system libraries ICU and OpenSSL"
    if [ "$(id -u)" = 0 ]; then sh -c "$install"; return; fi
    command -v sudo >/dev/null || fail "Run this as root, then the setup again: $install"
    printf '    %s\n' "sudo sh -c '$install'"
    if [ -t 0 ]; then
        read -r -p '    Run it? [Y/n] ' answer
        case "$answer" in [nN]*) fail "Install them, then run the setup again." ;; esac
        sudo sh -c "$install"
    else
        sudo -n sh -c "$install" || fail "Run the command above, then the setup again."
    fi
}

install_sdk() {
    local wanted channel installer
    wanted="$(sed -n 's/.*"version"[^"]*"\([^"]*\)".*/\1/p' global.json | head -n 1)"
    channel="$(printf '%s' "$wanted" | cut -d. -f1,2)"
    step "Downloading the .NET $channel SDK (C# included) from Microsoft"
    installer="$(mktemp)"
    trap 'rm -f "$installer"' EXIT
    fetch https://dot.net/v1/dotnet-install.sh "$installer"
    bash "$installer" --channel "$channel" --install-dir "$local_dotnet" --no-path \
        || fail "The .NET SDK could not be installed: read the lines above, then run the setup again."
    rm -f "$installer"
    trap - EXIT
}

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
# No build server left behind: it would hold .runtime for a quarter of an hour.
export MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false
install_libraries
if ! has_sdk; then
    use_local_dotnet
    if ! has_sdk; then
        install_sdk
        has_sdk || fail "The .NET SDK was installed but does not run: $(dotnet --version 2>&1 | head -n 3)"
    fi
fi

exec dotnet run --project "$root/tools/Setup" -c Release -- "$@"
