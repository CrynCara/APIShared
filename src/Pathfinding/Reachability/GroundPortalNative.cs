using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using RedBird.Backends.NativeX64;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    internal static class GroundPortalNative
    {
        internal const string Site = "Pathfinding.GroundPortal";
        internal const int EntryRva = 0xE2F60, DisplacedLength = 12;
        private const int ManagerRva = 0x60AD660;
        private const int FallbackOffset = 0x98, SearchStateOffset = 0xC0;
        private const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        // Complete displaced prologue, followed by the live security-cookie load and XOR.
        internal static readonly byte[] Entry = {
            0x40, 0x55, 0x57, 0x41, 0x57, 0x48, 0x81, 0xEC, 0x80, 0x09, 0x00, 0x00,
            0x48, 0x8B, 0x05, 0x35, 0x54, 0x25, 0x00, 0x48, 0x33, 0xC4
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int NativeCall(IntPtr manager, int player, int first, int second);

        internal delegate bool ResolveRoute(IntPtr manager, int player, int first, int second, out int next);

        private static readonly NativeCall Callback = Invoke;
        private static readonly StartupDemandEntry<NativeCall> Owner = new StartupDemandEntry<NativeCall>(
            Site, AuditedHash, EntryRva, DisplacedLength, Entry, Callback, demand => new NativeDemandBridge(Callback, demand));
        private static IntPtr canonicalManager;

        internal static NativeSiteSpan[] Spans() => Owner.Spans();

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            if (Owner.Initialize(context, hash) && context.Memory.Length > ManagerRva + SearchStateOffset + sizeof(int))
                canonicalManager = IntPtr.Add(context.ModuleHandle, ManagerRva);
        }

        internal static bool IsCanonicalManager(IntPtr manager) =>
            manager != IntPtr.Zero && manager == canonicalManager;

        internal static void EnsureInstalled()
        {
            if (canonicalManager == IntPtr.Zero)
                throw new InvalidOperationException(Site + ": the canonical path manager is unavailable.");
            if (Owner.IsReady && PclReachabilityNative.IsReady) return;
            // Preflight both live entry spans before patching either of them. A published
            // bridge remains dormant if acquiring the other entry later fails.
            Owner.VerifyInstallTarget();
            PclReachabilityNative.VerifyGroundInstallTarget();
            Owner.EnsureInstalledUnderEngineMonitor();
            PclReachabilityNative.EnsureInstalledForGroundPortal();
        }

        internal static void SetDemand(bool enabled)
        {
            if (enabled)
            {
                Owner.SetDemand(true);
                PclReachabilityNative.SetGroundDemand(true);
            }
            else
            {
                PclReachabilityNative.SetGroundDemand(false);
                Owner.SetDemand(false);
            }
        }

        internal static NativeDetour<NativeCall> PrepareHook(IntPtr target, NativeCall callback, NativeDemandBridge bridge) =>
            StartupDemandEntry<NativeCall>.PrepareHook(Site, target, callback, bridge);

        internal static unsafe int ReadFallback(IntPtr manager) => *(int*)((byte*)manager + FallbackOffset);

        internal static unsafe void PublishGroundResult(IntPtr manager, int previousFallback)
        {
            // Native first-phase E2610 success leaves +0x98 alone and makes DF720
            // take its ordinary ground path. Undo only the original's fallback effects.
            *(int*)((byte*)manager + FallbackOffset) = previousFallback;
            *(int*)((byte*)manager + SearchStateOffset) = 0;
        }

        private static int Invoke(IntPtr manager, int player, int first, int second)
        {
            int original = Owner.Original(manager, player, first, second);
            // E2F60 has no portal-selection state. The original owns its call counter.
            if (original != 0 || first <= 0 || second <= 0 || !IsCanonicalManager(manager))
                return original;
            return GroundPortalRuntime.TryResolve(manager, player, first, second, out int next) ? next : original;
        }
    }
}
