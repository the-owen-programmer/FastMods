// SPDX-License-Identifier: GPL-2.0-or-later
// Replaces BONELAB-Fusion's mod.io download + unzip (LabFusion.Downloading) with aria2 + parallel unzip.
// Fusion source: github.com/Lakatrazz/BONELAB-Fusion  (ModIODownloader.CoDownloadWithToken, ModDownloadManager.CoLoadPalletFromZip)
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using HarmonyLib;
using LabFusion.Downloading;
using LabFusion.Downloading.ModIO;
using LabFusion.Utilities;
using MelonLoader;

namespace FastMods
{
    internal static class FusionPatch
    {
        static Action _endDownload;

        public static void Apply(HarmonyLib.Harmony h)
        {
            var dl = AccessTools.Method(typeof(ModIODownloader), "CoDownloadWithToken");
            var ld = AccessTools.Method(typeof(ModDownloadManager), "CoLoadPalletFromZip");
            var end = AccessTools.Method(typeof(ModIODownloader), "EndDownload");
            Mod.V($"fusion patch targets: CoDownloadWithToken={dl != null} CoLoadPalletFromZip={ld != null} EndDownload={end != null}");
            if (dl == null || ld == null || end == null) throw new InvalidOperationException("Fusion method not found (version changed?)");
            _endDownload = (Action)Delegate.CreateDelegate(typeof(Action), end);
            h.Patch(dl, new HarmonyMethod(typeof(FusionPatch).GetMethod(nameof(DownloadPrefix), AccessTools.all)));
            h.Patch(ld, new HarmonyMethod(typeof(FusionPatch).GetMethod(nameof(LoadPrefix), AccessTools.all)));
        }

        // ---- download ---------------------------------------------------------------------------------
        static bool DownloadPrefix(string token, ModTransaction transaction, ModIOFile modFile, string url, ref IEnumerator __result)
        {
            if (!Mod.Enabled) return true;
            var ctx = new DlCtx();
            __result = Guarded(CoDownload(token, transaction, modFile, url, ctx), "download", () =>
            {
                if (ctx.Ended) return;
                if (ctx.Id > 0) CleanupAsync(ctx.Id, ctx.Zip);
                else if (ctx.Zip != null) { var z = ctx.Zip; Task.Run(() => DeleteZip(z)); }   // finished download, failed afterwards
                Fail(transaction, "unexpected error (see log)");
            });
            return false;
        }

        // Fusion runs one download at a time and only starts the next after EndDownload / the scheduled callback.
        // An exception escaping one of our coroutines would skip that and stall Fusion's queue for the rest of the session,
        // so each coroutine runs inside this wrapper, which reports the failure through the normal path instead.
        sealed class DlCtx { public int Id = -1; public string Zip; public bool Ended; }
        sealed class LoadCtx { public bool Ended; }

        static IEnumerator Guarded(IEnumerator inner, string what, Action onError)
        {
            while (true)
            {
                object cur;
                try
                {
                    if (!inner.MoveNext()) yield break;
                    cur = inner.Current;
                }
                catch (Exception e)
                {
                    Mod.I.LoggerInstance.Error($"[fusion {what}] crashed: {e}");
                    try { onError(); } catch (Exception e2) { Mod.I.LoggerInstance.Error(e2.ToString()); }
                    yield break;
                }
                yield return cur;
            }
        }

        static void Fail(ModTransaction t, string why)
        {
            Mod.I.LoggerInstance.Warning($"[fusion dl] failed: {why}");
            try { t.Callback?.Invoke(DownloadCallbackInfo.FailedCallback); } catch (Exception e) { Mod.I.LoggerInstance.Error(e.ToString()); }
            _endDownload();
        }

        static bool IsModioHost(string h) => Mod.IsModioHost(h);
        static void End(DlCtx ctx, ModTransaction t, string why) { ctx.Ended = true; Fail(t, why); }

        // stop aria2 for real and delete the partial file, off the main thread
        static void CleanupAsync(int id, string zipPath)
        {
            Aria2.Unwatch(id);
            Task.Run(() =>
            {
                try { Aria2.CancelAndWait(id); } catch { }
                DeleteZip(zipPath);
            });
        }
        static void DeleteZip(string zipPath)
        {
            for (int i = 0; i < 8; i++) { try { File.Delete(zipPath); File.Delete(zipPath + ".aria2"); return; } catch { System.Threading.Thread.Sleep(250); } }
        }

        static IEnumerator CoDownload(string token, ModTransaction transaction, ModIOFile modFile, string url, DlCtx ctx)
        {
            var log = Mod.I.LoggerInstance;
            var sw = Stopwatch.StartNew();
            string tag = $"[fusion dl m{modFile.ModID}f{modFile.FileID}]";
            Mod.V($"{tag} start, host={(Uri.TryCreate(url, UriKind.Absolute, out var u0) ? u0.Host : "?")}");
            ModDownloadManager.ValidateDirectories();
            transaction.Report(0f);

            // 1) the mod.io download endpoint answers with a redirect to the CDN: resolve it ourselves so the bearer token never goes to the CDN.
            string cdnUrl = null, md5 = null; long fileSize = -1;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var apiUri) || apiUri.Scheme != Uri.UriSchemeHttps || !IsModioHost(apiUri.Host))
            { End(ctx, transaction, "refusing to send the mod.io token to " + (apiUri != null ? apiUri.Scheme + "://" + apiUri.Host : "an invalid url")); yield break; }
            var resolve = Task.Run(async () =>
            {
                var handler = new HttpClientHandler { AllowAutoRedirect = false };
                // the bearer-token request always validates certificates, regardless of CheckCertificate
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 1 << 20 })
                {
                    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
                    // the modfile object (the same url without /download) carries the md5 and size, used to verify what aria2 fetches
                    string apiPath = apiUri.AbsolutePath;
                    if (apiPath.EndsWith("/download", StringComparison.Ordinal))
                    {
                        var metaUri = new UriBuilder(apiUri) { Path = apiPath.Substring(0, apiPath.Length - "/download".Length) }.Uri;
                        try
                        {
                            using (var mr = await client.GetAsync(metaUri))
                            {
                                if (mr.IsSuccessStatusCode)
                                {
                                    using (var doc = JsonDocument.Parse(await mr.Content.ReadAsStringAsync()))
                                    {
                                        var root = doc.RootElement;
                                        if (root.TryGetProperty("filehash", out var fh) && fh.ValueKind == JsonValueKind.Object
                                            && fh.TryGetProperty("md5", out var m5) && m5.ValueKind == JsonValueKind.String) md5 = m5.GetString();
                                        if (root.TryGetProperty("filesize", out var fsz) && fsz.ValueKind == JsonValueKind.Number && fsz.TryGetInt64(out var n)) fileSize = n;
                                    }
                                }
                                else Mod.V($"{tag} modfile lookup answered {(int)mr.StatusCode}");
                            }
                        }
                        catch (Exception me) { Mod.V($"{tag} modfile lookup failed: {me.Message}"); }
                    }
                    using (var r = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                    {
                        Mod.V($"{tag} api answered {(int)r.StatusCode}, location={(r.Headers.Location != null ? r.Headers.Location.Host : "none")}");
                        if ((int)r.StatusCode >= 300 && (int)r.StatusCode < 400 && r.Headers.Location != null) cdnUrl = new Uri(apiUri, r.Headers.Location).ToString();
                        else if (!r.IsSuccessStatusCode) throw new IOException("mod.io returned " + (int)r.StatusCode);
                    }
                }
                // the CDN may redirect again: follow (without the token) and check every hop, so aria2 gets a vetted final url
                if (cdnUrl != null) cdnUrl = await Mod.ResolveTrustedUrl(cdnUrl, null);
            });
            while (!resolve.IsCompleted) yield return null;
            if (!resolve.IsCompletedSuccessfully) { End(ctx, transaction, "resolving download url: " + resolve.Exception?.GetBaseException().Message); yield break; }
            if (cdnUrl == null) { End(ctx, transaction, "no redirect from mod.io (unexpected)"); yield break; }
            if (!Uri.TryCreate(cdnUrl, UriKind.Absolute, out var cdnUri) || cdnUri.Scheme != Uri.UriSchemeHttps || !IsModioHost(cdnUri.Host))
            { End(ctx, transaction, "refusing download redirect to " + (cdnUri != null ? cdnUri.Scheme + "://" + cdnUri.Host : "invalid url")); yield break; }
            Mod.V($"{tag} resolved in {sw.ElapsedMilliseconds} ms (md5 {(string.IsNullOrWhiteSpace(md5) ? "unknown" : "known")}, size {fileSize})");
            // without certificate checks the md5 from the (always verified) API request is the only thing vouching for the file
            if (string.IsNullOrWhiteSpace(md5) && !Mod.CheckCert)
            { End(ctx, transaction, "mod.io gave no md5 and CheckCertificate is off: refusing an unverifiable download"); yield break; }
            if (fileSize > 0 && transaction.MaxBytes.HasValue && fileSize > transaction.MaxBytes.Value)
            {
                log.Warning($"{tag} skipped: {fileSize} bytes exceeds limit {transaction.MaxBytes}");
                End(ctx, transaction, "file too large"); yield break;
            }

            // 2) aria2
            string zipPath = ModDownloadManager.DownloadPath + $"/m{modFile.ModID}f{modFile.FileID}.zip";
            try { File.Delete(zipPath); File.Delete(zipPath + ".aria2"); } catch { }
            int id;
            try { id = Aria2.Add(cdnUrl, ModDownloadManager.DownloadPath, Path.GetFileName(zipPath), Mod.Connections, Mod.CheckCert); }
            catch (Exception ae0) { End(ctx, transaction, "aria2: " + ae0.Message); yield break; }
            ctx.Id = id; ctx.Zip = zipPath;
            Aria2.Watch(id, zipPath);   // if this coroutine is ever stopped from outside, the watchdog cancels the download
            long stallAt = Environment.TickCount64, stallDone = -1;
            long lastLog = 0; int st = 0; long done = 0, total = 0, speed = 0; int ae = 0;
            while (true)
            {
                st = Aria2.Poll(id, out done, out total, out speed, out ae);
                Aria2.Touch(id);
                // check the received bytes too: a server that sends no length would otherwise never hit the limit
                long seenBytes = Math.Max(total, done);
                if (transaction.MaxBytes.HasValue && seenBytes > transaction.MaxBytes.Value)
                {
                    CleanupAsync(id, zipPath);
                    log.Warning($"{tag} skipped: {seenBytes} bytes exceeds limit {transaction.MaxBytes}");
                    End(ctx, transaction, "file too large"); yield break;
                }
                if (total > 0) transaction.Report((float)done / total);
                if (Environment.TickCount64 - lastLog > 1000) { lastLog = Environment.TickCount64; Mod.V($"{tag} aria2 state={st} {done / 1048576.0:F1}/{total / 1048576.0:F1} MB {speed / 1048576.0:F1} MB/s"); }
                if (st == 2) break;
                if (st == 3 || st == 4 || st == -1) { CleanupAsync(id, zipPath); End(ctx, transaction, $"aria2 state {st} error {ae}"); yield break; }
                if (done != stallDone) { stallDone = done; stallAt = Environment.TickCount64; }
                else if (Environment.TickCount64 - stallAt > Aria2.StallMs) { CleanupAsync(id, zipPath); End(ctx, transaction, $"download stalled for {Aria2.StallMs / 1000} s"); yield break; }
                yield return null;
            }
            Aria2.Unwatch(id);
            Aria2.Forget(id);
            ctx.Id = -1;
            transaction.Report(1f);
            log.Msg($"{tag} downloaded {total / 1048576.0:F0} MB in {sw.Elapsed.TotalSeconds:F1} s");

            if (!string.IsNullOrWhiteSpace(md5))
            {
                var hash = Task.Run(() => Mod.Md5Hex(zipPath));
                while (!hash.IsCompleted) yield return null;
                if (!hash.IsCompletedSuccessfully || !hash.Result.Equals(md5.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    Task.Run(() => DeleteZip(zipPath));
                    End(ctx, transaction, hash.IsCompletedSuccessfully ? $"md5 mismatch: mod.io says {md5}, file is {hash.Result}" : "md5 check failed: " + hash.Exception?.GetBaseException().Message);
                    yield break;
                }
                Mod.V($"{tag} md5 ok");
            }
            else Mod.V($"{tag} mod.io gave no md5: skipping the hash check");

            ModDownloadManager.LoadPalletFromZip(zipPath, modFile, transaction.Temporary, () =>
            {
                try { File.Delete(zipPath); File.Delete(zipPath + ".aria2"); } catch { }
                _endDownload();
            }, transaction.Callback);
            // set only once the hand-off happened: if LoadPalletFromZip throws, Guarded's handler still fails the transaction and ends the download
            ctx.Ended = true;   // from here on LoadPalletFromZip owns the queue hand-off
        }

        // ---- unzip + install ---------------------------------------------------------------------------
        static bool LoadPrefix(string path, ModIOFile modFile, bool temporary, Action scheduledCallback, DownloadCallback downloadCallback, ref IEnumerator __result)
        {
            if (!Mod.Enabled) return true;
            var ctx = new LoadCtx();
            __result = Guarded(CoLoad(path, modFile, temporary, scheduledCallback, downloadCallback, ctx), "unzip", () =>
            {
                if (ctx.Ended) return;
                ctx.Ended = true;
                downloadCallback?.Invoke(DownloadCallbackInfo.FailedCallback);
                scheduledCallback?.Invoke();
            });
            return false;
        }

        static IEnumerator CoLoad(string path, ModIOFile modFile, bool temporary, Action scheduledCallback, DownloadCallback downloadCallback, LoadCtx ctx)
        {
            var log = Mod.I.LoggerInstance;
            var sw = Stopwatch.StartNew();
            string tag = $"[fusion unzip m{modFile.ModID}]";
            // Unity/Fusion path getters are read here, on the main thread; the thread-pool work below only uses these copies
            string exportPath = ModDownloadManager.ExportPath;
            var extractedDirectory = exportPath + "/" + Path.GetFileNameWithoutExtension(path);
            string modsRoot = temporary ? ModDownloadManager.ModsTempPath : ModDownloadManager.ModsPath;

            int files = 0; string failure = null, jsonPath = null, palletPath = null, aside = null, folder = null;
            var work = Task.Run(() =>
            {
                Mod.SafeDeleteDir(exportPath, extractedDirectory);
                Directory.CreateDirectory(extractedDirectory);
                files = Mod.ExtractParallel(path, extractedDirectory, "", Mod.ExtractThreads);
                var tUnzip = sw.ElapsedMilliseconds;
                var extractedPallet = ModDownloadManager.FindPalletJson(extractedDirectory);
                string palletDirectory = string.IsNullOrWhiteSpace(extractedPallet) ? null : Path.GetDirectoryName(extractedPallet);
                if (string.IsNullOrWhiteSpace(palletDirectory)) { failure = $"no pallet json in {extractedDirectory}"; return; }
                // the folder name comes from the zip (i.e. from whoever uploaded the mod): it must be a plain folder name directly in the mods folder
                string name = new DirectoryInfo(palletDirectory).Name;
                if (!IsPlainFolderName(name)) { failure = $"unsafe pallet folder name '{name}' rejected"; return; }
                string target = Path.Combine(modsRoot, name);
                if (!Mod.IsInside(modsRoot, target)) { failure = $"pallet folder '{name}' escapes {modsRoot}"; return; }
                string newBarcode = Mod.ReadPalletBarcode(extractedPallet);
                if (newBarcode == null) { failure = $"unreadable pallet json {extractedPallet}"; return; }
                folder = name; palletPath = target;
                var folderLock = Mod.LockFor(folder);   // shared with the game-menu installer
                folderLock.Wait();
                try
                {
                    if (Directory.Exists(palletPath))
                    {
                        // only an older copy of the SAME pallet may be replaced, never a different mod that happens to use this folder name
                        string oldBarcode = Mod.ReadPalletBarcode(ModDownloadManager.FindPalletJson(palletPath));
                        if (oldBarcode != null && !oldBarcode.Equals(newBarcode, StringComparison.OrdinalIgnoreCase))
                        { failure = $"{palletPath} holds a different pallet ({oldBarcode}, download is {newBarcode}): not replacing it"; palletPath = null; return; }
                        // move the old copy aside; it is only deleted once the game has accepted the new pallet (see the load callback)
                        aside = exportPath + "/" + name + ".old-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        Directory.Move(palletPath, aside);
                    }
                    try { Directory.Move(palletDirectory, palletPath); }
                    catch { if (aside != null && !Directory.Exists(palletPath)) { Directory.Move(aside, palletPath); aside = null; } throw; }
                    Mod.SafeDeleteDir(exportPath, extractedDirectory);
                    jsonPath = ModDownloadManager.FindPalletJson(palletPath);
                    if (string.IsNullOrWhiteSpace(jsonPath)) { failure = $"pallet json missing after install in {palletPath}"; RollBack(modsRoot, palletPath, aside, exportPath, tag); aside = null; }
                }
                finally { folderLock.Release(); }
                Mod.V($"{tag} unzip {tUnzip} ms, replace+move+cleanup {sw.ElapsedMilliseconds - tUnzip} ms (thread pool)");
            });
            while (!work.IsCompleted) yield return null;
            if (!work.IsCompletedSuccessfully || failure != null)
            {
                log.Error($"{tag} failed: {(failure ?? work.Exception?.GetBaseException().ToString())}");
                Task.Run(() => { try { Mod.SafeDeleteDir(exportPath, extractedDirectory); } catch { } });   // leftover unzip
                ctx.Ended = true;
                downloadCallback?.Invoke(DownloadCallbackInfo.FailedCallback);
                scheduledCallback?.Invoke();
                yield break;
            }
            log.Msg($"{tag} unzipped {files} files and installed to {palletPath} in {sw.ElapsedMilliseconds} ms");

            var targets = new Il2CppSLZ.Marrow.Forklift.Model.StringModTargetListingDictionary();
            targets.Add(ModIOManager.GetActivePlatform(), new Il2CppSLZ.Marrow.Forklift.Model.ModIOModTarget { GameId = ModIOSettings.GameID, ModId = modFile.ModID, ModfileId = modFile.FileID.Value });
            var listing = new Il2CppSLZ.Marrow.Forklift.Model.ModListing { Author = null, Barcode = null, Description = null, Repository = null, Targets = targets };

            // decide the fate of the old copy only when the game has answered: keep the new one and drop the old on success,
            // otherwise remove the rejected pallet (so it does not load on the next start) and put the old one back
            string asideCopy = aside, installed = palletPath, lockName = folder; int modId = modFile.ModID;
            DownloadCallback onLoaded = info =>
            {
                bool ok = info.Result == ModResult.SUCCEEDED;
                Mod.V($"{tag} pallet load result: {info.Result}");
                if (ok) Compat.NetworkerCompat.MarkInstalled(modId);
                Task.Run(() =>
                {
                    if (ok) { if (asideCopy != null) { try { Mod.SafeDeleteDir(exportPath, asideCopy); } catch (Exception e) { Mod.V($"{tag} could not delete old copy {asideCopy}: {e.Message}"); } } }
                    else
                    {
                        var lk = Mod.LockFor(lockName);
                        lk.Wait();
                        try { RollBack(modsRoot, installed, asideCopy, exportPath, tag); } finally { lk.Release(); }
                    }
                });
                downloadCallback?.Invoke(info);
            };
            ctx.Ended = true;
            ModForklift.SchedulePalletLoad(new ModForklift.PalletShipment { palletPath = jsonPath, modListing = listing, callback = onLoaded });
            scheduledCallback?.Invoke();
        }

        // A single path component that Windows and Linux both treat as an ordinary folder, and not one of our backup names.
        // (Looser than a barcode on purpose: some uploads use folder names with spaces.)
        static bool IsPlainFolderName(string n) =>
            !string.IsNullOrWhiteSpace(n) && n.Length <= 200 && n != "." && n != ".."
            && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0
            && !n.EndsWith(".") && !n.EndsWith(" ")
            && !System.Text.RegularExpressions.Regex.IsMatch(n, @"[\x00-\x1f]")
            && n.IndexOf(".old-", StringComparison.OrdinalIgnoreCase) < 0
            && !System.Text.RegularExpressions.Regex.IsMatch(n, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Remove a pallet the game did not accept and restore the copy that was installed before it (if any).
        static void RollBack(string modsRoot, string installed, string aside, string exportPath, string tag)
        {
            try
            {
                if (installed != null && Directory.Exists(installed)) Mod.SafeDeleteDir(modsRoot, installed);
                if (aside != null && installed != null && !Directory.Exists(installed)) Directory.Move(aside, installed);
                Mod.V($"{tag} rolled back {installed} (previous copy {(aside == null ? "none" : "restored")})");
            }
            catch (Exception e) { Mod.I.LoggerInstance.Error($"{tag} could not roll back {installed} (previous copy: {aside ?? "none"}): {e.Message}"); }
        }
    }
}
