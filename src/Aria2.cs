// SPDX-License-Identifier: GPL-2.0-or-later
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FastMods
{
    // Thin P/Invoke layer over a2native.dll (libaria2 + C shim), extracted from an embedded resource on first use.
    internal static class Aria2
    {
        const string Lib = "a2native";
        static IntPtr _handle;

        public static string Load(string dir)
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "a2native.dll");
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("a2native.dll"))
            {
                if (s == null) throw new InvalidOperationException("embedded a2native.dll missing");
                bool same = false;
                if (File.Exists(path) && new FileInfo(path).Length == s.Length)
                {
                    using (var ms = new MemoryStream()) { s.CopyTo(ms); s.Position = 0; same = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(ms.ToArray())); }
                }
                if (!same)
                {
                    try { using (var f = File.Create(path)) s.CopyTo(f); }
                    catch (IOException) when (File.Exists(path)) { /* already loaded by another process: reuse */ }
                }
            }
            _handle = NativeLibrary.Load(path);
            NativeLibrary.SetDllImportResolver(typeof(Aria2).Assembly, (name, asm, sp) => name == Lib ? _handle : IntPtr.Zero);
            return path;
        }

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_start([MarshalAs(UnmanagedType.LPStr)] string logPath);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_stop();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_add([MarshalAs(UnmanagedType.LPStr)] string url, [MarshalAs(UnmanagedType.LPStr)] string dir, [MarshalAs(UnmanagedType.LPStr)] string outName, int connections, long speedLimit, int checkCert);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int a2_poll(int id, out long done, out long total, out long speed, out int err);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_cancel(int id);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void a2_forget(int id);

        public static void Start(string logPath) { a2_start(logPath); }
        public static void Stop() { a2_stop(); }
        public static int Add(string url, string dir, string name, int connections, bool checkCert) => a2_add(url, dir, name, connections, 0, checkCert ? 1 : 0);
        // state: 0 queued, 1 active, 2 complete, 3 error, 4 removed, -1 unknown
        public static int Poll(int id, out long done, out long total, out long speed, out int err) => a2_poll(id, out done, out total, out speed, out err);
        public static void Cancel(int id) => a2_cancel(id);
        public static void Forget(int id) => a2_forget(id);
    }
}
