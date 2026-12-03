using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Backends.NativeX64;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    internal static class TileRefreshNative
    {
        internal const string Site = "Pathfinding.TileRefresh";
        internal const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        internal const int EntryRva = 0xD90D0;
        internal const int DisplacedLength = 10;
        // The Indirect detour displaces the first two stack saves. The next save and push
        // remain in place, as in Vanilla. No relative operand in the displaced span.
        internal static readonly byte[] Entry = {
            0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10,
            0x48, 0x89, 0x74, 0x24, 0x18, 0x57
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void NativeCall(IntPtr manager, int tileY, int tileId);

        private static readonly NativeCall Callback = Invoke;
        private static readonly StartupDemandEntry<NativeCall> Owner = new StartupDemandEntry<NativeCall>(
            Site, AuditedHash, EntryRva, DisplacedLength, Entry, Callback, demand => new NativeDemandBridge(Callback, demand));
        private static ManualLogSource log;

        internal static NativeSiteSpan[] Spans() => Owner.Spans();

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Owner.Initialize(context, hash);
        }

        internal static void EnsureInstalled() => Owner.EnsureInstalled();

        internal static NativeDetour<NativeCall> PrepareHook(IntPtr address, NativeCall callback, NativeDemandBridge bridge)
            => StartupDemandEntry<NativeCall>.PrepareHook(Site, address, callback, bridge);

        internal static void SetDemand(bool enabled) => Owner.SetDemand(enabled);

        internal static void ReportFailure(TileRefreshRegistration registration, Exception error)
            => NativeApiLog.Error(log, $"Tile-refresh observer {registration.Key.Owner}/{registration.Key.Id} failed: {error.GetType().FullName}.");

        private static void Invoke(IntPtr manager, int tileY, int tileId)
            => TileRefreshBroker.Dispatch(manager, tileY, tileId, Owner.Original);
    }
}
