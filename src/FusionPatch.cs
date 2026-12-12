// SPDX-License-Identifier: GPL-2.0-or-later
// Replaces BONELAB-Fusion's mod.io download + unzip (LabFusion.Downloading) with aria2 + parallel unzip.
// Fusion source: github.com/Lakatrazz/BONELAB-Fusion  (ModIODownloader.CoDownloadWithToken, ModDownloadManager.CoLoadPalletFromZip)
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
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
            __result = CoDownload(token, transaction, modFile, url);
            return false;
        }

        static void Fail(ModTransaction t, string why)
        {
            Mod.I.LoggerInstance.Warning($"[fusion dl] failed: {why}");
            try { t.Callback?.Invoke(DownloadCallbackInfo.FailedCallback); } catch (Exception e) { Mod.I.LoggerInstance.Error(e.ToString()); }
            _endDownload();
        }

        static IEnumerator CoDownload(string token, ModTransaction transaction, ModIOFile modFile, string url)
        {
            var log = Mod.I.LoggerInstance;
            var sw = Stopwatch.StartNew();
            string tag = $"[fusion dl m{modFile.ModID}f{modFile.FileID}]";
            Mod.V($"{tag} start, url={url}");
            ModDownloadManager.ValidateDirectories();
            transaction.Report(0f);

            // 1) the mod.io download endpoint answers with a redirect to the CDN: resolve it ourselves so the bearer token never goes to the CDN.
            string cdnUrl = null; Exception err = null;
            var resolve = Task.Run(async () =>
            {
                var handler = new HttpClientHandler { AllowAutoRedirect = false };
                if (!Mod.CheckCert) handler.ServerCertificateCustomValidationCallback = (a, b, c, d) => true;
                using (var client = new HttpClient(handler))
                {
                    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
                    using (var r = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                    {
                        Mod.V($"{tag} api answered {(int)r.StatusCode}, location={(r.Headers.Location != null ? r.Headers.Location.Host : "none")}");
                        if ((int)r.StatusCode >= 300 && (int)r.StatusCode < 400 && r.Headers.Location != null) cdnUrl = r.Headers.Location.ToString();
                        else if (!r.IsSuccessStatusCode) throw new IOException("mod.io returned " + (int)r.StatusCode);
                    }
                }
            });
            while (!resolve.IsCompleted) yield return null;
            if (!resolve.IsCompletedSuccessfully) { Fail(transaction, "resolving download url: " + resolve.Exception?.GetBaseException().Message); yield break; }
            if (cdnUrl == null) { Fail(transaction, "no redirect from mod.io (unexpected)"); yield break; }
            Mod.V($"{tag} resolved in {sw.ElapsedMilliseconds} ms");

            // 2) aria2
            string zipPath = ModDownloadManager.DownloadPath + $"/m{modFile.ModID}f{modFile.FileID}.zip";
            try { File.Delete(zipPath); File.Delete(zipPath + ".aria2"); } catch { }
            int id = Aria2.Add(cdnUrl, ModDownloadManager.DownloadPath, Path.GetFileName(zipPath), Mod.Connections, Mod.CheckCert);
            long lastLog = 0; int st = 0; long done = 0, total = 0, speed = 0; int ae = 0;
            while (true)
            {
                st = Aria2.Poll(id, out done, out total, out speed, out ae);
                if (total > 0 && transaction.MaxBytes.HasValue && total > transaction.MaxBytes.Value)
                {
                    Aria2.Cancel(id); Aria2.Forget(id);
                    log.Warning($"{tag} skipped: {total} bytes exceeds limit {transaction.MaxBytes}");
                    Fail(transaction, "file too large"); yield break;
                }
                if (total > 0) transaction.Report((float)done / total);
                if (Environment.TickCount64 - lastLog > 1000) { lastLog = Environment.TickCount64; Mod.V($"{tag} aria2 state={st} {done / 1048576.0:F1}/{total / 1048576.0:F1} MB {speed / 1048576.0:F1} MB/s"); }
                if (st == 2) break;
                if (st == 3 || st == 4 || st == -1) { Aria2.Forget(id); Fail(transaction, $"aria2 state {st} error {ae}"); yield break; }
                yield return null;
            }
            Aria2.Forget(id);
            transaction.Report(1f);
            log.Msg($"{tag} downloaded {total / 1048576.0:F0} MB in {sw.Elapsed.TotalSeconds:F1} s");

            ModDownloadManager.LoadPalletFromZip(zipPath, modFile, transaction.Temporary, () =>
            {
                try { File.Delete(zipPath); File.Delete(zipPath + ".aria2"); } catch { }
                _endDownload();
            }, transaction.Callback);
        }

        // ---- unzip + install ---------------------------------------------------------------------------
        static bool LoadPrefix(string path, ModIOFile modFile, bool temporary, Action scheduledCallback, DownloadCallback downloadCallback, ref IEnumerator __result)
        {
            if (!Mod.Enabled) return true;
            __result = CoLoad(path, modFile, temporary, scheduledCallback, downloadCallback);
            return false;
        }

        static IEnumerator CoLoad(string path, ModIOFile modFile, bool temporary, Action scheduledCallback, DownloadCallback downloadCallback)
        {
            var log = Mod.I.LoggerInstance;
            var sw = Stopwatch.StartNew();
            string tag = $"[fusion unzip m{modFile.ModID}]";
            var extractedDirectory = ModDownloadManager.ExportPath + "/" + Path.GetFileNameWithoutExtension(path);

            // all disk work (unzip, find pallet, replace old copy, move, cleanup) runs on the thread pool; Unity path getters are read here, on the main thread
            string modsRoot = temporary ? ModDownloadManager.ModsTempPath : ModDownloadManager.ModsPath;
            int files = 0; string failure = null, jsonPath = null, palletPath = null;
            var work = Task.Run(() =>
            {
                if (Directory.Exists(extractedDirectory)) Directory.Delete(extractedDirectory, true);
                Directory.CreateDirectory(extractedDirectory);
                files = Mod.ExtractParallel(path, extractedDirectory, "", Mod.ExtractThreads);
                var tUnzip = sw.ElapsedMilliseconds;
                var extractedPallet = ModDownloadManager.FindPalletJson(extractedDirectory);
                string palletDirectory = string.IsNullOrWhiteSpace(extractedPallet) ? null : Path.GetDirectoryName(extractedPallet);
                if (string.IsNullOrWhiteSpace(palletDirectory)) { failure = $"no pallet json in {extractedDirectory}"; return; }
                palletPath = modsRoot + "/" + new DirectoryInfo(palletDirectory).Name;
                if (Directory.Exists(palletPath)) Directory.Delete(palletPath, true);
                Directory.Move(palletDirectory, palletPath);
                Directory.Delete(extractedDirectory, true);
                jsonPath = ModDownloadManager.FindPalletJson(palletPath);
                Mod.V($"{tag} unzip {tUnzip} ms, replace+move+cleanup {sw.ElapsedMilliseconds - tUnzip} ms (thread pool)");
            });
            while (!work.IsCompleted) yield return null;
            if (!work.IsCompletedSuccessfully || failure != null)
            {
                log.Error($"{tag} failed: {(failure ?? work.Exception?.GetBaseException().ToString())}");
                downloadCallback?.Invoke(DownloadCallbackInfo.FailedCallback);
                scheduledCallback?.Invoke();
                yield break;
            }
            log.Msg($"{tag} unzipped {files} files and installed to {palletPath} in {sw.ElapsedMilliseconds} ms");

            var targets = new Il2CppSLZ.Marrow.Forklift.Model.StringModTargetListingDictionary();
            targets.Add(ModIOManager.GetActivePlatform(), new Il2CppSLZ.Marrow.Forklift.Model.ModIOModTarget { GameId = ModIOSettings.GameID, ModId = modFile.ModID, ModfileId = modFile.FileID.Value });
            var listing = new Il2CppSLZ.Marrow.Forklift.Model.ModListing { Author = null, Barcode = null, Description = null, Repository = null, Targets = targets };
            Compat.NetworkerCompat.MarkInstalled(modFile.ModID);
            ModForklift.SchedulePalletLoad(new ModForklift.PalletShipment { palletPath = jsonPath, modListing = listing, callback = downloadCallback });
            scheduledCallback?.Invoke();
        }
    }
}
