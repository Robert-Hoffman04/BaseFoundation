#!/usr/bin/env bash
# Build Release, then fill deploy/GameData (mapped by the test instance): the mod and the test-only dev driver.
# Refuses while the test instance's KSP is running.
set -euo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
host() { if command -v flatpak-spawn >/dev/null 2>&1; then flatpak-spawn --host --directory=/ "$@"; else "$@"; fi; }
running=$(host sh -c 'for p in $(pgrep -f "[K]SP_x64.exe"); do tr "\0" "\n" </proc/$p/environ 2>/dev/null | grep -F "$1" || true; done' _ "$REPO/instances/")
[ -z "$running" ] || { echo "deploy.sh: a test instance is running; quit it first." >&2; exit 1; }
if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
  export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet"
fi
dotnet build "$REPO/src/BaseFoundation/BaseFoundation.csproj" -c Release
dotnet build "$REPO/devdriver/BaseFoundationDev.csproj" -c Release
G="$REPO/deploy/GameData"
rm -rf "$G/BaseFoundation" "$G/BaseFoundationDev"
mkdir -p "$G/BaseFoundationDev/Plugins"
cp -r "$REPO/GameData/BaseFoundation" "$G/"
find "$G" -name .gitkeep -delete
cp "$REPO/devdriver/bin/Release/BaseFoundationDev.dll" "$G/BaseFoundationDev/Plugins/"
echo "Deployed to $G"
