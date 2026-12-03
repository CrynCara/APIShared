using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks;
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
        private static IntPtr target, demand;
        // Rooted before Enable. A partially published hook stays rooted with zero demand.
        private static NativeDetour<NativeCall> native;
        private static NativeCall original;
        private static ManualLogSource log;
        private static bool publicationStarted, ready;
        private static string unavailable = "Tile refresh requires APIShared native initialization.";
        private static Exception installationFailure;

        internal static NativeSiteSpan[] Spans() => new[] {
            new NativeSiteSpan(EntryRva, DisplacedLength, NativeSiteMode.Exclusive,
                ApiSharedRuntime.ComputeSha256(Entry.AsSpan(0, DisplacedLength))),
            new NativeSiteSpan(EntryRva + DisplacedLength, Entry.Length - DisplacedLength, NativeSiteMode.Observe,
                ApiSharedRuntime.ComputeSha256(Entry.AsSpan(DisplacedLength)))
        };

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            if (!string.Equals(hash, AuditedHash, StringComparison.OrdinalIgnoreCase))
            {
                unavailable = "Tile refresh is unavailable for this native image.";
                return;
            }
            if (context == null || context.ModuleHandle == IntPtr.Zero ||
                !NativeInlineStub.SnapshotMatches(context.Memory, EntryRva, Entry))
            {
                unavailable = "The tile-refresh entry or continuation differs from the audited image.";
                return;
            }
            target = IntPtr.Add(context.ModuleHandle, EntryRva);
        }

        internal static void EnsureInstalled()
        {
            if (!UnityMainThreadDispatch.IsMainThread || !NativeStartupPatchWindow.IsOpen)
                throw new InvalidOperationException("Register tile-refresh observers on the Unity thread during LibraryLoaded.");
            if (ready) return;
            if (target == IntPtr.Zero) throw new InvalidOperationException(unavailable);
            if (installationFailure != null)
                throw new InvalidOperationException("Tile-refresh hook unavailable: " + installationFailure.Message);

            NativeOwnershipRegistry sites = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            bool claimed = false;
            try
            {
                ApiSharedNativeSites.Claim(sites, Site, Spans(),
                    reason => new InvalidOperationException("Tile-refresh site refused: " + reason));
                claimed = true;
                NativeIndirectEntry.VerifyBytes(target, Entry);
                NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)target.ToInt64()), Entry.Length, Site, Site);

                demand = Marshal.AllocHGlobal(1);
                Marshal.WriteByte(demand, 0);
                var bridge = new NativeDemandBridge(Callback, demand);
                native = PrepareHook(target, Callback, bridge);
                NativeIndirectEntry.Validate(native, target, Entry, DisplacedLength, installed: false);
                bridge.Validate(native);
                original = native.Original;
                publicationStarted = true;
                native.Enable();
                NativeIndirectEntry.Validate(native, target, Entry, DisplacedLength, installed: true);
                bridge.Validate(native);
                NativeForeignPatchGuard.Watch(unchecked((ulong)target.ToInt64()), Entry.Length, Site, Site);
                ready = true;
            }
            catch (Exception error)
            {
                installationFailure = error;
                if (!publicationStarted)
                {
                    try { native?.Dispose(); }
                    catch (Exception cleanup)
                    {
                        // Preserve the roots and claim when disposal cannot be confirmed.
                        installationFailure = new AggregateException(error, cleanup);
                        throw new InvalidOperationException("Tile-refresh preparation failed and could not be disposed.",
                            installationFailure);
                    }
                    native = null;
                    if (demand != IntPtr.Zero) Marshal.FreeHGlobal(demand);
                    demand = IntPtr.Zero;
                    if (claimed) ApiSharedNativeSites.Release(sites, Site);
                }
                throw new InvalidOperationException("Tile-refresh hook unavailable: " + error.Message, error);
            }
        }

        internal static NativeDetour<NativeCall> PrepareHook(IntPtr address, NativeCall callback, NativeDemandBridge bridge)
        {
            var request = new DetourRequest<NativeCall> {
                Name = Site,
                TargetAddress = unchecked((ulong)address.ToInt64()),
                Callback = callback,
                IntermediaryFactory = bridge
            };
            var backend = new NativeDetourBackend(new NativeDetourOptions {
                AllowedSchemes = DetourScheme.Indirect,
                FollowJumps = false,
                FollowCalls = false,
                SuspendThreadsDuringPatch = NativeStartupPatchWindow.SuspendThreads
            });
            return (NativeDetour<NativeCall>)backend.CreateDetour(in request);
        }

        internal static void SetDemand(bool enabled) => Marshal.WriteByte(demand, enabled ? (byte)1 : (byte)0);

        internal static void ReportFailure(TileRefreshRegistration registration, Exception error)
            => NativeApiLog.Error(log, $"Tile-refresh observer {registration.Key.Owner}/{registration.Key.Id} failed: {error.GetType().FullName}.");

        private static void Invoke(IntPtr manager, int tileY, int tileId)
            => TileRefreshBroker.Dispatch(manager, tileY, tileId, original);
    }
}
