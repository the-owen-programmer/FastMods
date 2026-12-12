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
using Il2ZipArchive = Il2CppSystem.IO.Compression.ZipArchive;

[assembly: MelonInfo(typeof(FastMods.Mod), "FastMods", "0.1.0", "local")]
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
        internal static int Connections => _connections.Value;
        internal static int ExtractThreads => _extractThreads.Value;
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
                    try { File.AppendAllText(_vlog, batch.ToString()); } catch { }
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
            _connections = cat.CreateEntry("Connections", 8, description: "aria2 connections per download");
            _extractThreads = cat.CreateEntry("ExtractThreads", Math.Min(8, Math.Max(2, Environment.ProcessorCount / 2)), description: "parallel unzip workers per mod");
            _checkCert = cat.CreateEntry("CheckCertificate", true);
            _lobbyAuto = cat.CreateEntry("LobbyAnnounce", true, description: "send/receive the ModioModNetworker-compatible lobby mod announcements");
            _autoAv = cat.CreateEntry("AutoDownloadAvatars", true);
            _autoSp = cat.CreateEntry("AutoDownloadSpawnables", true);
            _autoLv = cat.CreateEntry("AutoDownloadLevels", true);
            _maxMb = cat.CreateEntry("MaxAutoDownloadMb", 500.0, description: "avatars/spawnables");
            _maxLvGb = cat.CreateEntry("MaxLevelAutoDownloadGb", 1.0);
            _tempLobby = cat.CreateEntry("TemporaryLobbyMods", false, description: "delete lobby downloads when the game restarts");
            _mature = cat.CreateEntry("DownloadMatureContent", false);
            _verbose = cat.CreateEntry("Verbose", true, description: "log every step in detail (also to UserData/FastMods/fastmods.log)");
            try { string d0 = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "FastMods"); Directory.CreateDirectory(d0); _vlog = Path.Combine(d0, "fastmods.log"); } catch { }
            StartLogWriter();
            V($"FastMods starting. prefs: enabled={_enabled.Value} connections={_connections.Value} extractThreads={_extractThreads.Value} checkCert={_checkCert.Value}; cores={Environment.ProcessorCount}");

            try
            {
                string dir = Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "FastMods");
                V("loading aria2 native dll into " + dir);
                Aria2.Load(dir);
                V("aria2 dll loaded, starting worker");
                Aria2.Start(Path.Combine(dir, "aria2.log"));
                _aria2Ok = true;
                V("aria2 worker started");
            }
            catch (Exception e) { LoggerInstance.Error("aria2 failed to load; FastMods disabled: " + e); }

            if (!_aria2Ok) return;
            try
            {
                var m = typeof(ModDownloader).GetMethod("DownloadMod", BindingFlags.Public | BindingFlags.Static);
                V("patch target: " + (m == null ? "NOT FOUND" : m + " params=" + string.Join(", ", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name))));
                HarmonyInstance.Patch(m, new HarmonyMethod(typeof(Mod).GetMethod(nameof(DownloadModPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                LoggerInstance.Msg("FastMods ready: ModDownloader.DownloadMod replaced (aria2, " + _connections.Value + " connections, " + _extractThreads.Value + " unzip threads)");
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

        static Task<T> OnMain<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainQ.Enqueue(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
            return tcs.Task;
        }
        static Task OnMain(Action f) => OnMain<bool>(() => { f(); return true; });

        // ---------------------------------------------------------------- the replacement
        static bool DownloadModPrefix(ModListing listing, ModTarget target, Il2CppSystem.IProgress<FileDownloadProgress> progress,
                                      Il2CppSystem.Threading.CancellationToken cancellationToken, ref UniTask<Pallet> __result)
        {
            try
            {
                V($"DownloadMod prefix entered. enabled={_enabled.Value} listing null={listing == null} target={(target == null ? "null" : target.GetIl2CppType().FullName)}");
                if (!_enabled.Value) return true;
                var io = target?.TryCast<ModIOModTarget>();
                if (io == null) { V("not a ModIOModTarget -> game downloader"); return true; } // not a mod.io target: let the game handle it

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
                    return true;
                }

                var tcs = new UniTaskCompletionSource<Pallet>();
                __result = tcs.Task;

                long gameId = io.GameId, modId = io.ModId, fileId = io.ModfileId;
                string title = listing?.Title ?? ("mod " + modId);
                string listingVersion = listing?.Version;
                string stagingRoot = Il2CppSLZ.Marrow.MarrowSDK.InstallStagingPath;
                string modsPath = Il2CppSLZ.Marrow.MarrowSDK.RuntimeModsPath;
                I.LoggerInstance.Msg($"[{title}] taking over download (game {gameId}, mod {modId}, file {fileId})");
                V($"staging root={stagingRoot} modsPath={modsPath} listingVersion={listingVersion} progress null={progress == null} ct.CanBeCanceled={cancellationToken.CanBeCanceled}");

                Task.Run(async () =>
                {
                    try
                    {
                        var pallet = await Run(listing, listingVersion, title, gameId, modId, fileId, stagingRoot, modsPath, api, progress, cancellationToken);
                        await OnMain(() => tcs.TrySetResult(pallet));
                    }
                    catch (Exception e)
                    {
                        I.LoggerInstance.Error($"[{title}] failed: {e}");
                        await OnMain(() => e is OperationCanceledException
                            ? tcs.TrySetCanceled(cancellationToken)
                            : tcs.TrySetException(new Il2CppSystem.Exception(e.Message)));
                    }
                });
                return false;
            }
            catch (Exception e)
            {
                I.LoggerInstance.Error("prefix failed, falling back to the game's downloader: " + e);
                return true;
            }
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
            var apiTask = await OnMain(() => api.GetModfile(gameId, modId, fileId, 5, null, default));
            V($"[{title}] GetModfile returned a task, waiting for completion");
            int polls = 0;
            while (!await OnMain(() => apiTask.IsCompleted)) { polls++; await Task.Delay(15); }
            V($"[{title}] GetModfile completed after {polls} polls");
            string url = null;
            await OnMain(() =>
            {
                var r = apiTask.Result;
                if (r.isError) throw new InvalidOperationException("GetModfile failed: " + r.Error);
                url = r.Value.Download.BinaryUrl;
                V($"[{title}] modfile: filename={r.Value.Filename} size={r.Value.Filesize} url host={(Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "?")} urlLen={url?.Length}");
            });
            if (string.IsNullOrEmpty(url)) throw new InvalidOperationException("no download url");
            log.Msg(T("got download url"));

            // 2) download with aria2 into the same place/name scheme as the game
            string dlDir = Path.Combine(stagingRoot, "Downloads");
            Directory.CreateDirectory(dlDir);
            string dlName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid()}.mrwdl";
            string dlPath = Path.Combine(dlDir, dlName);
            V($"[{title}] step 2: aria2 download -> {dlPath} ({_connections.Value} connections)");
            int id = Aria2.Add(url, dlDir, dlName, _connections.Value, _checkCert.Value);
            V($"[{title}] aria2 id={id}");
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
                    if (Environment.TickCount64 - lastReport > 100 && done != lastDone)
                    {
                        lastReport = Environment.TickCount64; lastDone = done;
                        long d = done, tt = tot;
                        MainQ.Enqueue(() => { try { progress?.Report(new FileDownloadProgress(d, new Il2CppSystem.Nullable<long>(tt))); } catch { } });
                    }
                    if (await OnMain(() => ct.IsCancellationRequested)) { Aria2.Cancel(id); throw new OperationCanceledException(); }
                    await Task.Delay(40);
                }
                Aria2.Poll(id, out long fd, out long ft, out _, out _);
                MainQ.Enqueue(() => { try { progress?.Report(new FileDownloadProgress(ft, new Il2CppSystem.Nullable<long>(ft))); } catch { } });
                double secs = Math.Max(0.001, lap.Elapsed.TotalSeconds);
                log.Msg(T($"downloaded {ft / 1048576.0:F0} MB at {ft / 1048576.0 / secs:F0} MB/s"));
            }
            finally { Aria2.Forget(id); }

            string staging = null, dest = null, barcode = null;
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
                staging = Path.Combine(stagingRoot, barcode);
                dest = Path.Combine(modsPath, barcode);
                V($"[{title}] step 4: unzip -> {staging} (dest {dest}, staging existed={Directory.Exists(staging)}, dest existed={Directory.Exists(dest)})");
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                int files = await Task.Run(() => ExtractParallel(dlPath, staging, root ?? "", _extractThreads.Value));
                log.Msg(T($"unzipped {files} files on {_extractThreads.Value} threads"));

                // 5) move into Mods/
                V($"[{title}] step 5: move {staging} -> {dest}");
                await Task.Run(() =>
                {
                    if (Directory.Exists(dest)) { V($"[{title}] deleting existing {dest}"); Directory.Delete(dest, true); }
                    Directory.Move(staging, dest);
                });
                string palletJson = Path.Combine(dest, barcode + ".pallet.json");
                if (!File.Exists(palletJson)) throw new InvalidOperationException("pallet json missing after install: " + palletJson);
                log.Msg(T("moved into Mods/"));

                // 6) let the game register the pallet
                V($"[{title}] step 6: AssetWarehouse.LoadPalletFromFolderAsync({palletJson}); AssetWarehouse.Instance null={await OnMain(() => AssetWarehouse.Instance == null)}");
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
                log.Msg($"[{title}] DONE in {total.Elapsed.TotalSeconds:F1} s");
                return pallet;
            }
            catch (Exception ex)
            {
                V($"[{title}] FAILED in step: {ex.GetType().Name}: {ex.Message}; cleaning staging {staging}");
                try { if (staging != null && Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                throw;
            }
            finally
            {
                V($"[{title}] cleanup: deleting {dlPath} and .aria2");
                try { File.Delete(dlPath); } catch { }
                try { File.Delete(dlPath + ".aria2"); } catch { }
            }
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
                using (var st = best.Open())
                using (var doc = System.Text.Json.JsonDocument.Parse(st))
                {
                    var objs = doc.RootElement.GetProperty("objects");
                    string rootRef = doc.RootElement.GetProperty("root").GetProperty("ref").GetString();
                    var o = objs.GetProperty(rootRef);
                    string barcode = o.GetProperty("barcode").GetString();
                    string version = o.TryGetProperty("version", out var v) ? v.GetString() : null;
                    int slash = best.FullName.LastIndexOf('/');
                    return (barcode, version, slash < 0 ? "" : best.FullName.Substring(0, slash + 1));
                }
            }
        }

        // Each worker has its own FileStream+ZipArchive (ZipArchive is not safe to share between threads).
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
            string stagingFull = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
            var made = new HashSet<string>();
            foreach (var j in jobs)
            {
                string full = Path.GetFullPath(Path.Combine(stagingDir, j.rel));
                if (!full.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("unsafe path in zip: " + j.rel);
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
                                z.Entries[j.index].ExtractToFile(Path.Combine(stagingDir, j.rel), true);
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
