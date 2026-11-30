#!/usr/bin/env bash
# Qodana bootstrap (qodana.yaml, std-ci G10): jetbrains/qodana-cdnet ships the .NET 10 SDK only and the twin targets
# .NET 11. Installs the SDK global.json names next to the container's own SDKs, where Inspect Code's MSBuild lookup finds
# it; falls back to .dotnet/ in the project folder (global.json "paths").
set -euo pipefail
echo "qodana bootstrap: user $(id -u):$(id -g), dotnet $(command -v dotnet || echo none)"
fetch() { if command -v curl >/dev/null; then curl -sSfL "$1" -o "$2"; else wget -qO "$2" "$1"; fi; }
fetch https://dot.net/v1/dotnet-install.sh /tmp/dotnet-install.sh
root=""
if command -v dotnet >/dev/null; then root=$(dirname "$(readlink -f "$(command -v dotnet)")"); fi
if [ -n "$root" ] && [ -w "$root" ] && [ -w "$root/sdk" ]; then
  echo "qodana bootstrap: installing into the container's SDK folder $root"
  bash /tmp/dotnet-install.sh --jsonfile global.json --install-dir "$root" --no-path
else
  echo "qodana bootstrap: $root is not writable; installing into .dotnet/"
  bash /tmp/dotnet-install.sh --jsonfile global.json --install-dir .dotnet --no-path
fi
dotnet --list-sdks || true
