#!/usr/bin/env bash
# Publishes freeOSD (win-x64, self-contained, Release) from this WSL2 checkout
# into a Windows-visible directory so freeOSD.exe can be run directly on Windows.
#
# Usage:
#   ./publish-to-windows.sh              # default output below
#   WIN_OUT=/some/windows/visible/dir ./publish-to-windows.sh
# Extra dotnet publish args can be appended, e.g.:
#   ./publish-to-windows.sh --framework-dependent   # not supported; kept simple on purpose
#
# Default output: <Windows user profile>\freeOSD-integration-win-x64\freeOSD.exe
# The user profile is resolved from Windows itself (%USERPROFILE% via cmd.exe),
# falling back to /mnt/c/Users/$USER — no machine- or account-specific paths are
# baked into this script; the checkout location is taken from the script's own
# directory. (Self-contained: no separate .NET 10 runtime needed on Windows.)
set -euo pipefail

cd "$(dirname "$0")"

if [[ -z "${WIN_OUT:-}" ]]; then
    WIN_USERPROFILE="$(cmd.exe /c '<nul echo %USERPROFILE%' 2>/dev/null | tr -d '\r' || true)"
    if [[ -n "$WIN_USERPROFILE" ]] && command -v wslpath >/dev/null 2>&1; then
        WIN_OUT="$(wslpath -a "$WIN_USERPROFILE")/freeOSD-integration-win-x64"
    else
        WIN_OUT="/mnt/c/Users/${USER:-$(whoami)}/freeOSD-integration-win-x64"
    fi
fi

export AVALONIA_TELEMETRY_OPTOUT=1
mkdir -p "$WIN_OUT"

# A plain (host-RID) restore leaves no win-x64 target in project.assets.json, which the
# --no-restore build below rejects with NETSDK1047. Restore for win-x64 explicitly first.
dotnet restore src/MonitorControl.App/MonitorControl.App.csproj -r win-x64

# Force a non-incremental Release build first: an incremental Avalonia XAML compile once
# produced a dll without precompiled XAML resources (app-start XamlLoadException), and
# plain incremental publish kept copying that stale dll.
dotnet build src/MonitorControl.App/MonitorControl.App.csproj \
  -c Release -r win-x64 --no-restore --no-incremental -v:minimal

dotnet publish src/MonitorControl.App/MonitorControl.App.csproj \
  -c Release -r win-x64 --self-contained true \
  -o "$WIN_OUT" -v:minimal "$@"

if command -v wslpath >/dev/null 2>&1; then
    WIN_PATH="$(wslpath -w "$WIN_OUT")"
else
    WIN_PATH="$(echo "$WIN_OUT" | sed 's|^/mnt/\(.\)/|\U\1:\\|; s|/|\\|g')"
fi
echo
echo "Published: $WIN_PATH\\freeOSD.exe"
