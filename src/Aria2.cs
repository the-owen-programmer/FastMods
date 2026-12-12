// SPDX-License-Identifier: GPL-2.0-or-later
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FastMods
{
    // Thin P/Invoke layer over a2native.dll (libaria2 + C shim).
    // Default build: a2native.dll ships as its own file (UserLibs/ in the Thunderstore package) and is loaded from there.
    // EMBED_NATIVE build (EmbedNative=true): it is embedded in FastMods.dll and extracted to `dir` on first use.
    internal static class Aria2
    {
        const string Lib = "a2native";
        static IntPtr _handle;

#if !EMBED_NATIVE
        // `dir` is unused here: the library is looked up next to the mod instead of being extracted.
        public static string Load(string dir)
        {
            string modDir = null;
            try { modDir = Path.GetDirectoryName(typeof(Aria2).Assembly.Location); } catch { }
            var candidates = new System.Collections.Generic.List<string>();
            void Add(string d) { if (!string.IsNullOrEmpty(d)) candidates.Add(Path.Combine(d, "a2native.dll")); }
            Add(MelonLoader.Utils.MelonEnvironment.UserLibsDirectory);
            Add(modDir);
            Add(MelonLoader.Utils.MelonEnvironment.ModsDirectory);
            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                _handle = NativeLibrary.Load(path);
                NativeLibrary.SetDllImportResolver(typeof(Aria2).Assembly, (name, asm, sp) => name == Lib ? _handle : IntPtr.Zero);
                return path;
            }
            throw new FileNotFoundException("a2native.dll not found (it belongs in the game's UserLibs folder); looked in: " + string.Join(", ", candidates));
        }
#else
        public static string Load(string dir)
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "a2native.dll");
            byte[] want;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("a2native.dll"))
            {
                if (s == null) throw new InvalidOperationException("embedded a2native.dll missing");
                using (var ms = new MemoryStream()) { s.CopyTo(ms); want = ms.ToArray(); }
            }
            byte[] wantHash = System.Security.Cryptography.SHA256.HashData(want);
            bool Same() => File.Exists(path) && new FileInfo(path).Length == want.Length
                           && System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(wantHash);
            if (!Same())
            {
                try { File.WriteAllBytes(path, want); }
                catch (IOException) { /* locked by another game instance: only fine if it is byte-identical */ }
                if (!Same()) throw new InvalidOperationException("a2native.dll in " + dir + " does not match the embedded copy and could not be replaced");
            }
            _handle = NativeLibrary.Load(path);
            NativeLibrary.SetDllImportResolver(typeof(Aria2).Assembly, (name, asm, sp) => name == Lib ? _handle : IntPtr.Zero);
            return path;
        }
#endif

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_start([MarshalAs(UnmanagedType.LPUTF8Str)] string logPath);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_stop();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_add([MarshalAs(UnmanagedType.LPUTF8Str)] string url, [MarshalAs(UnmanagedType.LPUTF8Str)] string dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string outName, int connections, long speedLimit, int checkCert);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_poll(int id, out long done, out long total, out long speed, out int err);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_cancel(int id);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_forget(int id);

        public static void Start(string logPath) { if (a2_start(logPath) != 1) throw new InvalidOperationException("aria2 session could not be created"); }
        public static void Stop() { a2_stop(); }
        public static int Add(string url, string dir, string name, int connections, bool checkCert)
        {
            int id = a2_add(url, dir, name, connections, 0, checkCert ? 1 : 0);
            if (id <= 0) throw new InvalidOperationException("aria2 is not running");
            return id;
        }
        // state: 0 queued, 1 active, 2 complete, 3 error, 4 removed, -1 unknown
        public static int Poll(int id, out long done, out long total, out long speed, out int err) => a2_poll(id, out done, out total, out speed, out err);
        public static void Cancel(int id) => a2_cancel(id);
        public static void Forget(int id) => a2_forget(id);   // also removes the download if it is still unfinished

        // Remove the download and wait (briefly) until aria2 has let go of its file, so the caller can delete the partial data.
        public static void CancelAndWait(int id)
        {
            a2_cancel(id);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                int st = a2_poll(id, out _, out _, out _, out _);
                if (st >= 2 || st == -1) break;
                System.Threading.Thread.Sleep(20);
            }
            a2_forget(id);
            System.Threading.Thread.Sleep(100);
        }

        // Longest we let a download sit without a single new byte before giving up.
        public const long StallMs = 120_000;

        // ---- watchdog for downloads whose owner disappeared ----
        // A Unity coroutine that is stopped from outside just stops being called: it gets no chance to cancel its aria2 download.
        // Owners call Touch() on every poll; a watched download nobody has polled for AbandonMs is cancelled and its file deleted.
        const long AbandonMs = 180_000;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string path, long seen)> Watched
            = new System.Collections.Concurrent.ConcurrentDictionary<int, (string, long)>();
        static System.Threading.Timer _reaper;

        public static void Watch(int id, string path)
        {
            Watched[id] = (path, Environment.TickCount64);
            if (_reaper == null) System.Threading.Interlocked.CompareExchange(ref _reaper, new System.Threading.Timer(_ => Reap(), null, 30_000, 30_000), null);
        }
        public static void Touch(int id) { if (Watched.TryGetValue(id, out var w)) Watched[id] = (w.path, Environment.TickCount64); }
        public static void Unwatch(int id) => Watched.TryRemove(id, out _);

        static void Reap()
        {
            long now = Environment.TickCount64;
            foreach (var kv in Watched)
            {
                if (now - kv.Value.seen < AbandonMs) continue;
                if (!Watched.TryRemove(kv.Key, out var w)) continue;
                try
                {
                    Mod.V($"aria2 watchdog: download {kv.Key} not polled for {AbandonMs / 1000} s, cancelling and deleting {w.path}");
                    CancelAndWait(kv.Key);
                    for (int i = 0; i < 8; i++) { try { File.Delete(w.path); File.Delete(w.path + ".aria2"); break; } catch { System.Threading.Thread.Sleep(250); } }
                }
                catch { }
            }
        }
    }
}
