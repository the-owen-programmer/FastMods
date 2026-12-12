# FastMods

> [!IMPORTANT]
> AI Generation Warning, this project was generated using an LLM. I personally dislike when people don't disclose they used an LLM in a project, so I'm putting this message here.
> Honestly, the only reason I made this is for my own personal use, if you wanna fix anything, or add more features, make a pull request (I might not answer it quickly, sorry.) or fork it.


A MelonLoader mod for **BONELAB** (PC-only for now) that replaces slow mod.io downloading and installing, both in the game and in Fusion.

- **Multi-connection downloads** through [libaria2](https://aria2.github.io/) instead of one HTTP stream.
- **Parallel unzip**: several files at once, on the thread pool.
- **No main-thread disk work** for the download, unzip and install steps, so no frame hitches while mods install (see [How it works](#how-it-works) for what still runs on the main thread).
- **ModioModNetworker-compatible lobby announcements**, so lobbies can pre-download avatars, spawnables and levels, with or without ModioModNetworker installed on the other side (Please uninstall ModioModNetworker, see [Install](#install)).


## Install

1. [Install the mod using thunderstore](https://example.com/TODO-PLACEHOLDER-REMOVE-ME)
2. Enjoy! It works without any other setup.

**Fusion is optional.** Without it, only the game's own downloader is replaced, which is also slow.

**Do not run it together with ModioModNetworker.** FastMods re-implements that mod's lobby message. If both are loaded, FastMods detects the conflict, logs an error and leaves its lobby announcements off (the downloader speed-ups still work). The networker also syncs your whole mod.io subscription list at every launch and takes over Fusion's downloads (`OverrideFusionDL`); FastMods does neither.

## Settings

`UserData/MelonPreferences.cfg`, category `[FastMods]`:

<table>
  <thead>
    <tr><th>Setting</th><th>Default</th><th>Description</th></tr>
  </thead>
  <tbody>
    <tr><td><code>Enabled</code></td><td><code>true</code></td><td>Master switch. <code>false</code> leaves every downloader as the game/Fusion ships it.</td></tr>
    <tr><td><code>Connections</code></td><td><code>8</code></td><td>aria2 connections per download.</td></tr>
    <tr><td><code>ExtractThreads</code></td><td><code>min(8, max(2, cores/2))</code></td><td>Parallel unzip workers per mod (1-32).</td></tr>
    <tr><td><code>CheckCertificate</code></td><td><code>true</code></td><td>Verify TLS certificates for the aria2 CDN download. The mod.io token request always verifies. Downloads are also checked against the MD5 mod.io reports; with this off, a Fusion download that has no MD5 is refused.</td></tr>
    <tr><td><code>LobbyAnnounce</code></td><td><code>true</code></td><td>Send and receive the ModioModNetworker-compatible lobby messages.</td></tr>
    <tr><td><code>AutoDownloadAvatars</code> / <code>AutoDownloadSpawnables</code> / <code>AutoDownloadLevels</code></td><td><code>true</code> (levels: <code>false</code>)</td><td>Download what other players announce.</td></tr>
    <tr><td><code>MaxAutoDownloadMb</code></td><td><code>500</code></td><td>Size cap for avatars and spawnables.</td></tr>
    <tr><td><code>MaxLevelAutoDownloadGb</code></td><td><code>1</code></td><td>Size cap for levels.</td></tr>
    <tr><td><code>TemporaryLobbyMods</code></td><td><code>false</code></td><td>Install lobby downloads as temporary mods.</td></tr>
    <tr><td><code>DownloadMatureContent</code></td><td><code>false</code></td><td>Allow downloading mature-rated content.</td></tr>
    <tr><td><code>Verbose</code></td><td><code>true</code></td><td>Log every step to the MelonLoader log and <code>UserData/FastMods/fastmods.log</code>. Set to <code>false</code> once everything works.</td></tr>
  </tbody>
</table>

Fusion's own limits still apply to lobby downloads (for example its `MaxFileSize`, 2000 MB by default, although, this is changable in it's settings).

## How it works

**The game's mod.io menu** (`ModDownloader.DownloadMod`): a Harmony prefix takes over the download. It asks the game's own mod.io client for the file's download URL, downloads with aria2 into the game's `ModsStaging/Downloads`, reads the pallet manifest from the zip with plain .NET, unzips in parallel, moves the result into `Mods/<barcode>`, and lets the game's `AssetWarehouse` register the pallet. The game's progress callback is fed from aria2, so the in-game percentage still works. If anything needed is missing (for example no mod.io client), it falls back to the game's own downloader for that mod.

**Fusion** (`ModIODownloader.CoDownloadWithToken`, `ModDownloadManager.CoLoadPalletFromZip`): the same idea. mod.io answers a download request with a redirect to its CDN; FastMods resolves that redirect itself so your mod.io token is never sent to the CDN, then hands the CDN URL to aria2. Unzip, replacing an old copy, moving into place and cleanup run on the thread pool. Fusion's own queue, callbacks, size limits and pallet loader are still used.

**Lobby announcements**: Fusion tags a module message with a hash of the assembly name and type name. FastMods registers its own handler and re-tags it as `ModioModNetworker.ModlistMessage`, so it reads and writes the same message as ModioModNetworker. It announces your avatar, items you spawn (at most once per pallet per minute) and the level you host, and queues what others announce on Fusion's downloader.

**Threads.** aria2 runs on its own native thread. The redirect lookup, manifest read, unzip and file moves run on the thread pool. On the main thread FastMods only: polls download progress, reports progress to the UI, calls the game's/Fusion's APIs, and registers the finished pallet. Logging goes through a background writer.

aria2 is not thread-safe, so a small C shim (`native/a2shim.cpp`) owns the aria2 session on one worker thread and exposes a polling C API that the mod calls through P/Invoke.

## What has been tested

Verified in game (Linux/Proton, using newest Proton so it should work on windows):
- Fusion downloads from lobbies: 3 MB to 697 MB mods, up to about 98 MB/s on a gigabit-class connection (mod.io is slow here); unzip 15 to 440 ms; no errors.
- The Fusion cosmetics download from the BitMart page.
- The lobby announcement handler registers and receives other players' announcements.
- The takeover of the game's own mod.io menu download (`DownloadMod`)
- Sending announcements to a client running the real ModioModNetworker

Please open an issue with `UserData/FastMods/fastmods.log` if something fails, (and preferably your game's logs too, although not required).

## Build

You do **not** need the game installed. `build.sh` downloads what it needs (pinned versions, sha256-checked): MelonLoader, `LabFusion.dll` (from the Fusion release) and the .NET 6 reference assemblies. The game's own assemblies are replaced by small stubs in [`stubs/`](stubs/README.md) that declare only the types and members the mod uses.

Tools needed: .NET SDK 6 or newer, `x86_64-w64-mingw32-g++` (to build the native library), `make`, `patch`, `curl`, `unzip`, `zip`, `xz`, `tar`, `sha256sum`.

```bash
# Arch
sudo pacman -S --needed dotnet-sdk mingw-w64-gcc make patch curl unzip zip xz tar coreutils pkgconf

# Debian / Ubuntu
sudo apt install dotnet-sdk-8.0 g++-mingw-w64-x86-64 build-essential patch curl unzip zip xz-utils pkg-config
```

```bash
./build.sh                  # -> dist/FastMods.dll + dist/a2native.dll
EMBED_NATIVE=1 ./build.sh   # -> dist/FastMods.dll only (a2native.dll embedded inside it)
```

What it does: `tools/fetch-deps.sh` (downloads into `deps/`), then builds `native/a2native.dll` if it doesn't exist (downloads aria2 1.37.0, verifies its sha256, applies the patch, links the shim; `REBUILD_NATIVE=1` forces it), then `dotnet build`. By default the native library stays a separate file: `FastMods.dll` goes in `Mods/` and `a2native.dll` in `UserLibs/`, where the mod loads it from. `EMBED_NATIVE=1` gives the older single-file build, which embeds `a2native.dll` and writes it to `UserData/FastMods/` on first launch. The same script runs in GitHub Actions (`.github/workflows/build.yml`), which is why forks build without any setup.

`./tools/package.sh` also builds the Thunderstore package `dist/FastMods-<version>.zip` (`Mods/FastMods.dll` + `UserLibs/a2native.dll`; with `EMBED_NATIVE=1`, `dist/FastMods-<version>-embedded.zip` with only `Mods/FastMods.dll`; files in `thunderstore/`; its README is this one, with links made absolute; the version comes from `thunderstore/manifest.json`, keep it in sync with `MelonInfo` in `src/Mod.cs`).

To build against a real game install instead of the stubs, set `BONELAB_DIR` (the game folder; MelonLoader must have been started once so `MelonLoader/Il2CppAssemblies` exists). If the mod starts using more of the game's API, regenerate the stubs with `BONELAB_DIR=... ./tools/make-stubs.sh`.

`native/patches/0001-short-idle-wait.patch` is the only change to aria2: it caps the idle event-loop wait at 20 ms. Without it a new download can wait up to a second before aria2 notices it.

## License

GPL-2.0-or-later

Obviously not affiliated with Stress Level Zero, mod.io, BONELAB-Fusion (by Lakatrazz), or ModioModNetworker (by notnotnotswipez) authors.
