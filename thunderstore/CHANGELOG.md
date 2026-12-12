# Changelog

## 1.1.0

### Game mod.io menu downloads
- **Fixed:** downloads from the game's own mod.io menu (including "Download All") now go through FastMods. In 1.0.x they failed straight away, even with `Enabled = false`.
- `DownloadMod` is now hooked natively instead of with a Harmony patch, which corrupted the download's cancellation token for every caller, the game's own downloader included.
- Every redirect of a download URL is followed and checked (https and a mod.io host only) before aria2 gets the final URL.
- Downloads are checked against the MD5 mod.io reports.
- A download that stops receiving data for 2 minutes is cancelled, and its partial file is deleted.
- Pallet barcodes and folder names from the zip are validated, so a mod can't install outside the Mods folder.
- An installed pallet is only replaced once the game has accepted the new one. If the game rejects it, the old copy is put back.
- Updating a pallet that is already loaded installs the new files, which take effect after a restart, instead of failing.
- Two downloads of the same pallet can no longer install into the same folder at the same time.

### Fusion lobby downloads
- Your mod.io token is only sent to mod.io's API, never to the CDN or to a redirect target.
- Every redirect is checked, and the download is verified with the MD5 mod.io reports.
- Fusion's size limit also applies when a server doesn't report the file size.
- An error in one download no longer stalls Fusion's download queue for the rest of the session.
- An installed pallet is only replaced once the game has accepted the new one (rolled back otherwise), and only by the same pallet, never by a different mod that uses the same folder name.
- The game menu and Fusion share a lock per install folder, so they can't replace the same mod at once.

### Lobby announcements (ModioModNetworker-compatible)
- Malformed announcements are ignored instead of throwing.
- Text fields are cleaned, and summaries are capped at 500 characters.
- When hosting, announcements are only relayed if they pass the same filters you apply yourself, and they're rate-limited by the actual sender, not by the player ID written in the message.

### Downloader (aria2)
- `a2native.dll` now ships as its own file in `UserLibs/` instead of being unpacked from `FastMods.dll` into `UserData/FastMods/` on first launch. The old `UserData/FastMods/a2native.dll` is no longer used and can be deleted.
- A download abandoned by the game or Fusion is cancelled after 3 minutes, and its partial file is deleted.
- Startup reports a real error if the aria2 session can't be created. Cancelling a download now removes it properly in aria2.
- `aria2.log` only records warnings, and `fastmods.log` rotates at about 8 MB.
- `Connections` (1–16) and `ExtractThreads` (1–32) are clamped to valid ranges, with a warning. A warning is also logged when `CheckCertificate` is off.

### Build
- Thunderstore packaging (`tools/package.sh`). CI now builds the package and uploads it as an artifact.
- CI actions are pinned to commits and use a read-only token. The native build stops if the aria2 patch doesn't apply.
- `EMBED_NATIVE=1` still builds the old single-file `FastMods.dll`.

## 1.0.1
- Package page fixes (README formatting). No functional changes.

## 1.0.0
- First release.
- Replaces the game's mod.io download/install with multi-connection downloads (libaria2) and parallel unzip.
- Replaces Fusion's lobby downloader the same way.
- ModioModNetworker-compatible lobby announcements (avatars, spawnables, levels).
