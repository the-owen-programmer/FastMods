// SPDX-License-Identifier: GPL-2.0-or-later
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppCysharp.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppSLZ.Marrow.Forklift;
using Il2CppSLZ.Marrow.Forklift.Model;
using Il2CppSLZ.Marrow.Warehouse;
using MelonLoader.NativeUtils;

namespace FastMods
{
    // Native hook on the compiled ModDownloader.DownloadMod.
    //
    // A Harmony patch on DownloadMod does not work: Il2CppInterop's generated trampoline passes the CancellationToken
    // argument through wrongly, so every call through it (the game's original code included) receives a token that
    // reads as cancelled, and the game's mod.io menu downloads all fail. Hooking the native function with its exact
    // signature means no argument is converted at all.
    //
    // Native signature (IL2CPP, x64): the UniTask<Pallet> result (24 bytes) is returned through a hidden buffer passed
    // as the first argument; CancellationToken is an 8-byte struct (one CancellationTokenSource pointer) passed by
    // value; the last argument is the method info.
    //   UniTask<Pallet>* DownloadMod(UniTask<Pallet>* ret, ModListing* listing, ModTarget* target,
    //                                IProgress<FileDownloadProgress>* progress, CancellationTokenSource* ctSource,
    //                                MethodInfo* method)
    internal static class DownloadModHook
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr DownloadModFn(IntPtr ret, IntPtr listing, IntPtr target, IntPtr progress, IntPtr ctSource, IntPtr method);

        // Kept in static fields so the GC never collects the delegate the native code calls into.
        static DownloadModFn _detour;
        static NativeHook<DownloadModFn> _hook;
        static int _uniTaskSize;

        // Returns null on success, otherwise why the hook was not installed (the game's downloader is then left alone).
        public static string Install()
        {
            var field = typeof(ModDownloader).GetField(
                "NativeMethodInfoPtr_DownloadMod_Public_Static_UniTask_1_Pallet_ModListing_ModTarget_IProgress_1_FileDownloadProgress_CancellationToken_0",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (field == null) return "DownloadMod method info field not found (game update?)";
            IntPtr methodInfo = (IntPtr)field.GetValue(null);
            if (methodInfo == IntPtr.Zero) return "DownloadMod method info is null";

            // Check the signature this hook is written for, so a game update can never make it call in with wrong arguments.
            string sig = Describe(methodInfo, out string ret, out string[] ps);
            Mod.V("DownloadMod native signature: " + sig);
            bool ok = ps.Length == 4
                      && ret.StartsWith("Cysharp.Threading.Tasks.UniTask", StringComparison.Ordinal) && ret.Contains("Pallet")
                      && ps[0].EndsWith("ModListing", StringComparison.Ordinal)
                      && ps[1].EndsWith("ModTarget", StringComparison.Ordinal)
                      && ps[2].StartsWith("System.IProgress", StringComparison.Ordinal)
                      && ps[3] == "System.Threading.CancellationToken";
            if (!ok) return "unexpected DownloadMod signature: " + sig;

            uint align = 0;
            _uniTaskSize = IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<UniTask<Pallet>>.NativeClassPtr, ref align);
            if (_uniTaskSize <= 8) return $"UniTask<Pallet> is {_uniTaskSize} bytes, expected a hidden return buffer (> 8)";
            uint ctAlign = 0;
            int ctSize = IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<Il2CppSystem.Threading.CancellationToken>.NativeClassPtr, ref ctAlign);
            if (ctSize != IntPtr.Size) return $"CancellationToken is {ctSize} bytes, expected {IntPtr.Size} (passed by value in one register)";

            IntPtr code = Marshal.ReadIntPtr(methodInfo);   // Il2CppMethodInfo.methodPointer is the first field
            if (code == IntPtr.Zero) return "DownloadMod has no compiled code pointer";

            _detour = Detour;
            _hook = new NativeHook<DownloadModFn>(code, Marshal.GetFunctionPointerForDelegate(_detour));
            _hook.Attach();
            if (!_hook.IsHooked) return "native hook did not attach";
            Mod.V($"DownloadMod hooked at 0x{code.ToInt64():X} (UniTask<Pallet> {_uniTaskSize} bytes)");
            return null;
        }

        static string Describe(IntPtr method, out string ret, out string[] ps)
        {
            uint n = IL2CPP.il2cpp_method_get_param_count(method);
            ps = new string[n];
            for (uint i = 0; i < n; i++) ps[i] = IL2CPP.il2cpp_type_get_name_(IL2CPP.il2cpp_method_get_param(method, i)) ?? "?";
            ret = IL2CPP.il2cpp_type_get_name_(IL2CPP.il2cpp_method_get_return_type(method)) ?? "?";
            return ret + "(" + string.Join(", ", ps) + ")";
        }

        static IntPtr Detour(IntPtr ret, IntPtr listingPtr, IntPtr targetPtr, IntPtr progressPtr, IntPtr ctSourcePtr, IntPtr method)
        {
            try
            {
                var listing = listingPtr == IntPtr.Zero ? null : new ModListing(listingPtr);
                var target = targetPtr == IntPtr.Zero ? null : new ModTarget(targetPtr);
                var progress = progressPtr == IntPtr.Zero ? null : new Il2CppSystem.IProgress<FileDownloadProgress>(progressPtr);
                var ctSource = ctSourcePtr == IntPtr.Zero ? null : new Il2CppSystem.Threading.CancellationTokenSource(ctSourcePtr);
                if (Mod.TryTakeOverDownload(listing, target, progress, ctSource, out UniTask<Pallet> task))
                {
                    // Copy the UniTask<Pallet> value into the caller's return buffer.
                    var bytes = new byte[_uniTaskSize];
                    Marshal.Copy(IL2CPP.il2cpp_object_unbox(task.Pointer), bytes, 0, _uniTaskSize);
                    Marshal.Copy(bytes, 0, ret, _uniTaskSize);
                    Mod.V("DownloadMod hook: returned FastMods' task to the game");
                    return ret;
                }
            }
            catch (Exception e) { Mod.I.LoggerInstance.Error("DownloadMod hook failed, using the game's downloader: " + e); }
            return _hook.Trampoline(ret, listingPtr, targetPtr, progressPtr, ctSourcePtr, method);
        }
    }
}
