// SPDX-License-Identifier: GPL-2.0-or-later
// FastMods: replaces BONELAB's built-in mod.io downloader/installer (ModDownloader.DownloadMod).
//   download : libaria2 (multi-connection) straight to ModsStaging/Downloads/*.mrwdl
//   unzip    : plain .NET, several entries in parallel, no per-file main-thread hop
//   install  : move into Mods/<barcode>, then the game's own AssetWarehouse loads the pallet
// All IL2CPP calls happen on the main thread (queued from OnUpdate); everything heavy runs on the thread pool.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MelonLoader;
using Il2CppCysharp.Threading.Tasks;
using Il2CppSLZ.Marrow.Forklift;
using Il2CppSLZ.Marrow.Forklift.Model;
using Il2CppSLZ.Marrow.Warehouse;
using Il2CppSLZ.ModIO;
using Il2CppSLZ.ModIO.ApiModels;
using Il2ZipArchive = Il2CppSystem.IO.Compression.ZipArchive;

[assembly: MelonInfo(typeof(FastMods.Mod), "FastMods", "1.1.0", "local")]
[assembly: MelonGame("Stress Level Zero", "BONELAB")]

namespace FastMods
{
    public class Mod : MelonMod
    {
        internal static Mod I;
        static MelonPreferences_Entry<int> _connections;
        static MelonPreferences_Entry<int> _extractThreads;
        static MelonPreferences_Entry<bool> _checkCert;
        static MelonPreferences_Entry<bool> _enabled;
        static readonly ConcurrentQueue<Action> MainQ = new ConcurrentQueue<Action>();
        static bool _aria2Ok;
        internal static bool Enabled => _enabled.Value;
        // aria2 accepts 1..16 connections per server; anything else would make every download fail
        internal static int Connections => Math.Clamp(_connections.Value, 1, 16);
        // more workers than this only adds file handles and contention
        internal static int ExtractThreads => Math.Clamp(_extractThreads.Value, 1, 32);
        internal static bool CheckCert => _checkCert.Value;
        static MelonPreferences_Entry<bool> _lobbyAuto, _autoAv, _autoSp, _autoLv, _tempLobby, _mature;
        static MelonPreferences_Entry<double> _maxMb, _maxLvGb;
        internal static bool LobbyAuto => _lobbyAuto.Value;
        internal static bool AutoAvatars => _autoAv.Value;
        internal static bool AutoSpawnables => _autoSp.Value;
        internal static bool AutoLevels => _autoLv.Value;
        internal static bool TempLobbyMods => _tempLobby.Value;
        internal static bool AllowMature => _mature.Value;
        internal static double MaxMb => _maxMb.Value;
        internal static double MaxLevelGb => _maxLvGb.Value;
        static MelonPreferences_Entry<int> _maxLobbyDl;
        internal static int MaxLobbyDownloads => _maxLobbyDl.Value;
        static MelonPreferences_Entry<bool> _verbose;
        static string _vlog;
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        static readonly object VL = new object();

        // Verbose logging: every step, with thread id and time since start. Goes to the MelonLoader log and UserData/FastMods/fastmods.log.
        // lines are queued and written by one background thread so logging never does disk/console work on the calling (often main) thread
        static readonly System.Collections.Concurrent.BlockingCollection<(string line, string stamp)> VQ = new System.Collections.Concurrent.BlockingCollection<(string, string)>();
        static Thread _vthread;
        static void StartLogWriter()
        {
            if (_vthread != null) return;
            _vthread = new Thread(() =>
            {
                var batch = new System.Text.StringBuilder();
                foreach (var first in VQ.GetConsumingEnumerable())
                {
                    batch.Clear();
                    var item = first;
                    do
                    {
                        try { I?.LoggerInstance.Msg(item.line); } catch { }
                        batch.Append(item.stamp).Append(' ').Append(item.line).Append(Environment.NewLine);
                    } while (VQ.TryTake(out item));
                    try
                    {
                        // keep the log bounded: one rotated generation of at most ~8 MB
                        var fi = new FileInfo(_vlog);
                        if (fi.Exists && fi.Length > 8 << 20) { File.Copy(_vlog, _vlog + ".1", true); File.WriteAllText(_vlog, ""); }
                        File.AppendAllText(_vlog, batch.ToString());
                    }
                    catch { }
                }
            }) { IsBackground = true, Name = "FastMods log" };
            _vthread.Start();
        }
        internal static void V(string msg)
        {
            if (_verbose == null || !_verbose.Value) return;
            VQ.Add(($"[V +{Clock.Elapsed.TotalSeconds,8:F3}s t{Environment.CurrentManagedThreadId,-3}] {msg}", DateTime.Now.ToString("HH:mm:ss.fff")));
        }

        public override void OnInitializeMelon()
        {
            I = this;
            var cat = MelonPreferences.CreateCategory("FastMods");
            _enabled = cat.CreateEntry("Enabled", true);
            _connections = cat.CreateEntry("Connections", 8, description: "aria2 connections per download (1-16)");
            _extractThreads = cat.CreateEntry("ExtractThreads", Math.Min(8, Math.Max(2, Environment.ProcessorCount / 2)), description: "parallel unzip workers per mod (1-32)");
            _checkCert = cat.CreateEntry("CheckCertificate", true);
            _lobbyAuto = cat.CreateEntry("LobbyAnnounce", true, description: "send/receive the ModioModNetworker-compatible lobby mod announcements");
            _autoAv = cat.CreateEntry("AutoDownloadAvatars", true);
            _autoSp = cat.CreateEntry("AutoDownloadSpawnables", true);
            _autoLv = cat.CreateEntry("AutoDownloadLevels", false, description: "levels are large; off by default");
            _maxMb = cat.CreateEntry("MaxAutoDownloadMb", 500.0, description: "avatars/spawnables");
            _maxLvGb = cat.CreateEntry("MaxLevelAutoDownloadGb", 1.0);
            _tempLobby = cat.CreateEntry("TemporaryLobbyMods", false, description: "delete lobby downloads when the game restarts");
            _mature = cat.CreateEntry("DownloadMatureContent", false);
            _maxLobbyDl = cat.CreateEntry("MaxLobbyDownloadsPerSession", 30, description: "most lobby auto-downloads per lobby session (0 = none)");
            _verbose = cat.CreateEntry("Verbose", true, description: "log every step in detail (also to UserData/FastMods/fastmods.log)");
            try { string d0 = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "FastMods"); Directory.CreateDirectory(d0); _vlog = Path.Combine(d0, "fastmods.log"); } catch { }
            StartLogWriter();
            if (_connections.Value < 1 || _connections.Value > 16) LoggerInstance.Warning($"Connections={_connections.Value} is outside 1-16; using {Connections}");
            if (_extractThreads.Value < 1 || _extractThreads.Value > 32) LoggerInstance.Warning($"ExtractThreads={_extractThreads.Value} is outside 1-32; using {ExtractThreads}");
            if (!_checkCert.Value) LoggerInstance.Warning("CheckCertificate is off: aria2 downloads accept any TLS certificate. Turn it back on unless you know why you need it.");
            V($"FastMods starting. prefs: enabled={_enabled.Value} connections={Connections} extractThreads={ExtractThreads} checkCert={_checkCert.Value}; cores={Environment.ProcessorCount}");

            try
            {
                string dir = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "FastMods");
                Directory.CreateDirectory(dir);   // holds aria2.log
                V("loading aria2 native dll");
                string lib = Aria2.Load(dir);
                V("aria2 dll loaded from " + lib + ", starting worker");
                Aria2.Start(Path.Combine(dir, "aria2.log"));
                _aria2Ok = true;
                V("aria2 worker started");
            }
            catch (Exception e) { LoggerInstance.Error("aria2 failed to load; FastMods disabled: " + e); }

            if (!_aria2Ok) return;
            try
            {
                // Native hook, not a Harmony patch: see DownloadModHook for why.
                string why = DownloadModHook.Install();
                if (why == null) LoggerInstance.Msg("FastMods ready: ModDownloader.DownloadMod replaced (aria2, " + Connections + " connections, " + ExtractThreads + " unzip threads)");
                else LoggerInstance.Warning("mod.io menu downloads left to the game: " + why);
            }
            catch (Exception e) { LoggerInstance.Error("patch failed: " + e); }
        }

        public override void OnLateInitializeMelon()
        {
            if (!_aria2Ok) return;
            try
            {
                if (!MelonBase.RegisteredMelons.Any(m => m.Info.Name == "LabFusion" || m.GetType().Assembly.GetName().Name == "LabFusion")) { V("LabFusion not loaded: skipping Fusion patch"); return; }
                FusionPatch.Apply(HarmonyInstance);
                LoggerInstance.Msg("Fusion downloader replaced (aria2 + parallel unzip)");
                try { Compat.NetworkerCompat.Apply(HarmonyInstance); LoggerInstance.Msg("lobby announcements active (ModioModNetworker-compatible)"); }
                catch (Exception e) { LoggerInstance.Error("lobby announcements failed: " + e); }
            }
            catch (Exception e) { LoggerInstance.Error("Fusion patch failed: " + e); }
        }

        public override void OnDeinitializeMelon() { try { if (_aria2Ok) Aria2.Stop(); } catch { } }

        public override void OnUpdate()
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4 && MainQ.TryDequeue(out var a)) a();
        }

        internal static Task<T> OnMain<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainQ.Enqueue(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
            return tcs.Task;
        }
        internal static Task OnMain(Action f) => OnMain<bool>(() => { f(); return true; });

        // ---------------------------------------------------------------- the replacement
        // Called from the native DownloadMod hook. true: FastMods handles the download and `result` is the task the game
        // gets; false: the game's own downloader runs.
        internal static bool TryTakeOverDownload(ModListing listing, ModTarget target, Il2CppSystem.IProgress<FileDownloadProgress> progress,
                                                 Il2CppSystem.Threading.CancellationTokenSource ctSource, out UniTask<Pallet> result)
        {
            result = null;
            try
            {
                V($"DownloadMod hook entered. enabled={_enabled.Value} listing null={listing == null} target={(target == null ? "null" : target.GetIl2CppType().FullName)}");
                if (!_enabled.Value) return false;
                var io = target?.TryCast<ModIOModTarget>();
                if (io == null) { V("not a ModIOModTarget -> game downloader"); return false; } // not a mod.io target: let the game handle it

                var mgr = ModDownloader.ModIOManager;
                V($"ModDownloader.ModIOManager null={mgr == null}");
                var api = mgr?.ModIOAPI;
                V($"ModIOManager.ModIOAPI null={api == null}");
                if (api == null)
                {
                    var found = UnityEngine.Object.FindObjectsOfType<ModIOManager>();
                    I.LoggerInstance.Warning($"ModDownloader.ModIOManager null={mgr == null}, its ModIOAPI null; scene managers found: {found?.Length ?? 0}");
                    int fi = 0;
                    foreach (var m in found) { V($"scene ModIOManager #{fi++}: name={m.name} ModIOAPI null={m.ModIOAPI == null}"); if (m.ModIOAPI != null) { api = m.ModIOAPI; break; } }
                }
                if (api == null)
                {
                    I.LoggerInstance.Warning("no ModIOAPI available: using the game's own downloader for this mod");
                    return false;
                }

                var ct = ctSource == null ? new Il2CppSystem.Threading.CancellationToken(false) : new Il2CppSystem.Threading.CancellationToken(ctSource);
                bool cancelledOnEntry = ct.IsCancellationRequested;
                V($"cancellation token on entry: source null={ctSource == null} cancelled={cancelledOnEntry}");
                if (cancelledOnEntry)
                {
                    // The caller cancelled before the download started; the game's downloader reports that the way the caller expects.
                    V($"[{listing?.Title ?? ("mod " + io.ModId)}] already cancelled: game downloader");
                    return false;
                }

                var tcs = new UniTaskCompletionSource<Pallet>();
                result = tcs.Task;

                long gameId = io.GameId, modId = io.ModId, fileId = io.ModfileId;
                string title = listing?.Title ?? ("mod " + modId);
                string listingVersion = listing?.Version;
                string stagingRoot = Il2CppSLZ.Marrow.MarrowSDK.InstallStagingPath;
                string modsPath = Il2CppSLZ.Marrow.MarrowSDK.RuntimeModsPath;
                I.LoggerInstance.Msg($"[{title}] taking over download (game {gameId}, mod {modId}, file {fileId})");
                V($"staging root={stagingRoot} modsPath={modsPath} listingVersion={listingVersion} progress null={progress == null} ct.CanBeCanceled={ct.CanBeCanceled}");

                Task.Run(async () =>
                {
                    try
                    {
                        var pallet = await Run(listing, listingVersion, title, gameId, modId, fileId, stagingRoot, modsPath, api, progress, ct);
                        await OnMain(() => tcs.TrySetResult(pallet));
                    }
                    catch (Exception e)
                    {
                        I.LoggerInstance.Error($"[{title}] failed: {e}");
                        await OnMain(() => e is OperationCanceledException
                            ? tcs.TrySetCanceled(ct)
                            : tcs.TrySetException(new Il2CppSystem.Exception(e.Message)));
                    }
                });
                return true;
            }
            catch (Exception e)
            {
                I.LoggerInstance.Error("takeover failed, falling back to the game's downloader: " + e);
                result = null;
                return false;
            }
        }

        // Result<ModfileObject>.Value must not be read through the generated property: ModfileObject is a struct, and
        // Il2CppInterop's IL2CPP.PointerToValueGeneric boxes a struct field of a generic struct twice, the second time
        // from the first box's object header. The result is garbage and touching it crashes the game. Box the field once,
        // straight from its address in the boxed Result.
        static ModfileObject ReadModfile(Result<ModfileObject> r)
        {
            IntPtr field = Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_field_from_name(
                Il2CppInterop.Runtime.Il2CppClassPointerStore<Result<ModfileObject>>.NativeClassPtr, "Value");
            if (field == IntPtr.Zero) throw new InvalidOperationException("Result<ModfileObject>.Value field not found");
            IntPtr addr = r.Pointer + (int)Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(field);
            return new ModfileObject(Il2CppInterop.Runtime.IL2CPP.il2cpp_value_box(
                Il2CppInterop.Runtime.Il2CppClassPointerStore<ModfileObject>.NativeClassPtr, addr));
        }

        static async Task<Pallet> Run(ModListing listing, string listingVersion, string title, long gameId, long modId, long fileId,
                                      string stagingRoot, string modsPath, Il2CppSLZ.ModIO.ModIOAPI api,
                                      Il2CppSystem.IProgress<FileDownloadProgress> progress, Il2CppSystem.Threading.CancellationToken ct)
        {
            var log = I.LoggerInstance;
            var total = Stopwatch.StartNew();
            var lap = Stopwatch.StartNew();
            string T(string what) { var s = $"[{title}] {what} ({lap.ElapsedMilliseconds} ms)"; lap.Restart(); V("step done: " + s); return s; }
            V($"[{title}] Run() started");

            // 1) ask mod.io for the file's download URL (the game's own authenticated API client)
            V($"[{title}] step 1: GetModfile({gameId},{modId},{fileId})");
            // The token must be a real object: Il2CppSystem.Threading.CancellationToken is a reference type in the interop
            // assembly, and `default` (null) makes GetModfile throw a NullReferenceException before it reaches the game.
            // A separate token keeps the request independent of the game's; cancellation is handled by the poll loop below,
            // which checks ct.
            var apiTask = await OnMain(() => api.GetModfile(gameId, modId, fileId, 5, null, new Il2CppSystem.Threading.CancellationToken(false)));
            V($"[{title}] GetModfile returned a task, waiting for completion");
            int polls = 0; long askedAt = Environment.TickCount64;
            while (true)
            {
                var (completed, cancelled) = await OnMain(() => (apiTask.IsCompleted, ct.IsCancellationRequested));
                if (completed) break;
                if (cancelled) throw new OperationCanceledException();
                if (Environment.TickCount64 - askedAt > 60_000) throw new TimeoutException("mod.io did not answer GetModfile within 60 s");
                polls++; await Task.Delay(15);
            }
            V($"[{title}] GetModfile completed after {polls} polls");
            string url = null, md5 = null;
            await OnMain(() =>
            {
                var r = apiTask.Result;
                // r.Error is not read: like Value it is a struct field of the generic Result<T> (see ReadModfile).
                if (r.isError) throw new InvalidOperationException("GetModfile failed: mod.io returned an error (task status " + apiTask.Status + ")");
                var mf = ReadModfile(r);
                url = mf.Download.BinaryUrl;
                md5 = mf.Filehash?.Md5;
                V($"[{title}] modfile: filename={mf.Filename} size={mf.Filesize} url host={(Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "?")} urlLen={url?.Length}");
            });
            if (string.IsNullOrEmpty(url)) throw new InvalidOperationException("no download url");
            // follow the redirect chain ourselves so every hop is checked (https + mod.io host); aria2 then gets the final url
            url = await ResolveTrustedUrl(url, null);
            log.Msg(T("got download url"));

            // 2) download with aria2 into the same place/name scheme as the game
            string dlDir = Path.Combine(stagingRoot, "Downloads");
            Directory.CreateDirectory(dlDir);
            string dlName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid()}.mrwdl";
            string dlPath = Path.Combine(dlDir, dlName);
            V($"[{title}] step 2: aria2 download -> {dlPath} ({Connections} connections)");
            int id = Aria2.Add(url, dlDir, dlName, Connections, _checkCert.Value);
            V($"[{title}] aria2 id={id}");
            bool downloaded = false;
            long stallAt = Environment.TickCount64, stallDone = -1;
            int lastState = -99; long lastLog = 0;
            long lastReport = 0, lastDone = -1, totalBytes = 0;
            try
            {
                while (true)
                {
                    int st = Aria2.Poll(id, out long done, out long tot, out long speed, out int err);
                    if (tot > 0) totalBytes = tot;
                    if (st != lastState) { V($"[{title}] aria2 state {lastState} -> {st} (done={done} total={tot} err={err})"); lastState = st; }
                    if (Environment.TickCount64 - lastLog > 1000) { lastLog = Environment.TickCount64; V($"[{title}] aria2 {done / 1048576.0:F1}/{tot / 1048576.0:F1} MB, {speed / 1048576.0:F1} MB/s"); }
                    if (st == 2) break;
                    if (st == 3 || st == 4 || st == -1) throw new IOException($"aria2 download failed (state {st}, error code {err})");
                    if (done != stallDone) { stallDone = done; stallAt = Environment.TickCount64; }
                    else if (Environment.TickCount64 - stallAt > Aria2.StallMs) throw new TimeoutException($"download stalled for {Aria2.StallMs / 1000} s (state {st})");
                    if (Environment.TickCount64 - lastReport > 100 && done != lastDone)
                    {
                        lastReport = Environment.TickCount64; lastDone = done;
                        long d = done, tt = tot;
                        MainQ.Enqueue(() => { try { progress?.Report(new FileDownloadProgress(d, new Il2CppSystem.Nullable<long>(tt))); } catch { } });
                    }
                    if (await OnMain(() => ct.IsCancellationRequested)) throw new OperationCanceledException();
                    await Task.Delay(40);
                }
                Aria2.Poll(id, out long fd, out long ft, out _, out _);
                MainQ.Enqueue(() => { try { progress?.Report(new FileDownloadProgress(ft, new Il2CppSystem.Nullable<long>(ft))); } catch { } });
                double secs = Math.Max(0.001, lap.Elapsed.TotalSeconds);
                log.Msg(T($"downloaded {ft / 1048576.0:F0} MB at {ft / 1048576.0 / secs:F0} MB/s"));
                if (!string.IsNullOrWhiteSpace(md5))
                {
                    string got = await Task.Run(() => Md5Hex(dlPath));
                    if (!got.Equals(md5.Trim(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"md5 mismatch: mod.io says {md5}, file is {got}");
                    log.Msg(T("md5 ok"));
                }
                else V($"[{title}] mod.io gave no md5: skipping the hash check");
                downloaded = true;
            }
            finally
            {
                if (downloaded) Aria2.Forget(id);
                else
                {
                    // failed / cancelled / stalled: stop aria2 for real, then remove the partial file
                    await Task.Run(() => { Aria2.CancelAndWait(id); DeleteDownloadFiles(dlPath); });
                }
            }

            string staging = null, dest = null, barcode = null, backup = null;
            bool movedIn = false;
            SemaphoreSlim barcodeLock = null;
            try
            {
                // 3) read the pallet manifest in plain .NET on this worker thread (no game code, nothing on the main thread)
                V($"[{title}] step 3: read pallet manifest from {dlPath} (exists={File.Exists(dlPath)}, {(File.Exists(dlPath) ? new FileInfo(dlPath).Length : -1)} bytes)");
                string root, palletVersion;
                (barcode, palletVersion, root) = await Task.Run(() => ReadPalletInfo(dlPath));
                V($"[{title}] manifest read: barcode={barcode} version={palletVersion} root='{root}'");
                if (listingVersion != null && palletVersion != listingVersion)
                    log.Warning($"[{title}] pallet version '{palletVersion}' differs from listing '{listingVersion}'");
                log.Msg(T("read pallet manifest (" + barcode + ")"));

                // 4) unzip in parallel (plain .NET)
                if (!IsSafeBarcode(barcode)) throw new InvalidDataException("unsafe pallet barcode rejected");
                string s0 = Path.Combine(stagingRoot, barcode), d0 = Path.Combine(modsPath, barcode);
                if (!IsInside(stagingRoot, s0) || !IsInside(modsPath, d0)) throw new InvalidDataException("pallet barcode escapes install folder");
                staging = s0;
                dest = d0;
                barcodeLock = LockFor(barcode);
                await barcodeLock.WaitAsync();   // two downloads of the same pallet must not share a staging folder
                V($"[{title}] step 4: unzip -> {staging} (dest {dest}, staging existed={Directory.Exists(staging)}, dest existed={Directory.Exists(dest)})");
                SafeDeleteDir(stagingRoot, staging);
                Directory.CreateDirectory(staging);
                int files = await Task.Run(() => ExtractParallel(dlPath, staging, root ?? "", ExtractThreads));
                log.Msg(T($"unzipped {files} files on {ExtractThreads} threads"));

                // 5) move into Mods/
                V($"[{title}] step 5: move {staging} -> {dest}");
                await Task.Run(() =>
                {
                    // never destroy an installed pallet before the new one is accepted: move it aside and keep it until the load succeeded
                    if (Directory.Exists(dest))
                    {
                        string b = Path.Combine(stagingRoot, barcode + ".old-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        if (!IsInside(stagingRoot, b)) throw new InvalidDataException("bad backup path");
                        V($"[{title}] moving existing {dest} aside to {b}");
                        Directory.Move(dest, b);
                        backup = b;
                    }
                    Directory.Move(staging, dest);
                    movedIn = true;
                });
                string palletJson = Path.Combine(dest, barcode + ".pallet.json");
                if (!File.Exists(palletJson)) throw new InvalidOperationException("pallet json missing after install: " + palletJson);
                log.Msg(T("moved into Mods/"));

                // 6) let the game register the pallet
                V($"[{title}] step 6: AssetWarehouse.LoadPalletFromFolderAsync({palletJson}); AssetWarehouse.Instance null={await OnMain(() => AssetWarehouse.Instance == null)}");
                // An update of a pallet that is already loaded: loading the same barcode again would be refused as a collision
                // (and we would roll back a good update). The new files are in place; the game picks them up on the next start.
                Pallet loaded = null;
                await OnMain(() => { if (!AssetWarehouse.Instance.TryGetPallet(new Barcode(barcode), out loaded)) loaded = null; });
                if (loaded != null)
                {
                    log.Msg($"[{title}] {barcode} is already loaded: update installed to {dest}, it takes effect after a game restart");
                    if (backup != null) { var b1 = backup; backup = null; _ = Task.Run(() => { try { SafeDeleteDir(stagingRoot, b1); } catch { } }); }
                    log.Msg($"[{title}] DONE in {total.Elapsed.TotalSeconds:F1} s");
                    return loaded;
                }
                bool ok = false;
                var loadTask = await OnMain(() => AssetWarehouse.Instance.LoadPalletFromFolderAsync(palletJson, false, null, listing));
                while (await OnMain(() => loadTask.Status) == UniTaskStatus.Pending) await Task.Delay(15);
                V($"[{title}] warehouse load task finished");
                ok = await OnMain(() => loadTask.GetAwaiter().GetResult());
                log.Msg(T("warehouse load " + (ok ? "ok" : "returned false")));
                if (!ok) throw new InvalidOperationException("AssetWarehouse refused the pallet (collision or invalid data)");

                Pallet pallet = null;
                await OnMain(() => { if (!AssetWarehouse.Instance.TryGetPallet(new Barcode(barcode), out pallet)) pallet = null; });
                if (pallet == null) throw new InvalidOperationException("pallet not found in the warehouse after loading: " + barcode);
                if (backup != null) { var b0 = backup; backup = null; _ = Task.Run(() => { try { SafeDeleteDir(stagingRoot, b0); } catch { } }); }
                log.Msg($"[{title}] DONE in {total.Elapsed.TotalSeconds:F1} s");
                return pallet;
            }
            catch (Exception ex)
            {
                V($"[{title}] FAILED in step: {ex.GetType().Name}: {ex.Message}; cleaning staging {staging}");
                try { if (staging != null && Directory.Exists(staging)) SafeDeleteDir(stagingRoot, staging); } catch { }
                try
                {
                    // roll back: remove what we moved into Mods/ (a rejected pallet must not load on the next start),
                    // then put the previously installed pallet back
                    if (movedIn && dest != null && Directory.Exists(dest)) { SafeDeleteDir(modsPath, dest); V($"[{title}] removed failed install {dest}"); }
                    if (backup != null && dest != null && !Directory.Exists(dest)) { Directory.Move(backup, dest); V($"[{title}] restored previous install {dest}"); backup = null; }
                }
                catch (Exception re) { log.Error($"[{title}] could not roll back {dest} (previous install: {backup ?? "none"}): {re.Message}"); }
                throw;
            }
            finally
            {
                barcodeLock?.Release();
                V($"[{title}] cleanup: deleting {dlPath} and .aria2");
                try { File.Delete(dlPath); } catch { }
                try { File.Delete(dlPath + ".aria2"); } catch { }
            }
        }

        internal static bool IsModioHost(string h)
        {
            h = (h ?? "").ToLowerInvariant();
            return h == "mod.io" || h.EndsWith(".mod.io") || h == "modcdn.io" || h.EndsWith(".modcdn.io") || h == "modapi.io" || h.EndsWith(".modapi.io");
        }

        // Download URLs come from the mod.io API, but aria2 would follow whatever they say: require https and a mod.io host.
        internal static bool IsTrustedDownloadUrl(string url, out string why)
        {
            why = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) { why = "not an absolute url"; return false; }
            if (u.Scheme != Uri.UriSchemeHttps) { why = "not https (" + u.Scheme + ")"; return false; }
            if (!IsModioHost(u.Host)) { why = "host " + u.Host + " is not a mod.io host"; return false; }
            return true;
        }

        // Follow redirects one hop at a time, checking each with IsTrustedDownloadUrl. The bearer token (if any) only goes to the first hop.
        // Returns the url that finally answered 2xx. aria2 can still be redirected at download time, but only if the server changes its answer.
        internal static async Task<string> ResolveTrustedUrl(string url, string bearer, int maxHops = 5)
        {
            string cur = url;
            for (int hop = 0; hop <= maxHops; hop++)
            {
                if (!IsTrustedDownloadUrl(cur, out var why)) throw new InvalidOperationException("refusing download url: " + why);
                using (var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false })
                using (var client = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) })
                using (var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, cur))
                {
                    if (hop == 0 && bearer != null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
                    using (var r = await client.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
                    {
                        int sc = (int)r.StatusCode;
                        V($"resolve hop {hop}: {new Uri(cur).Host} answered {sc}");
                        if (sc >= 300 && sc < 400)
                        {
                            if (r.Headers.Location == null) throw new IOException($"redirect {sc} without a location");
                            cur = new Uri(new Uri(cur), r.Headers.Location).ToString();
                            continue;
                        }
                        if (!r.IsSuccessStatusCode) throw new IOException($"{new Uri(cur).Host} returned {sc}");
                        return cur;
                    }
                }
            }
            throw new IOException("too many redirects");
        }

        internal static string Md5Hex(string path)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                return Convert.ToHexString(md5.ComputeHash(fs));
        }

        // One lock per install folder name (Mods/<barcode>), shared by the game-menu path and the Fusion path so the two never
        // move/replace the same folder at the same time. One small object per distinct pallet installed this session.
        // Known, intentional leak: entries are never removed. It is ~100 bytes per distinct pallet (1000 mods ~ 100 KB) and ends
        // with the process. Removing an entry on release is unsafe: a waiter can still hold the old semaphore while a newcomer
        // creates a fresh one, and then two installers replace the same folder at once (the very race this lock prevents).
        // Fixing it properly needs a per-entry refcount taken/dropped under a global lock. Not done because:
        //  - every user (game-menu install, Fusion install, Fusion rollback) would have to switch to an acquire/release handle,
        //    and a single missed release (an early return, an exception path, a callback the game never fires) leaves the
        //    count wrong: either the entry is never freed (the same leak) or it is freed while still in use (the race above);
        //  - the Fusion rollback takes the lock later, from the game's load callback, so the count would have to stay held
        //    across that callback, which may never arrive, stranding the entry anyway;
        //  - it adds locking logic to the code that moves and deletes mod folders, where a bug costs users their installed
        //    mods, to save memory that is too small to ever matter.
        static readonly ConcurrentDictionary<string, SemaphoreSlim> BarcodeLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        internal static SemaphoreSlim LockFor(string folderName) => BarcodeLocks.GetOrAdd(folderName, _ => new SemaphoreSlim(1, 1));

        static void DeleteDownloadFiles(string path)
        {
            for (int i = 0; i < 8; i++)
            {
                try { File.Delete(path); File.Delete(path + ".aria2"); return; }
                catch { Thread.Sleep(250); }   // aria2 may still be closing the file after a cancel
            }
        }

        // Barcode is attacker-controlled (comes from the zip): strict allowlist, no separators, no dot-only names.
        // It also names a folder next to our own (ModsStaging/Downloads, *.old-* backups), so those names are reserved;
        // a trailing dot is dropped by Windows (two barcodes, one folder) and device names are not real folders.
        internal static bool IsSafeBarcode(string b) =>
            !string.IsNullOrEmpty(b) && b.Length <= 200 && b.Trim('.').Length > 0 && !b.EndsWith(".")
            && System.Text.RegularExpressions.Regex.IsMatch(b, @"^[A-Za-z0-9._-]+$")
            && !b.Equals("Downloads", StringComparison.OrdinalIgnoreCase)
            && b.IndexOf(".old-", StringComparison.OrdinalIgnoreCase) < 0
            && !System.Text.RegularExpressions.Regex.IsMatch(b, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Only ever delete a directory that is strictly inside `root`, and never follow a symlink/junction out of it.
        internal static void SafeDeleteDir(string root, string path)
        {
            if (!IsInside(root, path)) throw new InvalidOperationException("refusing to delete outside " + root + ": " + path);
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(path, false); return; } // removes only the link
            Directory.Delete(path, true);
        }

        internal static bool IsInside(string root, string path)
        {
            string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(r, StringComparison.Ordinal);
        }

        // The pallet json sits in the zip (possibly in a sub folder); its root object holds barcode + version.
        static (string barcode, string version, string root) ReadPalletInfo(string zipPath)
        {
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var z = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                ZipArchiveEntry best = null;
                foreach (var e in z.Entries)
                    if (e.FullName.EndsWith(".pallet.json", StringComparison.OrdinalIgnoreCase) && (best == null || e.FullName.Length < best.FullName.Length)) best = e;
                if (best == null) throw new InvalidDataException("no .pallet.json in the download");
                if (best.Length > 4 << 20) throw new InvalidDataException("pallet json too large");
                var raw = new MemoryStream();
                using (var st = best.Open())
                {
                    var buf = new byte[1 << 14]; int r;
                    while ((r = st.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (raw.Length + r > 4 << 20) throw new InvalidDataException("pallet json too large");
                        raw.Write(buf, 0, r);
                    }
                }
                raw.Position = 0;
                var (barcode, version) = ParsePalletJson(raw);
                if (!IsSafeBarcode(barcode)) throw new InvalidDataException("unsafe pallet barcode rejected");
                int slash = best.FullName.LastIndexOf('/');
                return (barcode, version, slash < 0 ? "" : best.FullName.Substring(0, slash + 1));
            }
        }

        // root.ref names the pallet object in "objects"; that object holds barcode + version
        static (string barcode, string version) ParsePalletJson(Stream s)
        {
            using (var doc = System.Text.Json.JsonDocument.Parse(s))
            {
                var objs = doc.RootElement.GetProperty("objects");
                string rootRef = doc.RootElement.GetProperty("root").GetProperty("ref").GetString();
                var o = objs.GetProperty(rootRef);
                string barcode = o.GetProperty("barcode").GetString();
                string version = o.TryGetProperty("version", out var v) ? v.GetString() : null;
                return (barcode, version);
            }
        }

        // Barcode of a pallet json on disk, or null if it is missing, too large or unreadable.
        internal static string ReadPalletBarcode(string jsonPath)
        {
            try
            {
                if (string.IsNullOrEmpty(jsonPath) || !File.Exists(jsonPath) || new FileInfo(jsonPath).Length > 4 << 20) return null;
                using (var fs = File.OpenRead(jsonPath)) return ParsePalletJson(fs).barcode;
            }
            catch { return null; }
        }

        // Each worker has its own FileStream+ZipArchive (ZipArchive is not safe to share between threads).
        // Extract while enforcing the size the central directory declared (a lying header can't write more than it claimed).
        static void ExtractCapped(ZipArchiveEntry e, string dest, long declared)
        {
            using (var src = e.Open())
            using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buf = new byte[1 << 16]; long written = 0; int r;
                while ((r = src.Read(buf, 0, buf.Length)) > 0)
                {
                    written += r;
                    if (written > declared) throw new InvalidDataException("zip entry larger than declared: " + e.FullName);
                    dst.Write(buf, 0, r);
                }
            }
        }

        internal static int ExtractParallel(string zipPath, string stagingDir, string root, int threads)
        {
            var jobs = new List<(int index, string rel, long size)>();
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var z = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                for (int i = 0; i < z.Entries.Count; i++)
                {
                    var e = z.Entries[i];
                    if (e.FullName.EndsWith("/") || string.IsNullOrEmpty(e.Name)) continue;
                    if (!e.FullName.StartsWith(root, StringComparison.Ordinal)) continue;
                    string rel = e.FullName.Substring(root.Length).TrimStart('/', '\\');
                    if (rel.Length == 0) continue;
                    jobs.Add((i, rel, e.Length));
                }
            }
            const int MaxEntries = 20000; const long MaxTotal = 20L << 30; // 20 GiB uncompressed
            if (jobs.Count > MaxEntries) throw new InvalidDataException("zip has too many entries: " + jobs.Count);
            long totalSize = 0; foreach (var j in jobs) totalSize += j.size;
            if (totalSize > MaxTotal) throw new InvalidDataException("zip uncompressed size too large: " + totalSize / 1048576 + " MB");
            string stagingFull = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
            // the game's file system is case-insensitive (Windows); elsewhere compare exactly
            var cmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(stagingFull));
                if (drive.AvailableFreeSpace < totalSize + (512L << 20)) throw new IOException($"not enough free disk space: need {totalSize / 1048576} MB + 512 MB, have {drive.AvailableFreeSpace / 1048576} MB");
            }
            catch (IOException) { throw; }
            catch { /* free space not queryable: skip the check */ }
            var made = new HashSet<string>();
            var seenFiles = new HashSet<string>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var j in jobs)
            {
                string full = Path.GetFullPath(Path.Combine(stagingDir, j.rel));
                if (!full.StartsWith(stagingFull, cmp)) throw new InvalidDataException("unsafe path in zip: " + j.rel);
                if (!seenFiles.Add(full)) throw new InvalidDataException("duplicate path in zip: " + j.rel);
                string d = Path.GetDirectoryName(full);
                if (made.Add(d)) Directory.CreateDirectory(d);
            }
            jobs.Sort((a, b) => b.size.CompareTo(a.size)); // biggest first keeps workers balanced
            V($"unzip: {jobs.Count} files, {jobs.Sum(x => x.size) / 1048576.0:F0} MB total, {made.Count} dirs, root='{root}', {threads} workers; biggest {(jobs.Count > 0 ? jobs[0].rel + " " + (jobs[0].size / 1048576.0).ToString("F0") + " MB" : "-")}");
            int next = -1;
            var workers = new Task[Math.Max(1, threads)];
            for (int w = 0; w < workers.Length; w++)
            {
                workers[w] = Task.Factory.StartNew(() =>
                {
                    int wid = Environment.CurrentManagedThreadId; int n = 0; long bytes = 0; var wsw = Stopwatch.StartNew();
                    try
                    {
                        using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess))
                        using (var z = new ZipArchive(fs, ZipArchiveMode.Read))
                        {
                            int k;
                            while ((k = Interlocked.Increment(ref next)) < jobs.Count)
                            {
                                var j = jobs[k];
                                long t0 = wsw.ElapsedMilliseconds;
                                ExtractCapped(z.Entries[j.index], Path.Combine(stagingDir, j.rel), j.size);
                                n++; bytes += j.size;
                                if (j.size > 4 << 20) V($"unzip worker {wid}: {j.rel} {j.size / 1048576.0:F1} MB in {wsw.ElapsedMilliseconds - t0} ms");
                            }
                        }
                    }
                    catch (Exception we) { V($"unzip worker {wid} FAILED after {n} files: {we}"); throw; }
                    V($"unzip worker {wid} done: {n} files, {bytes / 1048576.0:F0} MB in {wsw.ElapsedMilliseconds} ms");
                }, TaskCreationOptions.LongRunning);
            }
            Task.WaitAll(workers);
            return jobs.Count;
        }
    }
}
