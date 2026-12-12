#!/usr/bin/env bash
# One-step build: dependencies + native aria2 library (if missing) + the mod.
#   Output (default): dist/FastMods.dll + dist/a2native.dll (two files; a2native.dll goes in the game's UserLibs folder)
#   EMBED_NATIVE=1    single-file build instead: a2native.dll embedded in dist/FastMods.dll, extracted at runtime
#
# Default: needs no game install. MelonLoader, LabFusion.dll and the .NET 6 reference assemblies are downloaded by
# tools/fetch-deps.sh, and the game's own assemblies are replaced by the stubs in ./stubs.
# Optional: set BONELAB_DIR to a BONELAB install (with MelonLoader started once) to build against the real thing.
#   REBUILD_NATIVE=1  rebuild native/a2native.dll even if it exists
set -euo pipefail
cd "$(dirname "$0")"

if [ -n "${BONELAB_DIR:-}" ]; then
  [ -f "$BONELAB_DIR/MelonLoader/net6/MelonLoader.dll" ] || { echo "MelonLoader not found in $BONELAB_DIR"; exit 1; }
  [ -d "$BONELAB_DIR/MelonLoader/Il2CppAssemblies" ] || { echo "start the game once so MelonLoader generates Il2CppAssemblies"; exit 1; }
  [ -f "$BONELAB_DIR/Mods/LabFusion.dll" ] || { echo "Mods/LabFusion.dll not found: the build references it (install Fusion)"; exit 1; }
  echo "building against the game install in $BONELAB_DIR"
  [ -f deps/.complete ] || ./tools/fetch-deps.sh   # the .NET reference assemblies still come from here
else
  [ -f deps/.complete ] || ./tools/fetch-deps.sh
fi

if [ "${REBUILD_NATIVE:-0}" = 1 ] || [ ! -f native/a2native.dll ]; then
  command -v x86_64-w64-mingw32-g++ >/dev/null || { echo "need mingw-w64 (x86_64-w64-mingw32-g++) to build the native library"; exit 1; }
  ./native/build-aria2.sh
fi

if [ "${EMBED_NATIVE:-0}" = 1 ]; then EMBED=true; else EMBED=false; fi
rm -f dist/a2native.dll   # so a single-file build never leaves a stale copy next to it
dotnet build FastMods.csproj -c Release -p:EmbedNative=$EMBED -o dist
echo
if [ "$EMBED" = true ]; then
  echo "built (single file): $(pwd)/dist/FastMods.dll"
  echo "copy it into the game's Mods folder (with r2modman: your profile's Mods folder)"
else
  echo "built: $(pwd)/dist/FastMods.dll and $(pwd)/dist/a2native.dll"
  echo "copy FastMods.dll into the game's Mods folder and a2native.dll into its UserLibs folder"
fi
