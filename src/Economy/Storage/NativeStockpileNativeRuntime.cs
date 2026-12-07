using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.Backends.NativeX64;
using RedBird.X64.Hooks;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.GameGlobals;

namespace APIShared.Economy
{
    // Sector access the stockpile runtime needs. The native implementation reads and writes
    // the live building array; fixtures replace it without game memory. Every member requires
    // the engine monitor and runs on the caller's thread.
    internal interface IStockpileSectorAccess
    {
        // One goods-yard record (any slot 1..3999); false when native reads are unavailable.
        bool TryRead(int slot, out StockpileProbe probe);
        // Appends every live goods-yard sector of the player in ascending slot order.
        bool TryReadPlayer(int playerId, List<StockpileProbe> sectors);
        // All-or-none precondition check of a write batch against the current records.
        bool TryValidate(StockpileMarkerWrite[] writes, out string reason);
        // Raw stores of a batch TryValidate accepted in the same monitor scope. No native call.
        void Store(StockpileMarkerWrite[] writes);
        // Post-commit tile refresh (native 0x6E620) of the written sectors; never throws.
        void Refresh(StockpileMarkerWrite[] writes);
    }

    // Owns the separate stockpile cohort "Economy.NativeStorage.Stockpile": one managed
    // Indirect detour on 0xBD490 (the carrier arrival check, 8 displaced bytes). LibraryLoaded
    // only validates and retains the image; the first stockpile registration installs the hook.
    // A foreign patch at BD490 fails stockpile registration and leaves the pooled cohort intact.
    internal static unsafe class NativeStockpileNativeRuntime
    {
        private static readonly object Startup = new object();
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly NativeStockpileNativeDefinition.ArrivalCall ArrivalCallback = Arrival;
        private static CrusaderLibraryLoadContext context;
        private static ManualLogSource logger;
        private static Exception initializationFailure;
        private static DetourHandle<NativeStockpileNativeDefinition.ArrivalCall> arrival;
        private static HookTransaction transaction;
        private static string installFailure;
        private static int faults, refreshFaults;

        internal static readonly IStockpileSectorAccess Access = new NativeAccess();
        internal static bool IsInstalled => Publication.IsReady && NativeStorageNativeRuntime.IsInstalled;

        // Never throws: a changed image or a foreign BD490 patch only makes later stockpile
        // registrations fail with this reason, so installations without stockpile consumers
        // see no initialization failure.
        internal static void Initialize(CrusaderLibraryLoadContext loaded, string hash, ManualLogSource log)
        {
            lock (Startup)
            {
                if (context != null || initializationFailure != null) return;
                logger = log;
                try
                {
                    if (loaded == null || loaded.ModuleHandle == IntPtr.Zero || loaded.Region == null ||
                        !string.Equals(hash, NativeStorageNativeDefinition.NativeHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Native stockpile sectors require the audited LibraryLoaded image.");
                    NativeStockpileNativeDefinition.ValidatePristine(loaded.Memory);
                    context = loaded; // Retained SE context; never dispose its region.
                }
                catch (Exception error)
                {
                    initializationFailure = error;
                    try { NativeApiLog.Info(log, "Native stockpile sectors unavailable: " + error.Message); } catch { }
                }
            }
        }

        // First TryRegisterStockpileGood, Unity startup. Requires the ready pooled cohort (its
        // shared AddGood adapter is the mandatory backstop) and the open startup patch window.
        internal static bool EnsureInstalled(out string reason)
        {
            lock (Startup)
            {
                if (Publication.IsReady)
                {
                    reason = NativeStorageNativeRuntime.IsInstalled ? string.Empty : "The shared AddGood storage adapter is unavailable.";
                    return reason.Length == 0;
                }
                if (installFailure != null) { reason = installFailure; return false; }
                if (context == null || initializationFailure != null)
                { reason = initializationFailure?.Message ?? "Native stockpile sectors have not received LibraryLoaded initialization."; return false; }
                if (!NativeStorageNativeRuntime.IsInstalled)
                { reason = "Stockpile sectors require the ready pooled native-storage cohort and its AddGood adapter."; return false; }
                if (!NativeInlinePatchWindow.IsOpen) { reason = NativeInlinePatchWindow.ClosedReason; return false; }
                bool claimed = false;
                try
                {
                    IntPtr module = context.ModuleHandle;
                    IntPtr target = module + NativeStockpileNativeDefinition.ArrivalRva;
                    NativeStockpileNativeDefinition.ValidatePristine(new ReadOnlySpan<byte>((void*)module, context.Memory.Length));
                    ApiSharedNativeSites.Claim(ApiSharedRuntime.ProcessInstance.NativeOwnership, NativeStockpileNativeDefinition.SiteName,
                        NativeStockpileNativeDefinition.Spans(), m => new InvalidOperationException(m));
                    claimed = true;
                    transaction = new HookTransaction(context.Region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                        new HookTransactionOptions { InstallOnCommit = false, OwnsHooks = true,
                            FailureMode = TransactionFailureMode.RollbackAndThrow,
                            Backend = NativeStartupPatchWindow.Backend(new NativeDetourBackend(new NativeDetourOptions {
                                AllowedSchemes = DetourScheme.Indirect, FollowCalls = false, FollowJumps = false,
                                Chaining = HookChainingPolicy.Refuse, FunctionScanLimit = NativeStockpileNativeDefinition.ArrivalLength })) });
                    arrival = new DetourHandle<NativeStockpileNativeDefinition.ArrivalCall>();
                    transaction.AddDetour(arrival, HookTarget.FromAddress(unchecked((ulong)target.ToInt64())), ArrivalCallback);
                    var result = transaction.Commit();
                    if (!result.IsCompleteSuccess || !arrival.Success)
                        throw new InvalidOperationException("The native stockpile arrival hook could not prepare.");
                    NativeIndirectEntry.Validate(arrival.Hook, target, NativeStockpileNativeDefinition.ArrivalBytes,
                        NativeStockpileNativeDefinition.ArrivalDisplacedLength, false);
                    NativeHookPublication.Enable(transaction, result, Publication, typeof(NativeStockpileNativeRuntime), () =>
                        NativeIndirectEntry.Validate(arrival.Hook, target, NativeStockpileNativeDefinition.ArrivalBytes,
                            NativeStockpileNativeDefinition.ArrivalDisplacedLength, true));
                    try { NativeApiLog.Info(logger, "Native stockpile-sector cohort installed (BD490 arrival check)."); } catch { }
                    reason = string.Empty; return true;
                }
                catch (Exception error)
                {
                    installFailure = reason = "Native stockpile sectors unavailable: " + error.Message;
                    try
                    {
                        Publication.RollbackUnpublished(transaction, () =>
                        { if (claimed) ApiSharedNativeSites.Release(ApiSharedRuntime.ProcessInstance.NativeOwnership, NativeStockpileNativeDefinition.SiteName); });
                    }
                    catch (Exception cleanup) { try { NativeApiLog.Error(logger, "Native stockpile rollback failed: " + cleanup); } catch { } }
                    try { NativeApiLog.Error(logger, reason + " " + error); } catch { }
                    return false;
                }
            }
        }

        // Carrier arrival check. The original runs first and its answer is kept unless a
        // published claim owns exactly this sector (slot and the record's GlobalId); then 0 is
        // the native "no room" answer and every caller searches again. Faults answer 0 as well.
        private static int Arrival(IntPtr manager, int slot, int good, int capacity)
        {
            int native = arrival.Original(manager, slot, good, capacity);
            if (native == 0) return 0;
            try
            {
                var runtime = NativeStorageRuntime.Instance;
                if (!runtime.HasPublishedStockpileClaims) return native;
                if (manager == IntPtr.Zero || slot < 1 || slot >= StockpileSectorMemory.Slots) return native;
                uint globalId = *(uint*)(StockpileSectorMemory.Record((byte*)manager, slot) + StockpileSectorMemory.GlobalIdOffset);
                return NativeStockpileNativeDefinition.FilterArrival(native, true, runtime.IsStockpileClaimed(slot, globalId));
            }
            catch (Exception error)
            {
                if (Interlocked.CompareExchange(ref faults, 1, 0) == 0)
                    try { NativeApiLog.Error(logger, "Native stockpile arrival callback fault (sector refused): " + error); } catch { }
                return 0;
            }
        }

        // Protected building-manager address: engine monitor, ready wallet and the confirmed
        // known world, like the pooled reader. Zero when any gate fails.
        private static byte* Manager()
        {
            var wallet = GoodsWalletNative.Instance;
            object gate = wallet.EngineMonitor;
            if (context == null || !wallet.IsReady || gate == null || !Monitor.IsEntered(gate)) return null;
            var clock = MissionLifecycleService.NativeClock;
            object world = wallet.World;
            if (clock == null || clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown || world == null ||
                !ReferenceEquals(clock.World, world)) return null;
            ulong address = GameGlobalsManager.Instance.GameBuildingManagerVA;
            if (address == 0 || address > (ulong)long.MaxValue - StockpileSectorMemory.ManagerExtent) return null;
            return (byte*)address;
        }

        private sealed class NativeAccess : IStockpileSectorAccess
        {
            public bool TryRead(int slot, out StockpileProbe probe)
            {
                probe = default;
                byte* manager = Manager();
                return manager != null && StockpileSectorMemory.TryRead(manager, slot, out probe);
            }

            public bool TryReadPlayer(int playerId, List<StockpileProbe> sectors)
            {
                byte* manager = Manager();
                if (manager == null || sectors == null) return false;
                for (int slot = 1; slot < StockpileSectorMemory.Slots; slot++)
                {
                    byte* record = StockpileSectorMemory.Record(manager, slot);
                    // Cheap type/owner prefilter before the full 25-counter read.
                    if (*(ushort*)(record + StockpileSectorMemory.TypeOffset) != StockpileProbe.GoodsYardType ||
                        *(ushort*)(record + StockpileSectorMemory.OwnerOffset) != playerId) continue;
                    if (StockpileSectorMemory.TryRead(manager, slot, out StockpileProbe probe) && probe.IsLive && probe.PlayerId == playerId)
                        sectors.Add(probe);
                }
                return true;
            }

            public bool TryValidate(StockpileMarkerWrite[] writes, out string reason)
            {
                byte* manager = Manager();
                if (manager == null) { reason = "Native goods-yard records are unavailable."; return false; }
                return StockpileSectorMemory.TryValidate(manager, writes, out reason);
            }

            public void Store(StockpileMarkerWrite[] writes)
            {
                if (writes.Length == 0) return;
                byte* manager = Manager();
                if (manager == null) throw new InvalidOperationException("Native goods-yard records became unavailable inside the commit.");
                StockpileSectorMemory.Store(manager, writes);
            }

            public void Refresh(StockpileMarkerWrite[] writes)
            {
                for (int i = 0; i < writes.Length; i++)
                {
                    try { GameTileManagerAPI.Instance.TryUpdateTileResourceVisualsForBuilding(writes[i].Slot); }
                    catch (Exception error)
                    {
                        if (Interlocked.CompareExchange(ref refreshFaults, 1, 0) == 0)
                            try { NativeApiLog.Error(logger, "Native stockpile tile refresh failed (logged once): " + error); } catch { }
                    }
                }
            }
        }
    }
}
