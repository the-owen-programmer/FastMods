# Changelog

## 1.1.0
- Fixed: downloads from the game's own mod.io menu (including "Download All") now go through FastMods. Before, they failed straight away, and with 1.0.x installed they failed even with `Enabled = false`.
- `a2native.dll` (the aria2 download library) now ships as its own file in `UserLibs/` instead of being unpacked from `FastMods.dll` into `UserData/FastMods/` on first launch. The old `UserData/FastMods/a2native.dll` is no longer used and can be deleted.

## 1.0.1
- Package page fixes (README formatting). No functional changes.

## 1.0.0
- First release.
- Replaces the game's mod.io download/install with multi-connection downloads (libaria2) and parallel unzip.
- Replaces Fusion's lobby downloader the same way.
- ModioModNetworker-compatible lobby announcements (avatars, spawnables, levels).
