using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Goods;
using APIShared.Internal;

namespace APIShared.Economy
{
    // Whole-sector stockpile goods. They share this runtime's ledger, owner sequences, world
    // binding, reconcile tick and save record with the pooled goods. Their native touch points
    // are the marker in the sector record, the AddGood backstop of the pooled cohort and the
    // separate BD490 cohort. All native marker stores happen under the engine monitor: in an
    // exchange commit, the reconcile tick (or an exchange's maintenance) and world activation.
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private readonly Dictionary<CustomGoodId, NativeStockpileGood> stockpileGoods = new Dictionary<CustomGoodId, NativeStockpileGood>();
        private NativeStockpileGood[] stockpileHandles = Array.Empty<NativeStockpileGood>();
        // Replaceable process leaves for fixtures; production uses the native cohort and records.
        internal NativeCapacitySetup EnsureStockpileCohort = NativeStockpileNativeRuntime.EnsureInstalled;
        internal Func<bool> StockpileCohortAvailable = () => NativeStockpileNativeRuntime.IsInstalled;
        internal IStockpileSectorAccess StockpileAccess = NativeStockpileNativeRuntime.Access;
        private bool stockpileCohortInstalled;
        private const string StockpileUnavailable = "The native stockpile-sector cohort or its shared AddGood adapter is unavailable.";

        // Lock-free hot-path gate for the BD490 callback: any published claim in the bound world.
        internal bool HasPublishedStockpileClaims
        {
            get
            {
                NativeStorageState current = state;
                return current != null && current.HasStockpileClaims && Volatile.Read(ref boundWorld) != null;
            }
        }

        private bool StockpileRegistered => Volatile.Read(ref stockpileHandles).Length != 0;

        // First scope: single player and the editor. The storage record is not part of
        // MultiplayerResyncData, so a resynced peer could not restore claims or markers.
        // Registration still succeeds (startup has no session); every world path refuses.
        internal const string StockpileMultiplayerRefusal =
            "Stockpile goods support single-player and editor worlds only; this world is multiplayer or has no known mode.";
        // Activation and maintenance: only a confirmed real multiplayer session stops them.
        private static bool StockpileMultiplayer => MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer == true;
        // Public world paths additionally require the mission clock that proves the mode.
        private static bool StockpileSingleWorld(out string reason)
        {
            var clock = MissionLifecycleService.NativeClock;
            bool single = clock != null && !clock.Context.Mode.IsRealMultiplayer;
            reason = single ? string.Empty : StockpileMultiplayerRefusal;
            return single;
        }

        internal bool TryRegisterStockpile(string owner, string localId, NativeStockpileGoodOptions options,
            out NativeStockpileGood good, out string reason)
        {
            good = null;
            if (!UnityMainThreadDispatch.IsMainThread || ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
            { reason = "Register stockpile goods during initialized Unity startup."; return false; }
            CustomGoodId key;
            try { key = new CustomGoodId(owner, localId); }
            catch (ArgumentException error) { reason = error.Message; return false; }
            if (!TryValidateStockpileOptions(options, out int stackSize, out int visualCode, out reason)) return false;
            if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
            { reason = "Stockpile goods must register before loading a world."; return false; }
            // Protected saves keep record version 3 and cannot carry stockpile data (decision 10).
            if (criticalEnrollmentRequested || criticalPreparedSource != null)
            { reason = "Stockpile goods are not supported with protected (critical) storage saves."; return false; }
            if (registered.ContainsKey(key) || stockpileGoods.ContainsKey(key) || retirements.ContainsKey(key))
            { reason = "This owner already registered this storage good."; return false; }
            if (!EnsureInitialized(out reason)) return false;
            if (!EnsureStockpileInstallation(out reason)) return false;
            lock (engine)
            {
                if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
                { reason = "A world started during stockpile registration."; return false; }
                if (!TryAdmitActiveStorageCatalogSlot(out reason)) return false;
                var handle = new NativeStockpileGood(key, stackSize, visualCode);
                var published = stockpileHandles;
                var nextHandles = new NativeStockpileGood[published.Length + 1];
                Array.Copy(published, nextHandles, published.Length);
                nextHandles[published.Length] = handle;
                definitions.Add(new NativeStorageGoodRegistration(key, StoragePool.Stockpile, stackSize, visualCode));
                try { stockpileGoods.Add(key, handle); }
                catch { definitions.RemoveAt(definitions.Count - 1); throw; }
                Volatile.Write(ref stockpileHandles, nextHandles);
                good = handle; reason = string.Empty; return true;
            }
        }

        // Pure option check shared with tests. There is deliberately no capacity opt-out.
        internal static bool TryValidateStockpileOptions(NativeStockpileGoodOptions options, out int stackSize, out int visualCode, out string reason)
        {
            stackSize = 0; visualCode = 0;
            if (options == null) { reason = "Stockpile options are required."; return false; }
            stackSize = options.StackSize;
            visualCode = options.Look.VisualCode;
            if (stackSize < StockpileMarker.MinimumStackSize || stackSize > StockpileMarker.MaximumStackSize)
            { reason = "The stockpile stack size must be 1 to 1000 units per sector."; return false; }
            if (!StockpileMarker.IsVisualCode(visualCode)) { reason = "The stockpile look is invalid."; return false; }
            reason = string.Empty; return true;
        }

        private bool EnsureStockpileInstallation(out string reason)
        {
            if (stockpileCohortInstalled)
            {
                bool available = StockpileCohortAvailable();
                reason = available ? string.Empty : StockpileUnavailable;
                return available;
            }
            if (!EnsureStockpileCohort(out reason)) return false;
            stockpileCohortInstalled = true;
            return true;
        }

        private bool StockpileReady(out string reason)
        {
            bool available = stockpileCohortInstalled && StockpileCohortAvailable();
            reason = available ? string.Empty : StockpileUnavailable;
            return available;
        }

        private bool OwnsStockpile(NativeStockpileGood good)
        {
            if (good == null) return false;
            NativeStockpileGood[] snapshot = Volatile.Read(ref stockpileHandles);
            for (int i = 0; i < snapshot.Length; i++) if (ReferenceEquals(snapshot[i], good)) return true;
            return false;
        }

        // ------------------------------------------------------------------ observation

        internal bool TryObserveStockpileSector(int slot, out NativeStockpileSector sector, out string reason)
        {
            sector = default;
            if (!StockpileSingleWorld(out reason)) return false;
            if (!EnsureWorld(out object world, out reason)) return false;
            if (!StockpileAccess.TryRead(slot, out StockpileProbe probe) || !probe.IsLive)
            { reason = "The building is not an exact live goods-yard sector."; return false; }
            sector = Describe(world, state, probe);
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { sector = default; reason = "The native world changed during observation."; return false; }
            reason = string.Empty; return true;
        }

        private static NativeStockpileSector Describe(object world, NativeStorageState owner, StockpileProbe probe)
        {
            if (owner.TryGetStockpileClaim(probe.Slot, out NativeStorageState.StockpileClaim claim) &&
                probe.SameIdentity(claim.Slot, claim.GlobalId, claim.Player))
            {
                int capacity = owner.TryGetActiveStockpileStackSize(claim.Good, out int stack) ? stack : 0;
                return new NativeStockpileSector(world, probe, NativeStockpileSectorState.Claimed, claim.Good, claim.Quantity, capacity);
            }
            NativeStockpileSectorState state;
            switch (probe.State)
            {
                case StockpileSectorState.NativeEmpty: state = NativeStockpileSectorState.NativeEmpty; break;
                case StockpileSectorState.NativeGoods: state = NativeStockpileSectorState.NativeGoods; break;
                case StockpileSectorState.Unavailable: state = NativeStockpileSectorState.Unavailable; break;
                default: state = NativeStockpileSectorState.Foreign; break;
            }
            return new NativeStockpileSector(world, probe, state, default, 0, 0);
        }

        internal bool TryGetStockpileStock(NativeStockpileGood good, int player, out GoodsBalance balance, out string reason)
        {
            balance = default;
            if (!OwnsStockpile(good)) { reason = "The exact registered stockpile good is unavailable."; return false; }
            if (!StockpileSingleWorld(out reason)) return false;
            return TryGetStock(good.Key, player, out balance, out reason);
        }

        internal bool TryGetStockpileQuantity(NativeStockpileGood good, NativeStockpileSector expected, out int quantity, out string reason)
        {
            quantity = 0;
            if (!OwnsStockpile(good)) { reason = "The exact registered stockpile good is unavailable."; return false; }
            if (!StockpileSingleWorld(out reason)) return false;
            if (!EnsureWorld(out object world, out reason)) return false;
            if (!ReferenceEquals(expected.World, world)) { reason = "The sector observation belongs to another native world."; return false; }
            if (!StockpileAccess.TryRead(expected.BuildingId, out StockpileProbe current) ||
                !current.SameIdentity(expected.BuildingId, expected.GlobalId, expected.PlayerId))
            { reason = "The observed sector was destroyed, reused or captured."; return false; }
            return state.TryGetStockpileQuantity(good.Key, current, out quantity, out reason);
        }

        internal bool TryGetStockpileFreeSpace(NativeStockpileGood good, int player, out int space, out string reason)
        {
            space = 0;
            if (!TryStockpilePlayerSectors(good, player, out object world, out List<StockpileProbe> sectors, out reason)) return false;
            if (!state.TryGetStockpileFreeSpace(good.Key, player, sectors, out space, out reason)) return false;
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { space = 0; reason = "The native world changed."; return false; }
            return true;
        }

        internal bool TryFindStockpileSector(NativeStockpileGood good, bool deposit, int player, int amount, int? x, int? y,
            out NativeStockpileSector sector, out string reason)
        {
            sector = default;
            if (!TryStockpilePlayerSectors(good, player, out object world, out List<StockpileProbe> sectors, out reason)) return false;
            StockpileProbe found;
            bool ok = deposit
                ? state.TryFindStockpileDepositSector(good.Key, player, amount, x, y, sectors, out found, out reason)
                : state.TryFindStockpileWithdrawSector(good.Key, player, amount, x, y, sectors, out found, out reason);
            if (!ok) return false;
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "The native world changed."; return false; }
            sector = Describe(world, state, found);
            return true;
        }

        private bool TryStockpilePlayerSectors(NativeStockpileGood good, int player, out object world, out List<StockpileProbe> sectors, out string reason)
        {
            world = null; sectors = null;
            if (!OwnsStockpile(good)) { reason = "The exact registered stockpile good is unavailable."; return false; }
            if (player < 1 || player > 8) { reason = "A player 1-8 is required."; return false; }
            if (!StockpileSingleWorld(out reason)) return false;
            if (!EnsureWorld(out world, out reason)) return false;
            sectors = new List<StockpileProbe>();
            if (!StockpileAccess.TryReadPlayer(player, sectors)) { reason = "Native goods-yard records are unavailable."; return false; }
            reason = string.Empty; return true;
        }

        // ------------------------------------------------------------------ exchanges

        internal bool TryExchangeStockpile(NativeStockpileGood good, NativeStockpileSector expected, long sequence, int quantityDelta,
            int goldDelta, out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest;
            if (!StockpileExchangeContext(good, out object world, out reason)) return false;
            if (!ReferenceEquals(expected.World, world)) { reason = "The sector observation belongs to another native world."; return false; }
            StockpileProbe requested = expected.Probe;
            if (state.ProbeStockpileReceipt(good.Key, sequence, requested, null, quantityDelta, goldDelta, out GoodsTransactionStatus receipt, out reason))
            { status = receipt; return status == GoodsTransactionStatus.AlreadyApplied; }
            if (!Reconcile(out reason)) return false;
            StockpileAccess.TryRead(requested.Slot, out StockpileProbe current);
            // Keep the requested identity for the receipt even if the sector changed meanwhile;
            // a changed sector classifies as Unavailable and refuses after the ledger check.
            StockpileProbe probe = current.SameIdentity(requested.Slot, requested.GlobalId, requested.PlayerId) ? current :
                new StockpileProbe(false, requested.BuildingType, requested.Slot, requested.GlobalId, requested.PlayerId,
                    requested.GroupId, requested.TileX, requested.TileY, 0, -1, 0, 0, 0, 0, 0);
            status = state.PrepareStockpileExchange(good.Key, sequence, probe, quantityDelta, goldDelta,
                out NativeStorageState.PreparedStockpileChange prepared, out reason);
            return FinishStockpileExchange(world, probe.PlayerId, goldDelta, prepared, ref status, ref reason);
        }

        internal bool TryExchangeStockpilePlayer(NativeStockpileGood good, int player, long sequence, int quantityDelta,
            int goldDelta, out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest;
            if (player < 1 || player > 8) { reason = "A player 1-8 is required."; return false; }
            if (!StockpileExchangeContext(good, out object world, out reason)) return false;
            if (state.ProbeStockpileReceipt(good.Key, sequence, default, player, quantityDelta, goldDelta, out GoodsTransactionStatus receipt, out reason))
            { status = receipt; return status == GoodsTransactionStatus.AlreadyApplied; }
            if (!Reconcile(out reason)) return false;
            var sectors = new List<StockpileProbe>();
            if (!StockpileAccess.TryReadPlayer(player, sectors)) { reason = "Native goods-yard records are unavailable."; return false; }
            status = state.PrepareStockpilePlayerExchange(good.Key, sequence, player, quantityDelta, goldDelta, sectors,
                out NativeStorageState.PreparedStockpileChange prepared, out reason);
            return FinishStockpileExchange(world, player, goldDelta, prepared, ref status, ref reason);
        }

        private bool StockpileExchangeContext(NativeStockpileGood good, out object world, out string reason)
        {
            world = null;
            if (!OwnsStockpile(good)) { reason = "The exact registered stockpile good is unavailable."; return false; }
            if (!StockpileSingleWorld(out reason)) return false;
            if (productionSave != null) { reason = "A production save checkpoint is frozen."; return false; }
            if (NativeStorageNativeRuntime.B6100Depth != 0)
            { reason = "Stockpile exchanges cannot run inside a native add-goods Pre/Original/Post chain."; return false; }
            if (!StockpileReady(out reason)) return false;
            return Context(true, out world, out reason) && EnsureWorld(out world, out reason);
        }

        private bool FinishStockpileExchange(object world, int player, int goldDelta, NativeStorageState.PreparedStockpileChange prepared,
            ref GoodsTransactionStatus status, ref string reason)
        {
            if (status == GoodsTransactionStatus.AlreadyApplied) { prepared?.Dispose(); return ReferenceEquals(world, MissionLifecycleService.NativeWorld); }
            if (status != GoodsTransactionStatus.Applied || prepared == null)
            {
                prepared?.Dispose();
                if (status == GoodsTransactionStatus.Applied) status = GoodsTransactionStatus.InvalidRequest;
                return false;
            }
            StockpileMarkerWrite[] writes = prepared.Writes;
            if (!exchanges.TryPublishStockpile(prepared, world, player, goldDelta, StockpileAccess, out status, out reason)) return false;
            // Outside the commit aperture, still under the engine monitor.
            if (writes.Length != 0) StockpileAccess.Refresh(writes);
            PublishCapacityDemand(state.HasRows);
            return true;
        }

        // ------------------------------------------------------------------ maintenance

        // Called from Reconcile after the pooled pass. Writes (repairs, releases of captured
        // markers) need mutation authority; without it the pass is skipped and left to the tick.
        private bool ReconcileStockpileClaims(NativeStorageState current, bool allowWrites, out NativeStorageState next, out string reason)
        {
            next = current; reason = string.Empty;
            if (!current.HasStockpileClaims) return true;
            if (!current.ReconcileStockpile(ReadStockpileProbe, out NativeStorageState candidate, out StockpileMarkerWrite[] writes, out reason))
                return false;
            if (ReferenceEquals(candidate, current) && writes.Length == 0) return true;
            if (!allowWrites || StockpileMultiplayer) return true;
            if (writes.Length != 0)
            {
                // A sector that changed since its probe is left for the next pass; affected
                // claims keep refusing exchanges ("requires reconciliation") meanwhile.
                if (!StockpileAccess.TryValidate(writes, out _)) return true;
                StockpileAccess.Store(writes);
                StockpileAccess.Refresh(writes);
            }
            next = candidate; return true;
        }

        private StockpileProbe ReadStockpileProbe(int slot) =>
            StockpileAccess.TryRead(slot, out StockpileProbe probe) ? probe : default;

        // World activation (EnsureWorld) for a world that stores or registers stockpile data.
        // Single player and editor only: a multiplayer world never plans or writes markers.
        private bool TryActivateStockpile(bool absent, NativeStorageState candidate, out NativeStorageState activated,
            out StockpileMarkerWrite[] writes, out string reason)
        {
            activated = candidate; writes = Array.Empty<StockpileMarkerWrite>(); reason = string.Empty;
            if (!StockpileRegistered && !candidate.HasStockpileData) return true;
            // Multiplayer plans and writes no marker (orphans stay as they are). Saved claims
            // cannot follow a resync, so such a world keeps its record passive (blocked).
            if (StockpileMultiplayer)
                return !candidate.HasStockpileClaims ||
                    Block(reason = "A multiplayer world cannot activate stockpile-sector claims (single-player and editor only).");
            StockpileLoadKind kind = absent ? StockpileLoadKind.Absent : StockpileLoadKind.Restored;
            if (!NativeStorageState.TryPlanStockpileActivation(kind, candidate, ReadStockpileProbe, out StockpileActivation plan, out reason))
                return false;
            if (plan.Blocked) { reason = "The stockpile record is blocked."; return false; }
            if (plan.Writes.Length != 0 && !StockpileAccess.TryValidate(plan.Writes, out reason)) return false;
            if (plan.Lost != 0 || plan.Released != 0 || plan.Reapplied != 0)
                try
                {
                    NativeApiLog.Info(ApiSharedRuntime.ProcessInstance.Logger, "Native stockpile activation: bound " + plan.Bound +
                        ", re-applied " + plan.Reapplied + ", lost " + plan.Lost + ", orphan markers released " + plan.Released + ".");
                }
                catch { }
            activated = plan.Candidate; writes = plan.Writes; return true;
        }
    }
}
