#!/usr/bin/env bash
# Builds native/a2native.dll: libaria2 (patched) + the C shim, cross-compiled for Windows x64 with mingw-w64.
# Needs: x86_64-w64-mingw32-g++, make, curl, tar, patch.   Output: native/a2native.dll
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
VER=1.37.0
SHA256=60a420ad7085eb616cb6e2bdf0a7206d68ff3d37fb5a956dc44242eb2f79b66b   # aria2-1.37.0.tar.xz as used for the published build
WORK="${WORK:-$HERE/build}"
mkdir -p "$WORK" && cd "$WORK"

if [ ! -f aria2.tar.xz ]; then
  curl -fL -o aria2.tar.xz "https://github.com/aria2/aria2/releases/download/release-$VER/aria2-$VER.tar.xz"
fi
echo "$SHA256  aria2.tar.xz" | sha256sum -c -
[ -d "aria2-$VER" ] || tar xf aria2.tar.xz
cd "aria2-$VER"
PATCH="$HERE/patches/0001-short-idle-wait.patch"
# skip only if the patch is verifiably applied already; otherwise apply it, and stop the build if it does not apply
if patch -p1 -R -s -f --dry-run < "$PATCH" >/dev/null 2>&1; then echo "patch already applied"; else patch -p1 -N < "$PATCH"; fi

if [ ! -f Makefile ]; then
  ./configure --host=x86_64-w64-mingw32 --prefix="$WORK/out" \
    --enable-libaria2 --enable-shared --disable-static --disable-nls \
    --disable-bittorrent --disable-metalink --disable-websocket \
    --with-wintls --without-openssl --without-gnutls --without-libgcrypt --without-libnettle \
    --without-libz --without-sqlite3 --without-libxml2 --without-libexpat --without-libcares \
    --without-libssh2 --without-appletls --without-libuv --without-jemalloc --without-tcmalloc \
    ARIA2_STATIC=no
fi
make -j"$(nproc)"
make install   # installs headers into $WORK/out/include

# The shim and the aria2 objects are linked into one DLL with a static runtime, so it depends only on Windows system DLLs.
x86_64-w64-mingw32-g++ -std=gnu++11 -O2 -c "$HERE/a2shim.cpp" -I"$WORK/out/include" -o "$WORK/a2shim.o"
x86_64-w64-mingw32-g++ -shared -static -s -o "$HERE/a2native.dll" "$WORK/a2shim.o" src/.libs/*.o \
  -lws2_32 -lcrypt32 -lsecur32 -ladvapi32 -liphlpapi -lshlwapi -lole32 -lpsapi
echo "built $HERE/a2native.dll"
