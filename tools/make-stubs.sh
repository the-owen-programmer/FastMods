#!/usr/bin/env bash
# Regenerates ./stubs from a real BONELAB install. Only needed when the mod starts using more of the game's API
# (the build fails with a missing type/member against the stubs) or after a game update.
#   BONELAB_DIR  game folder (MelonLoader started once, so MelonLoader/Il2CppAssemblies exists)
set -euo pipefail
cd "$(dirname "$0")/.."
: "${BONELAB_DIR:?set BONELAB_DIR to the BONELAB game folder}"
[ -d "$BONELAB_DIR/MelonLoader/Il2CppAssemblies" ] || { echo "no MelonLoader/Il2CppAssemblies in $BONELAB_DIR"; exit 1; }
[ -f deps/.complete ] || ./tools/fetch-deps.sh
[ -f native/a2native.dll ] || { echo "build native/a2native.dll first (./native/build-aria2.sh)"; exit 1; }

tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
# 1. compile the mod against the REAL assemblies (BONELAB_DIR is set), 2. record what it uses, 3. write the stubs
dotnet build FastMods.csproj -c Release --no-incremental -o "$tmp/real"
dotnet build tools/StubGen -c Release -o "$tmp/stubgen"
dotnet "$tmp/stubgen/StubGen.dll" \
  --mod "$tmp/real/FastMods.dll" \
  --il2cpp "$BONELAB_DIR/MelonLoader/Il2CppAssemblies" \
  --search "$BONELAB_DIR/MelonLoader/net6" --search deps/netref \
  --refs deps/LabFusion.dll \
  --out stubs
echo "stubs regenerated in $(pwd)/stubs - now check that a plain ./build.sh (without BONELAB_DIR) still works"
