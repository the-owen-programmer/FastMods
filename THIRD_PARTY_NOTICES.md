# Third-party notices

FastMods is licensed under the GNU General Public License, version 2 (see `LICENSE`).

## aria2 / libaria2 (GPL-2.0-or-later)
FastMods embeds a build of libaria2 1.37.0 (https://aria2.github.io/), Copyright (C) Tatsuhiro Tsujikawa and contributors.
The exact source is fetched by `native/build-aria2.sh` with one modification, `native/patches/0001-short-idle-wait.patch`
(caps the idle event-loop wait at 20 ms so new downloads start immediately). The embedded binary is built from that script.

## BONELAB-Fusion (MIT)
FastMods patches the mod downloader of BONELAB-Fusion (https://github.com/Lakatrazz/BONELAB-Fusion), and `src/FusionPatch.cs`
follows the structure of its `ModIODownloader` and `ModDownloadManager` code. Fusion's license:

MIT License

Copyright (c) 2023 Lakatrazz

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## ModioModNetworker
`src/NetworkerCompat.cs` implements the same lobby message format as ModioModNetworker by notnotnotswipez
(https://github.com/notnotnotswipez/ModioModNetworker) so both mods interoperate. The message layout (field order, enum values, and how the mod info is packed into one separator-joined string) is reproduced
so the two mods can read each other's messages; FastMods' own handler, sending and downloading code is separate. No license file was
found in that repository when this was written, so please treat the layout code in `NetworkerCompat.cs` as derived from it. All credit for the idea and the protocol goes to its author.

## Build-time downloads and stubs
`tools/fetch-deps.sh` downloads MelonLoader (Apache-2.0 / LavaGang), `LabFusion.dll` (MIT / Lakatrazz) and Microsoft's .NET 6 reference assemblies (MIT) at build time; none of them is stored in this repository or shipped in `FastMods.dll`.
`stubs/` contains declaration-only stand-ins (names and signatures, no code) for the few game types the mod calls; see `stubs/README.md`. `tools/StubGen` uses Mono.Cecil (MIT).
