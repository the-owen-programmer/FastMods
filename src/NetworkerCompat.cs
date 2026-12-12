// SPDX-License-Identifier: GPL-2.0-or-later
// Wire-compatible re-implementation of ModioModNetworker's lobby message (github.com/notnotnotswipez/ModioModNetworker).
// Fusion tags a module message with hash(assemblyName) + hash(type FullName); we register our own handler and then re-tag it
// as "ModioModNetworker" / "ModioModNetworker.ModlistMessage" so clients running the real networker interoperate with us.
// Receiving: queue the announced mod on Fusion's own downloader (which FusionPatch speeds up). Sending: announce our avatar / spawned items / level.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarmonyLib;
using LabFusion.Data;
using LabFusion.Downloading.ModIO;
using LabFusion.Extensions;
using LabFusion.Math;
using LabFusion.Network;
using LabFusion.Network.Serialization;
using LabFusion.Player;
using LabFusion.SDK.Modules;
using LabFusion.Senders;
using LabFusion.Marrow;
using Il2CppSLZ.Marrow.Pool;
using Il2CppSLZ.Marrow.Warehouse;
using MelonLoader;

namespace FastMods.Compat
{
    public class FastModsModule : LabFusion.SDK.Modules.Module
    {
        public override string Name => "FastModsModule";
        public override string Author => "local";
        public override ConsoleColor Color => ConsoleColor.Green;
        protected override void OnModuleRegistered()
        {
            ModuleMessageManager.RegisterHandler<ModlistMessage>();
            NetworkerCompat.Retag();
        }
        protected override void OnModuleUnregistered() { }
    }

    // ---- wire format: must stay byte-identical with ModioModNetworker.SerializedModInfo / ModlistData ----
    public class SerializedModInfo : INetSerializable
    {
        public bool valid, mature;
        public float fileSize;
        public string numericalId = "", versionNumber = "", windowsDownloadLink = "", androidDownloadLink = "", modId = "", thumbnailUrl = "", summary = "", modName = "";
        public List<string> tags = new List<string>();

        public void Serialize(INetSerializer serializer)
        {
            serializer.SerializeValue(ref valid);
            serializer.SerializeValue(ref mature);
            serializer.SerializeValue(ref fileSize);
            serializer.SerializeValue(ref numericalId);
            if (serializer.IsReader)
            {
                string received = "";
                serializer.SerializeValue(ref received);
                var split = received.Split(StringExtensions.UniqueSeparator);
                tags = new List<string>();
                if (split.Length < 8 || !int.TryParse(split[7], out int n) || n < 0 || n > split.Length - 8) { valid = false; return; } // malformed remote data: mark invalid, don't throw
                versionNumber = split[0]; windowsDownloadLink = split[1]; androidDownloadLink = split[2]; modId = split[3];
                thumbnailUrl = split[4]; summary = split[5]; modName = split[6];
                for (int i = 0; i < n; i++) tags.Add(split[8 + i]);
            }
            else
            {
                string Clean(string x) => (x ?? "").Replace(StringExtensions.UniqueSeparator.ToString(), " ");
                versionNumber = Clean(versionNumber); windowsDownloadLink = Clean(windowsDownloadLink); androidDownloadLink = Clean(androidDownloadLink);
                modId = Clean(modId); thumbnailUrl = Clean(thumbnailUrl); modName = Clean(modName);
                summary = Clean(summary); if (summary.Length > 500) summary = summary.Substring(0, 500);
                tags = tags.Select(Clean).ToList();
                string built = versionNumber + StringExtensions.UniqueSeparator + windowsDownloadLink + StringExtensions.UniqueSeparator + androidDownloadLink + StringExtensions.UniqueSeparator
                    + modId + StringExtensions.UniqueSeparator + thumbnailUrl + StringExtensions.UniqueSeparator + summary + StringExtensions.UniqueSeparator + modName + StringExtensions.UniqueSeparator + tags.Count;
                foreach (var t in tags) built += StringExtensions.UniqueSeparator + t;
                serializer.SerializeValue(ref built);
            }
        }
    }

    public class ModlistData : INetSerializable
    {
        public enum ModType { LIST = 1, AVATAR = 2, SPAWNABLE = 3, LEVEL = 4 }
        public PlayerID playerId;
        public bool isFinal = false;
        public ModType modType = ModType.LIST;
        public SerializedModInfo info = new SerializedModInfo();

        public void Dispose() { GC.SuppressFinalize(this); }
        public void Serialize(INetSerializer serializer)
        {
            serializer.SerializeValue(ref isFinal);
            serializer.SerializeValue(ref modType);
            serializer.SerializeValue(ref playerId);
            serializer.SerializeValue(ref info);
        }
    }

    public class ModlistMessage : ModuleMessageHandler
    {
        protected override void OnHandleMessage(ReceivedMessage message)
        {
            try
            {
                var data = message.ReadData<ModlistData>();
                if (data == null) return;
                if (NetworkInfo.IsHost && message.IsServerHandled)
                {
                    if (data.modType == ModlistData.ModType.LIST) return;
                    if (!NetworkerCompat.PassesRelayFilter(data)) return; // host doesn't relay what it wouldn't accept itself
                    // the payload's playerId is whatever the sender wrote: exclude and rate-limit by the real sender instead
                    var sender = message.Sender.HasValue ? PlayerIDManager.GetPlayerID(message.Sender.Value) : null;
                    if (!NetworkerCompat.AllowRelay(message.Sender)) return;
                    using (var relay = NetMessage.ModuleCreate<ModlistMessage>(message.Bytes, CommonMessageRoutes.ReliableToClients))
                    {
                        if (sender != null) MessageSender.BroadcastMessageExcept(sender, NetworkChannel.Reliable, relay);
                        else MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, relay);
                    }
                }
                if (data.modType == ModlistData.ModType.LIST) return; // the networker's full subscription list: not needed
                NetworkerCompat.OnAnnounced(data);
            }
            catch (Exception e) { Mod.I.LoggerInstance.Error("ModlistMessage: " + e); }
        }
    }

    internal static class NetworkerCompat
    {
        // ---- limits: a lobby member must not be able to make everyone download without end ----
        // per lobby session: at most Mod.MaxLobbyDownloads queued downloads; on top of that a token bucket (burst 10, then one
        // per 15 s) on new mod lookups, and on the host a per-sender bucket (burst 20, then one per 3 s) on relayed announcements
        static int _queuedThisSession;
        sealed class Bucket { public double Tokens; public long At; }
        static readonly Bucket LookupBucket = new Bucket { Tokens = 10, At = Environment.TickCount64 };
        static readonly Dictionary<int, Bucket> RelayBuckets = new Dictionary<int, Bucket>();
        static bool Take(Bucket b, double burst, double perSecond)
        {
            long now = Environment.TickCount64;
            b.Tokens = Math.Min(burst, b.Tokens + (now - b.At) / 1000.0 * perSecond); b.At = now;
            if (b.Tokens < 1) return false;
            b.Tokens -= 1; return true;
        }
        public static bool AllowRelay(byte? sender)
        {
            lock (SeenLock)
            {
                int key = sender ?? -1;
                if (!RelayBuckets.TryGetValue(key, out var b)) RelayBuckets[key] = b = new Bucket { Tokens = 20, At = Environment.TickCount64 };
                if (Take(b, 20, 1 / 3.0)) return true;
            }
            Mod.V($"compat: relay from sender {sender} rate-limited");
            return false;
        }

        static readonly Regex LinkRx = new Regex(@"/mods/(\d+)/files/(\d+)/download", RegexOptions.Compiled);
        static readonly HashSet<int> Seen = new HashSet<int>(); // mod ids already handled this lobby session
        static readonly object SeenLock = new object(), SentLock = new object();
        // Unity path getters are main-thread only: resolved once in Apply(), which runs on the main thread
        static string ModsDir, ModsTempDir;

        public static void Retag()
        {
            const string asm = "ModioModNetworker", type = "ModioModNetworker.ModlistMessage";
            long tag = BitMath.MakeLong(asm.GetDeterministicHashCode(), type.GetDeterministicHashCode());
            var h = ModuleMessageManager.GetHandlerByType(typeof(ModlistMessage));
            var tagLookup = ModuleMessageManager.TagToHandlerLookup;
            if (tagLookup.ContainsKey(tag)) throw new InvalidOperationException("ModioModNetworker is loaded too: remove it or disable one of them");
            if (h.Tag.HasValue) tagLookup.Remove(h.Tag.Value);
            typeof(ModuleMessageHandler).GetField("_tag", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(h, (long?)tag);
            tagLookup[tag] = h;
            Mod.V($"compat: handler re-tagged as {asm}/{type} = {tag}");
        }

        // ---------------- receiving ----------------
        // Host-side sanity filter applied before rebroadcasting: known type, valid, parsable mod.io link, size within cap, mature rules.
        public static bool PassesRelayFilter(ModlistData d)
        {
            var i = d.info;
            if (i == null || !i.valid) return false;
            if (d.modType != ModlistData.ModType.AVATAR && d.modType != ModlistData.ModType.SPAWNABLE && d.modType != ModlistData.ModType.LEVEL) return false;
            if (i.mature && !Mod.AllowMature) return false;
            if (!LinkRx.IsMatch(i.windowsDownloadLink ?? "")) return false;
            double cap = d.modType == ModlistData.ModType.LEVEL ? Mod.MaxLevelGb * 1000 : Mod.MaxMb;
            return SizeOk(i.fileSize, cap);
        }

        // NaN, infinity and negative sizes are sender-controlled garbage; 0 means "unknown" (we send 0 ourselves) and is bounded by MaxBytes at download time
        static bool SizeOk(float kb, double capMb) => !float.IsNaN(kb) && !float.IsInfinity(kb) && kb >= 0 && kb / 1000.0 <= capMb;

        public static void OnAnnounced(ModlistData d)
        {
            var i = d.info;
            if (!TryParseIds(i.windowsDownloadLink, out int modId0, out _)) { Mod.V("compat: no parsable link, ignored"); return; }
            lock (SeenLock) { if (Seen.Contains(modId0)) return; }   // already handled this session
            Mod.V($"compat: announced {d.modType} from player {d.playerId?.SmallID}: '{i.modName}' valid={i.valid} mature={i.mature} size={i.fileSize}KB link={i.windowsDownloadLink}");
            if (!Mod.LobbyAuto) return;
            if (!i.valid) return;
            if (i.mature && !Mod.AllowMature) return;
            if (!TryParseIds(i.windowsDownloadLink, out int modId, out int fileId)) return;
            bool want = d.modType == ModlistData.ModType.AVATAR ? Mod.AutoAvatars : d.modType == ModlistData.ModType.SPAWNABLE ? Mod.AutoSpawnables : Mod.AutoLevels;
            if (!want) return;
            double cap = d.modType == ModlistData.ModType.LEVEL ? Mod.MaxLevelGb * 1000 : Mod.MaxMb;
            if (!SizeOk(i.fileSize, cap)) { Mod.V($"compat: {i.modName} size {i.fileSize} KB rejected (cap {cap:F0} MB)"); return; }
            var inst = IsInstalled(modId);
            if (inst == null) { Mod.V("compat: installed-mod cache not ready, will retry on the next announcement"); return; }
            if (inst.Value) { lock (SeenLock) Seen.Add(modId); Mod.V($"compat: mod {modId} already installed"); return; }
            lock (SeenLock)
            {
                if (Seen.Contains(modId)) return;
                if (_queuedThisSession >= Mod.MaxLobbyDownloads) { Mod.V($"compat: lobby download budget ({Mod.MaxLobbyDownloads}) used up, ignoring mod {modId}"); return; }
                if (!Take(LookupBucket, 10, 1 / 15.0)) { Mod.V($"compat: too many new lobby mods at once, mod {modId} deferred to a later announcement"); return; }
                Seen.Add(modId);
            }
            // the announcement's "mature" flag is the sender's word: ask mod.io before downloading
            ModIOManager.GetMod(modId, info =>
            {
                try
                {
                    if (info.Result != LabFusion.Downloading.ModResult.SUCCEEDED)
                    { Mod.V($"compat: mod.io lookup for mod {modId} failed ({info.Result})"); lock (SeenLock) Seen.Remove(modId); return; }
                    if (info.Data.Mature && !Mod.AllowMature) { Mod.I.LoggerInstance.Msg($"[lobby] skipped mod {modId}: mod.io marks it mature (DownloadMatureContent is off)"); return; }
                    lock (SeenLock)
                    {
                        if (_queuedThisSession >= Mod.MaxLobbyDownloads) { Seen.Remove(modId); return; }
                        _queuedThisSession++;
                    }
                    Enqueue(i.modName, modId, fileId, d.modType, cap);
                }
                catch (Exception e) { Mod.I.LoggerInstance.Error("compat: mod lookup callback: " + e); }
            });
        }

        static void Enqueue(string modName, int modId, int fileId, ModlistData.ModType type, double cap)
        {
            Mod.I.LoggerInstance.Msg($"[lobby] downloading '{modName}' (mod {modId}, {type})");
            ModIODownloader.EnqueueDownload(new ModTransaction
            {
                ModFile = new ModIOFile(modId, fileId),
                Temporary = Mod.TempLobbyMods,
                MaxBytes = (long)(cap * 1_000_000),
                Callback = cb =>
                {
                    Mod.I.LoggerInstance.Msg($"[lobby] '{modName}': {cb.Result}");
                    // a failed download may be retried when the mod is announced again (it still counts against the session budget)
                    if (cb.Result == LabFusion.Downloading.ModResult.FAILED) lock (SeenLock) Seen.Remove(modId);
                }
            });
        }

        // int.Parse on an attacker-supplied digit string overflows: use TryParse
        static bool TryParseIds(string link, out int modId, out int fileId)
        {
            modId = fileId = 0;
            var m = LinkRx.Match(link ?? "");
            return m.Success && int.TryParse(m.Groups[1].Value, out modId) && int.TryParse(m.Groups[2].Value, out fileId) && modId > 0 && fileId > 0;
        }
        public static void ResetSession()
        {
            lock (SeenLock) { Seen.Clear(); _queuedThisSession = 0; RelayBuckets.Clear(); LookupBucket.Tokens = 10; LookupBucket.At = Environment.TickCount64; }
            lock (SentLock) LastSent.Clear();
        }

        // mod ids of everything installed, from the game's <barcode>.manifest files. Scanned on the thread pool, never on the main thread.
        static volatile HashSet<int> _installed;
        static long _scannedAt; static int _scanning;
        static readonly object InstLock = new object();
        // installs recorded by MarkInstalled, with the time; a scan that started later already sees them on disk
        static readonly Dictionary<int, long> Marks = new Dictionary<int, long>();

        static HashSet<int> Scan()
        {
            var set = new HashSet<int>();
            foreach (var dir in new[] { ModsDir, ModsTempDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "*.manifest"))
                {
                    var t = ReadManifest(f);
                    if (t.HasValue) set.Add(t.Value.modId);
                }
            }
            return set;
        }

        public static void RefreshInstalled()
        {
            if (System.Threading.Interlocked.Exchange(ref _scanning, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    long started = Environment.TickCount64;
                    var set = Scan();
                    lock (InstLock)
                    {
                        // the scan replaces the old set (so deleted mods are forgotten); only installs that landed during the scan are kept on top
                        foreach (var kv in Marks.ToList()) { if (kv.Value >= started) set.Add(kv.Key); else Marks.Remove(kv.Key); }
                        _installed = set;
                    }
                    _scannedAt = Environment.TickCount64; Mod.V($"compat: installed-mod cache refreshed: {set.Count} mod.io mods");
                }
                catch (Exception e) { Mod.V("compat: scan failed: " + e.Message); }
                finally { _scanning = 0; }
            });
        }

        public static void MarkInstalled(int modId)
        {
            lock (InstLock)
            {
                Marks[modId] = Environment.TickCount64;
                var copy = _installed == null ? new HashSet<int>() : new HashSet<int>(_installed);   // copy: readers use the set without the lock
                copy.Add(modId); _installed = copy;
            }
        }

        // null = cache not ready yet
        static bool? IsInstalled(int modId)
        {
            if (Environment.TickCount64 - _scannedAt > 60000) RefreshInstalled();
            var set = _installed;
            return set == null ? (bool?)null : set.Contains(modId);
        }

        struct Listing { public int modId, fileId; public string version, title, desc, thumb; }
        // one entry per manifest path (re-read when its write time changes), so the cache stays as big as the Mods folder
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long ticks, Listing? listing)> ManifestCache
            = new System.Collections.Concurrent.ConcurrentDictionary<string, (long, Listing?)>();
        static Listing? ReadManifest(string path)
        {
            long ticks = File.GetLastWriteTimeUtc(path).Ticks;
            if (ManifestCache.TryGetValue(path, out var c) && c.ticks == ticks) return c.listing;
            var l = ReadManifestRaw(path);
            ManifestCache[path] = (ticks, l);
            return l;
        }
        static Listing? ReadManifestRaw(string path)
        {
            try
            {
                using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
                {
                    var objs = doc.RootElement.GetProperty("objects");
                    foreach (var o in objs.EnumerateObject())
                    {
                        if (!o.Value.TryGetProperty("targets", out var targets)) continue;
                        if (!targets.TryGetProperty("pc", out var pc)) continue;
                        string refId = pc.GetProperty("ref").GetRawText().Trim('"');
                        var target = objs.GetProperty(refId);
                        return new Listing
                        {
                            modId = target.GetProperty("modId").GetInt32(), fileId = target.GetProperty("modfileId").GetInt32(),
                            version = o.Value.TryGetProperty("version", out var v) ? v.GetString() : "0.0.0",
                            title = o.Value.TryGetProperty("title", out var t) ? t.GetString() : "",
                            desc = o.Value.TryGetProperty("description", out var de) ? de.GetString() : "",
                            thumb = o.Value.TryGetProperty("thumbnailUrl", out var th) ? th.GetString() : ""
                        };
                    }
                }
            }
            catch { }
            return null;
        }

        // ---------------- sending ----------------
        static ModlistData Build(string palletBarcode, ModlistData.ModType type)
        {
            if (string.IsNullOrEmpty(palletBarcode)) return null;
            string file = Path.Combine(ModsDir, palletBarcode + ".manifest");
            if (!File.Exists(file)) file = Path.Combine(ModsTempDir, palletBarcode + ".manifest");
            if (!File.Exists(file)) return null;   // not a mod.io install (base game content)
            var l = ReadManifest(file);
            if (!l.HasValue) return null;
            var d = new ModlistData { modType = type };   // playerId is filled in on the main thread, right before sending
            d.info = new SerializedModInfo
            {
                valid = true, mature = false, fileSize = 0, numericalId = l.Value.modId.ToString(),
                versionNumber = l.Value.version ?? "0.0.0",
                windowsDownloadLink = $"https://g-3809.modapi.io/v1/games/3809/mods/{l.Value.modId}/files/{l.Value.fileId}/download",
                androidDownloadLink = $"https://g-3809.modapi.io/v1/games/3809/mods/{l.Value.modId}/files/{l.Value.fileId}/download",
                modId = l.Value.modId.ToString(), thumbnailUrl = l.Value.thumb ?? "", summary = l.Value.desc ?? "", modName = l.Value.title ?? palletBarcode,
                tags = new List<string> { "1.1", "1.2" }
            };
            return d;
        }

        // Build() only touches files: it runs on the thread pool, and the send (Fusion networking) is queued back to the main thread.
        static void BuildAndSend(string palletBarcode, ModlistData.ModType type, Func<bool> stillWanted, Action<NetMessage> route)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                ModlistData d;
                try { d = Build(palletBarcode, type); }
                catch (Exception e) { Mod.V($"compat: building {type} announcement for {palletBarcode} failed: {e.Message}"); return; }
                if (d == null) return;
                Mod.OnMain(() =>
                {
                    try
                    {
                        if (!stillWanted()) return;
                        d.playerId = PlayerIDManager.LocalID;
                        Send(d, route);
                    }
                    catch (Exception e) { Mod.V($"compat: sending {type} announcement failed: {e.Message}"); }
                });
            });
        }

        static void Send(ModlistData d, Action<NetMessage> route)
        {
            if (d == null) return;
            using (var writer = NetWriter.Create())
            {
                d.Serialize(writer);
                using (var msg = NetMessage.ModuleCreate<ModlistMessage>(writer, CommonMessageRoutes.ReliableToClients)) route(msg);
            }
        }

        public static void SendAvatar()
        {
            if (!Mod.LobbyAuto || !NetworkInfo.HasServer) return;
            try
            {
                string barcode = RigData.Refs.RigManager._avatarCrate.Crate._pallet._barcode._id;
                BuildAndSend(barcode, ModlistData.ModType.AVATAR, () => Mod.LobbyAuto && NetworkInfo.HasServer, m => MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, m));
            }
            catch (Exception e) { Mod.V("compat: SendAvatar failed: " + e.Message); }
        }

        static readonly Dictionary<string, long> LastSent = new Dictionary<string, long>();
        public static void SendSpawnable(string palletBarcode)
        {
            if (!Mod.LobbyAuto || !NetworkInfo.HasServer || string.IsNullOrEmpty(palletBarcode)) return;
            // OnSpawn fires for every pooled object (bullets, props...): announce each pallet at most once per 60 s
            long now = Environment.TickCount64;
            lock (SentLock)
            {
                if (LastSent.TryGetValue(palletBarcode, out var t) && now - t < 60000) return;
                LastSent[palletBarcode] = now;
            }
            try { BuildAndSend(palletBarcode, ModlistData.ModType.SPAWNABLE, () => Mod.LobbyAuto && NetworkInfo.HasServer, m => MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, m)); }
            catch (Exception e) { Mod.V("compat: SendSpawnable failed: " + e.Message); }
        }

        public static void SendLevel(string levelBarcode, ulong? userId)
        {
            if (!NetworkInfo.IsHost) return;
            try
            {
                var crate = CrateFilterer.GetCrate<LevelCrate>(new Barcode(levelBarcode));
                if (crate == null) return;
                // kept synchronous (one file read per level load): the announcement must leave before the level-load message it precedes
                var d = Build(crate._pallet._barcode._id, ModlistData.ModType.LEVEL);
                if (d != null) d.playerId = PlayerIDManager.LocalID;
                Send(d, m => { if (userId.HasValue) MessageSender.SendFromServer(userId.Value, NetworkChannel.Reliable, m); else MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, m); });
            }
            catch (Exception e) { Mod.V("compat: SendLevel failed: " + e.Message); }
        }

        public static void Apply(HarmonyLib.Harmony h)
        {
            ModsDir = UnityEngine.Application.persistentDataPath + "/Mods";
            ModsTempDir = UnityEngine.Application.persistentDataPath + "/ModsTemp";
            RefreshInstalled();
            ModuleManager.RegisterModule<FastModsModule>();
            LabFusion.Utilities.MultiplayerHooking.OnDisconnected += ResetSession;
            h.Patch(AccessTools.Method(typeof(PlayerSender), "SendPlayerAvatar"), postfix: new HarmonyMethod(typeof(NetworkerCompat), nameof(AvatarPost)));
            h.Patch(AccessTools.Method(typeof(Poolee), "OnSpawn"), prefix: new HarmonyMethod(typeof(NetworkerCompat), nameof(SpawnPre)));
            h.Patch(AccessTools.Method(typeof(LoadSender), "SendLevelLoad", new[] { typeof(string), typeof(string), typeof(ulong) }), prefix: new HarmonyMethod(typeof(NetworkerCompat), nameof(LevelPreUser)));
            h.Patch(AccessTools.Method(typeof(LoadSender), "SendLevelLoad", new[] { typeof(string), typeof(string) }), prefix: new HarmonyMethod(typeof(NetworkerCompat), nameof(LevelPre)));
        }

        static void AvatarPost() => SendAvatar();
        static void SpawnPre(Poolee __instance) { try { SendSpawnable(__instance.SpawnableCrate._pallet._barcode._id); } catch { } }
        static void LevelPreUser(string barcode, string loadBarcode, ulong userId) => SendLevel(barcode, userId);
        static void LevelPre(string barcode, string loadBarcode) => SendLevel(barcode, null);
    }
}
