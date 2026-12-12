#!/usr/bin/env bash
# Builds the Thunderstore package: dist/FastMods-<version>.zip   (EMBED_NATIVE=1: single-file variant, dist/FastMods-<version>-embedded.zip)
# Icon: ./icon.png (repo root). Layout (what r2modman expects for BONELAB):  manifest.json, icon.png, README.md (the repo README), CHANGELOG.md, Mods/FastMods.dll, UserLibs/a2native.dll
#   (the UserLibs file is left out of the EMBED_NATIVE=1 variant, where it is inside FastMods.dll)
# The version comes from thunderstore/manifest.json. Runs ./build.sh first unless SKIP_BUILD=1.
set -euo pipefail
cd "$(dirname "$0")/.."
command -v zip >/dev/null || { echo "need zip"; exit 1; }
command -v python3 >/dev/null || { echo "need python3"; exit 1; }
[ "${SKIP_BUILD:-0}" = 1 ] || ./build.sh
[ -f dist/FastMods.dll ] || { echo "dist/FastMods.dll missing"; exit 1; }
if [ "${EMBED_NATIVE:-0}" = 1 ]; then
  [ ! -f dist/a2native.dll ] || { echo "dist/a2native.dll exists: dist/ holds a two-file build, rebuild with EMBED_NATIVE=1"; exit 1; }
  SUFFIX=-embedded
else
  [ -f dist/a2native.dll ] || { echo "dist/a2native.dll missing: dist/ holds a single-file build, rebuild without EMBED_NATIVE"; exit 1; }
  SUFFIX=
fi

python3 - <<'PY'
import json, re, struct, sys
m = json.load(open("thunderstore/manifest.json", encoding="utf-8"))
assert re.fullmatch(r"[A-Za-z0-9_]{1,128}", m["name"]), "bad name"
assert re.fullmatch(r"\d+\.\d+\.\d+", m["version_number"]), "version must be Major.Minor.Patch"
assert len(m["description"]) <= 250, "description over 250 characters"
assert isinstance(m["dependencies"], list) and "website_url" in m
d = open("icon.png", "rb").read(24)
assert d[:8] == b"\x89PNG\r\n\x1a\n" and struct.unpack(">II", d[16:24]) == (256, 256), "icon must be a 256x256 PNG"
PY
VERSION=$(python3 -c 'import json;print(json.load(open("thunderstore/manifest.json"))["version_number"])')

stage=$(mktemp -d); trap 'rm -rf "$stage"' EXIT
mkdir "$stage/Mods"
PARTS=Mods
if [ -z "$SUFFIX" ]; then mkdir "$stage/UserLibs"; cp dist/a2native.dll "$stage/UserLibs/"; PARTS="Mods UserLibs"; fi
cp thunderstore/manifest.json icon.png thunderstore/CHANGELOG.md "$stage/"
# The package README is the repo README; relative links would break on Thunderstore, so make them absolute.
python3 - "$stage/README.md" <<'PY'
import re, sys
base = "https://github.com/the-owen-programmer/FastMods"
s = open("README.md", encoding="utf-8").read()
# Thunderstore renders plain markdown, not GitHub's extensions: drop alert markers ("> [!IMPORTANT]") and turn
# raw HTML tables into pipe tables.
s = re.sub(r"^> \[![A-Za-z]+\]\s*\n", "", s, flags=re.M)
def html_table(m):
    def cell(c):
        c = re.sub(r"</?code>", "`", c)
        c = re.sub(r"<[^>]+>", "", c)
        return c.replace("|", "\\|").strip()
    rows = [[cell(c) for c in re.findall(r"<t[hd][^>]*>(.*?)</t[hd]>", r, flags=re.S)]
            for r in re.findall(r"<tr[^>]*>(.*?)</tr>", m.group(0), flags=re.S)]
    out = ["| " + " | ".join(rows[0]) + " |", "|" + "|".join(["---"] * len(rows[0])) + "|"]
    out += ["| " + " | ".join(r) + " |" for r in rows[1:]]
    return "\n".join(out)
s = re.sub(r"<table>.*?</table>", html_table, s, flags=re.S)
# On the Thunderstore page that link would point to itself, so keep the text without it.
s = re.sub(r"^1\. \[Install the mod using thunderstore\]\([^)]*\)$", "1. Install the mod using thunderstore", s, flags=re.M)
s = re.sub(r"\]\(#", "](" + base + "#", s)
s = re.sub(r"\]\((?!https?://|mailto:)([^)#]+)\)", lambda m: "](" + base + "/blob/main/" + m.group(1) + ")", s)
open(sys.argv[1], "w", encoding="utf-8").write(s)
PY
cp LICENSE THIRD_PARTY_NOTICES.md "$stage/"
cp dist/FastMods.dll "$stage/Mods/"
out="$(pwd)/dist/FastMods-$VERSION$SUFFIX.zip"
rm -f "$out"
(cd "$stage" && zip -qr -X -D "$out" manifest.json icon.png README.md CHANGELOG.md LICENSE THIRD_PARTY_NOTICES.md $PARTS)
echo "package: $out"
unzip -l "$out"
