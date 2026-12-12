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
                versionNumber = split[0]; windowsDownloadLink = split[1]; androidDownloadLink = split[2]; modId = split[3];
                thumbnailUrl = split[4]; summary = split[5]; modName = split[6];
                int n = int.Parse(split[7]);
                tags = new List<string>();
                for (int i = 0; i < n; i++) tags.Add(split[8 + i]);
            }
            else
            {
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
                    using (var relay = NetMessage.ModuleCreate<ModlistMessage>(message.Bytes, CommonMessageRoutes.ReliableToClients))
                        MessageSender.BroadcastMessageExcept(data.playerId, NetworkChannel.Reliable, relay);
                }
                if (data.modType == ModlistData.ModType.LIST) return; // the networker's full subscription list: not needed
                NetworkerCompat.OnAnnounced(data);
            }
            catch (Exception e) { Mod.I.LoggerInstance.Error("ModlistMessage: " + e); }
        }
    }

    internal static class NetworkerCompat
    {
        static readonly Regex LinkRx = new Regex(@"/mods/(\d+)/files/(\d+)/download", RegexOptions.Compiled);
        static readonly HashSet<int> Seen = new HashSet<int>(); // mod ids already handled this lobby session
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
        public static void OnAnnounced(ModlistData d)
        {
            var i = d.info;
            if (Seen.Contains(ParseModId(i.windowsDownloadLink))) return;   // already handled this session
            Mod.V($"compat: announced {d.modType} from player {d.playerId?.SmallID}: '{i.modName}' valid={i.valid} mature={i.mature} size={i.fileSize}KB link={i.windowsDownloadLink}");
            if (!Mod.LobbyAuto) return;
            if (!i.valid) return;
            if (i.mature && !Mod.AllowMature) return;
            var m = LinkRx.Match(i.windowsDownloadLink ?? "");
            if (!m.Success) { Mod.V("compat: no parsable link, ignored"); return; }
            int modId = int.Parse(m.Groups[1].Value), fileId = int.Parse(m.Groups[2].Value);
            bool want = d.modType == ModlistData.ModType.AVATAR ? Mod.AutoAvatars : d.modType == ModlistData.ModType.SPAWNABLE ? Mod.AutoSpawnables : Mod.AutoLevels;
            if (!want) return;
            double mb = i.fileSize / 1000.0;     // networker sends KB
            double cap = d.modType == ModlistData.ModType.LEVEL ? Mod.MaxLevelGb * 1000 : Mod.MaxMb;
            if (mb > cap) { Mod.V($"compat: {i.modName} {mb:F0} MB over cap {cap:F0}"); return; }
            var inst = IsInstalled(modId);
            if (inst == null) { Mod.V("compat: installed-mod cache not ready, will retry on the next announcement"); return; }
            if (!Seen.Add(modId)) return;
            if (inst.Value) { Mod.V($"compat: mod {modId} already installed"); return; }
            Mod.I.LoggerInstance.Msg($"[lobby] downloading '{i.modName}' (mod {modId}, {d.modType})");
            ModIODownloader.EnqueueDownload(new ModTransaction
            {
                ModFile = new ModIOFile(modId, fileId),
                Temporary = Mod.TempLobbyMods,
                MaxBytes = (long)(cap * 1_000_000),
                Callback = cb => Mod.I.LoggerInstance.Msg($"[lobby] '{i.modName}': {cb.Result}")
            });
        }

        static int ParseModId(string link) { var m = LinkRx.Match(link ?? ""); return m.Success ? int.Parse(m.Groups[1].Value) : -1; }
        public static void ResetSession() { Seen.Clear(); LastSent.Clear(); }

        // mod ids of everything installed, from the game's <barcode>.manifest files. Scanned on the thread pool, never on the main thread.
        static volatile HashSet<int> _installed;
        static long _scannedAt; static int _scanning;
        static readonly object InstLock = new object();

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
                try { var set = Scan(); lock (InstLock) { if (_installed != null) set.UnionWith(_installed); _installed = set; } _scannedAt = Environment.TickCount64; Mod.V($"compat: installed-mod cache refreshed: {set.Count} mod.io mods"); }
                catch (Exception e) { Mod.V("compat: scan failed: " + e.Message); }
                finally { _scanning = 0; }
            });
        }

        public static void MarkInstalled(int modId) { lock (InstLock) { (_installed ??= new HashSet<int>()).Add(modId); } }

        // null = cache not ready yet
        static bool? IsInstalled(int modId)
        {
            if (Environment.TickCount64 - _scannedAt > 60000) RefreshInstalled();
            var set = _installed;
            return set == null ? (bool?)null : set.Contains(modId);
        }

        struct Listing { public int modId, fileId; public string version, title, desc, thumb; }
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Listing?> ManifestCache = new System.Collections.Concurrent.ConcurrentDictionary<string, Listing?>();
        static Listing? ReadManifest(string path) => ManifestCache.GetOrAdd(path + File.GetLastWriteTimeUtc(path).Ticks, _ => ReadManifestRaw(path));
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
            var d = new ModlistData { playerId = PlayerIDManager.LocalID, modType = type };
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
                Send(Build(barcode, ModlistData.ModType.AVATAR), m => MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, m));
            }
            catch (Exception e) { Mod.V("compat: SendAvatar failed: " + e.Message); }
        }

        static readonly Dictionary<string, long> LastSent = new Dictionary<string, long>();
        public static void SendSpawnable(string palletBarcode)
        {
            if (!Mod.LobbyAuto || !NetworkInfo.HasServer || string.IsNullOrEmpty(palletBarcode)) return;
            // OnSpawn fires for every pooled object (bullets, props...): announce each pallet at most once per 60 s
            long now = Environment.TickCount64;
            if (LastSent.TryGetValue(palletBarcode, out var t) && now - t < 60000) return;
            LastSent[palletBarcode] = now;
            try { Send(Build(palletBarcode, ModlistData.ModType.SPAWNABLE), m => MessageSender.BroadcastMessageExceptSelf(NetworkChannel.Reliable, m)); }
            catch (Exception e) { Mod.V("compat: SendSpawnable failed: " + e.Message); }
        }

        public static void SendLevel(string levelBarcode, ulong? userId)
        {
            if (!NetworkInfo.IsHost) return;
            try
            {
                var crate = CrateFilterer.GetCrate<LevelCrate>(new Barcode(levelBarcode));
                if (crate == null) return;
                var d = Build(crate._pallet._barcode._id, ModlistData.ModType.LEVEL);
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
