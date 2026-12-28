#!/usr/bin/env bash
# Builds the core and tools into dist/app and the screen into dist/v2. Usage: ./run.sh [--build-only]
set -euo pipefail
cd "$(dirname "$0")"
command -v dotnet >/dev/null 2>&1 || { echo "Error: .NET 10 SDK (dotnet) not found in PATH." >&2; exit 1; }
mkdir -p dist
for p in AetherEvo.Shell AetherEvo.Service AetherEvo.Cli AetherEvo.Control; do
  echo "Building $p..."
  dotnet build "src/$p" -c Release -v q --nologo -o dist/app
done
echo "Building AetherEvo.Spatial..."
dotnet build src/AetherEvo.Spatial -c Release -v q --nologo -o dist/v2
for f in dist/app/AetherEvoCore.exe dist/v2/AetherEvoSpatial.exe; do
  [ -f "$f" ] || { echo "Error: expected build output $f is missing." >&2; exit 1; }
done
[ "${1:-}" = "--build-only" ] || { ./dist/v2/AetherEvoSpatial.exe & }
