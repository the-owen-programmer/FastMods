#!/usr/bin/env bash
# Downloads the build-time dependencies into ./deps (pinned versions, sha256-checked):
#   MelonLoader (MelonLoader.dll, 0Harmony.dll, Il2CppInterop.*)  - LavaGang/MelonLoader release
#   LabFusion.dll                                                  - Lakatrazz/BONELAB-Fusion release
#   .NET 6 reference assemblies                                    - Microsoft.NETCore.App.Ref from nuget.org
# The game's own assemblies are NOT downloaded: the build uses the stubs in ./stubs instead.
# Needs: curl, unzip, sha256sum.
set -euo pipefail
cd "$(dirname "$0")/.."

ML_VER=0.7.3;     ML_SHA=5b2b2f3d1cd42b59ec886c5bdc2663edae87a0097a4f4a8f58c0965a99dda416
FUSION_VER=1.14.3; FUSION_SHA=df1bdcd3cfc312c8857c42e3643c475e70dd68a22ba84a4a01d1ecdc14f30bb5
NETREF_VER=6.0.36; NETREF_SHA=f4b66056820517ca8dc94bbc91d26b6062eeb4c17f70bd8af361cddb2c30971f

for t in curl unzip sha256sum; do command -v "$t" >/dev/null || { echo "need $t"; exit 1; }; done
mkdir -p deps/.cache
rm -f deps/.complete

get() {  # url file sha256
  if [ -f "$2" ] && echo "$3  $2" | sha256sum -c --status; then return; fi
  echo "downloading $(basename "$2")"
  curl -fsSL --retry 3 -o "$2.part" "$1"
  echo "$3  $2.part" | sha256sum -c --status || { echo "sha256 mismatch for $1"; rm -f "$2.part"; exit 1; }
  mv "$2.part" "$2"
}

get "https://github.com/LavaGang/MelonLoader/releases/download/v$ML_VER/MelonLoader.x64.zip" deps/.cache/MelonLoader.x64.zip "$ML_SHA"
get "https://github.com/Lakatrazz/BONELAB-Fusion/releases/download/v$FUSION_VER/LabFusion.dll" deps/.cache/LabFusion.dll "$FUSION_SHA"
get "https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.ref/$NETREF_VER/microsoft.netcore.app.ref.$NETREF_VER.nupkg" deps/.cache/netref.nupkg "$NETREF_SHA"

rm -rf deps/MelonLoader deps/netref
mkdir -p deps/MelonLoader/net6 deps/netref
unzip -qo deps/.cache/MelonLoader.x64.zip \
  'MelonLoader/net6/MelonLoader.dll' 'MelonLoader/net6/0Harmony.dll' \
  'MelonLoader/net6/Il2CppInterop.Runtime.dll' 'MelonLoader/net6/Il2CppInterop.Common.dll' -d deps
cp deps/.cache/LabFusion.dll deps/LabFusion.dll
unzip -qoj deps/.cache/netref.nupkg 'ref/net6.0/*.dll' -d deps/netref

touch deps/.complete
echo "dependencies ready in $(pwd)/deps (MelonLoader $ML_VER, Fusion $FUSION_VER, .NET ref $NETREF_VER)"
