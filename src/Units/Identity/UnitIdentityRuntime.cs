using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.Multiplayer;
using APIShared.Savegames;
using APIShared.Simulation;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units
{
    // One process-owned adapter. No native hook: lifecycle, native ticks and versioned archives already
    // have shared owners. Writes use the actual engine monitor; snapshots contain no native pointers.
    internal sealed unsafe class UnitIdentityRuntime
    {
        internal static readonly UnitIdentityRuntime Instance = new UnitIdentityRuntime();
        private const string RecordId = "APIShared.UnitIdentities.v1";
        private object engine;
        private UnitIdentityRegistry registry;
        private volatile bool ready;
        private volatile UnitIdentityRepairMode loadMode;
        private bool Blocked => loadMode != UnitIdentityRepairMode.Active;
        private bool attempted, resyncRegistered;
        private string failure;
        private IMissionLifecycleCapability missions;
        private readonly UnitIdentityLifetime lifetime = new UnitIdentityLifetime();
        private UnitIdentityRuntime() { }
        // Every registration of every owner, in registration order; replaced whole, never mutated (UnitCatalog).
        private UnitCatalogEntry[] catalog = Array.Empty<UnitCatalogEntry>();
        internal UnitCatalogEntry[] Catalog => Volatile.Read(ref catalog);

        internal void RegisterResync()
        {
            // Register the shared fence even when a particular party has no variants.
            resyncRegistered = MultiplayerResync.TryRegister(APISharedPlugin.PluginGuid, RecordId, 1,
                UnitIdentityRegistry.MaximumRepairBytes, CaptureRepair, PrepareRepair, CommitRepair, out string reason);
            if (!resyncRegistered)
                throw new InvalidOperationException("Unit identity repair data is unavailable: " + reason);
        }

        internal bool Register(string owner, string id, int nativeType, out UnitVariantRegistration registration, out string reason)
        {
            registration = null;
            if (!UnitIdentityRegistry.ValidText(owner) || !UnitIdentityRegistry.ValidText(id) || nativeType < 0 || nativeType > ushort.MaxValue)
            { reason = "Owner and variant IDs need 1–128 nonblank characters and a carrier in 0–65535."; return false; }
            if (!UnityMainThreadDispatch.IsMainThread)
            { reason = "Register troop variants on the initialized Unity startup thread."; return false; }
            if (!EnsureReady(out reason)) return false;
            lock (engine)
            {
                if (MissionLifecycleService.NativeWorld != null || missions.Current != null)
                { reason = "Register variants before the first world that uses them is loaded."; return false; }
                if (!registry.Register(owner, id, nativeType, out var definition, out reason)) return false;
                registration = new UnitVariantRegistration(this, definition);
                var entries = new UnitCatalogEntry[catalog.Length + 1];
                Array.Copy(catalog, entries, catalog.Length);
                entries[catalog.Length] = new UnitCatalogEntry(owner, id, nativeType);
                Volatile.Write(ref catalog, entries);
                return true;
            }
        }

        private bool EnsureReady(out string reason)
        {
            if (ready) { reason = string.Empty; return true; }
            if (attempted) { reason = failure; return false; }
            if (ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
            { reason = "Register troop variants after APIShared native readiness."; return false; }
            attempted = true;
            try
            {
                if (ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
                    throw new InvalidOperationException("Register troop variants after APIShared native readiness.");
                engine = EngineMonitor.Current ?? throw new InvalidOperationException("The engine monitor is unavailable.");
                // New native read: the peasant's pending carrier, audited against the SE packed unit view.
                // The public checked-slot boundary and Vanilla death predicate validate the other reads.
                if (Marshal.SizeOf(typeof(GameUnit)) != 1168 ||
                    Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_TransformIntoUnitOfType)).ToInt32() != 710 ||
                    typeof(GameUnit).GetField(nameof(GameUnit.r_TransformIntoUnitOfType))?.FieldType != typeof(eChimps))
                    throw new InvalidOperationException("The pending recruitment carrier layout is unsupported.");
                registry = new UnitIdentityRegistry(Read, () => MissionLifecycleService.NativeWorld, CanMutate,
                    (int)eChimps.CHIMP_TYPE_PEASANT, () => MissionLifecycleService.NativeWorld?.Mission ?? 0);
                if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out missions, out var diagnostic))
                    throw new InvalidOperationException("Unit identities need mission lifecycle: " + diagnostic?.Reason);
                if (MissionLifecycleService.NativeWorld != null || missions.Current != null)
                    throw new InvalidOperationException("Unit identity persistence must register before loading its first world.");
                var record = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, RecordId, 1, 1,
                    new[] { "marks" }, Capture, Loaded)
                { Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true, Prepared = Prepare };
                if (!VersionedSaveData.TryRegister(record, out _, out string error)) throw new InvalidOperationException(error);
                if (!missions.TryRegisterObserver("unit-identities/lifetime", Started, Ended, Initializing, out diagnostic))
                    throw new InvalidOperationException("Unit identity lifecycle failed: " + diagnostic?.Reason);
                if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "unit-identities/reconcile", Tick, out error, -1000))
                    throw new InvalidOperationException(error);
                ready = true; reason = string.Empty; return true;
            }
            catch (Exception error)
            {
                reason = failure = error.Message;
                RuntimeHealth.Failure(ApiSharedRuntime.ProcessInstance.Logger, "unit-identities/startup", true,
                    "Shared unit identities are unavailable: " + error);
                return false;
            }
        }

        private bool CanMutate()
        {
            if (!ready || Blocked) return false;
            var clock = MissionLifecycleService.NativeClock;
            if (clock?.Context.Mode.IsRealMultiplayer == true && !resyncRegistered) return false;
            // A Chore already selected beside Chore54 can still complete its
            // acquisition under the engine monitor. Late capture includes its mark.
            return UnitIdentityRegistry.AllowsMutation(Monitor.IsEntered(engine),
                clock != null && clock.Context.Mode.Kind != GameModes.GameModeKind.Unknown,
                clock?.Context.Mode.IsRealMultiplayer == true,
                SimulationMutationScope.IsTickActive, SimulationMutationScope.IsAuthenticatedChore,
                MultiplayerResyncEvents.IsInProgress);
        }
        // APIShared marks on the owner's behalf (AI recruitment from lord files): the carrier must match the registration.
        internal bool TryMarkAs(string owner, string id, int carrier, int slot, uint globalId, out string reason)
        {
            if (!ready || Blocked) { reason = "Unit identities are not ready."; return false; }
            UnitVariantDefinition definition;
            lock (engine) { if (!registry.TryGetDefinition(owner, id, out definition)) { reason = "Variant not registered."; return false; } }
            if (definition.NativeType != carrier) { reason = "The recruit's type is not the variant's carrier."; return false; }
            return Mark(definition, slot, globalId, out reason);
        }
        internal bool Mark(UnitVariantDefinition definition, int slot, uint globalId, out string reason)
        {
            if (!registry.Mark(definition, slot, globalId, out reason)) return false;
            RefreshVariantMember(slot, globalId);
            return true;
        }
        internal UnitIdentityAcquisitionResult MarkAfter(UnitVariantDefinition definition, UnitIdentityAcquisition acquire, out string reason)
        {
            if (acquire == null) throw new ArgumentNullException(nameof(acquire));
            int acquiredSlot = 0;
            uint acquiredIdentity = 0;
            var result = registry.MarkAfter(definition, (out int slot, out uint globalId, out string error) =>
            {
                bool acquired = acquire(out slot, out globalId, out error);
                acquiredSlot = slot;
                acquiredIdentity = globalId;
                return acquired;
            }, out reason);
            if (result == UnitIdentityAcquisitionResult.Marked) RefreshVariantMember(acquiredSlot, acquiredIdentity);
            return result;
        }
        internal bool Unmark(UnitVariantDefinition definition, int slot, uint globalId, out string reason)
        {
            if (!registry.Unmark(definition, slot, globalId, out reason)) return false;
            RefreshVariantMember(slot, globalId);
            return true;
        }
        private void RefreshVariantMember(int slot, uint globalId)
        {
            UnitVariantValues values = TryGetAny(slot, globalId, out var identity)
                ? UnitVariantValuesRuntime.Row(identity.OwnerGuid, identity.VariantId) : null;
            UnitVariantPathNative.UpdateMember(slot, globalId, identity, values);
            UnitVariantRangeNative.UpdateMember(slot, globalId, identity, values);
        }

        private static void RefreshVariantTables()
        {
            UnitVariantPathNative.Refresh();
            UnitVariantRangeNative.Refresh();
        }
        internal bool IsCurrentWorldReady => ready && !Blocked && registry.IsCurrentWorldReady && !Blocked;
        internal bool TryGet(string owner, int slot, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            return ready && !Blocked && registry.TryGet(owner, slot, globalId, out identity);
        }
        internal bool TryGetLive(string owner, int slot, uint globalId, out UnitIdentitySnapshot identity)
        {
            identity = default;
            return ready && !Blocked &&
                AdmitsLiveRead(Monitor.IsEntered(engine), MultiplayerResyncEvents.IsInProgress, SimulationMutationScope.IsAuthenticatedChore) &&
                registry.TryGetLive(owner, slot, globalId, out identity);
        }
        // During a multiplayer repair only an authenticated Chore may read live marks, besides holding the engine monitor.
        internal static bool AdmitsLiveRead(bool holdsMonitor, bool resyncInProgress, bool authenticatedChore) =>
            holdsMonitor && (!resyncInProgress || authenticatedChore);
        internal IReadOnlyList<UnitIdentitySnapshot> Members(UnitVariantDefinition definition) => registry.Members(definition);
        // Published members of a variant by key (snapshot of the current world); empty when unknown or not ready.
        internal IReadOnlyList<UnitIdentitySnapshot> Members(string owner, string id)
        {
            if (!ready || Blocked) return Array.Empty<UnitIdentitySnapshot>();
            UnitVariantDefinition definition;
            lock (engine) { if (!registry.TryGetDefinition(owner, id, out definition)) return Array.Empty<UnitIdentitySnapshot>(); }
            return registry.Members(definition);
        }
        // Any owner's mark (UnitCatalog): the same read path; the registry treats a null owner as "every owner".
        internal bool TryGetAny(int slot, uint globalId, out UnitIdentitySnapshot identity) =>
            TryGet(null, slot, globalId, out identity);

        internal bool TryGetLiveAny(int slot, uint globalId, out UnitIdentitySnapshot identity) =>
            TryGetLive(null, slot, globalId, out identity);
        private static UnitIdentityProbe Read(int slot)
        {
            if (!UnitAccess.TryGetById(slot, out GameUnit* unit, out _) || unit == null) return default;
            return new UnitIdentityProbe { Alive = UnitAccess.IsReallyAlive(unit), Transient = IsTransient(unit), GlobalId = unit->r_GlobalId,
                NativeType = (int)unit->r_UnitChimp, TransformType = (int)unit->r_TransformIntoUnitOfType };
        }
        // NeedsInit and the two unnamed states 4 and 5 (seen while a recruit turns from peasant into its carrier); never a unit that
        // was killed, is deleted (MarkedForDeletion) or gone (None).
        private static bool IsTransient(GameUnit* unit)
        {
            int state = (int)unit->r_AliveState;
            return unit->r_IsKilledByProjectile == 0 && (state == (int)AliveState.NeedsInit || state == 4 || state == 5);
        }
        private void Tick(int ignored)
        {
            if (!ready || Blocked || MultiplayerResyncEvents.IsInProgress || !Monitor.IsEntered(engine)) return;
            registry.Reconcile();
        }
        private bool Capture(VersionedSaveWriter writer)
        {
            if (!ready || Blocked) return false;
            lock (engine)
            {
                // A load may have changed admission while this save waited for the monitor.
                if (!ready || Blocked || MultiplayerResyncEvents.IsInProgress) return false;
                // A save must not capture an old world's marks during a replacement load.
                object expected = MissionLifecycleService.NativeWorld;
                if (expected == null) return false;
                byte[] bytes = registry.Capture();
                if (bytes == null || !ReferenceEquals(expected, MissionLifecycleService.NativeWorld) || Blocked) return false;
                writer.Write("marks", bytes); return true;
            }
        }

        private byte[] CaptureRepair()
        {
            if (!ready) return Array.Empty<byte>();
            RequireRepairBoundary();
            UnitIdentityRepairMode mode = loadMode;
            // Preserve each peer's opaque archive. A dormant service has no live
            // marks to repair and only needs its counterpart to confirm the same mode.
            return mode == UnitIdentityRepairMode.Active ? registry.CaptureRepair() : new[] { (byte)mode };
        }

        private UnitIdentityRegistry.PreparedRepair PrepareRepair(ReadOnlyMemory<byte> host)
        {
            bool initialized = ready;
            if (initialized) RequireRepairBoundary();
            if (!UnitIdentityRegistry.RepairHasActiveLedger(initialized ? loadMode : UnitIdentityRepairMode.Unregistered, host.Span))
                return null;
            return registry.PrepareRepair(host.ToArray());
        }

        private void RequireRepairBoundary()
        {
            if (!MultiplayerResyncEvents.IsInProgress || !Monitor.IsEntered(engine))
                throw new InvalidOperationException("Unit identity repair requires the engine repair boundary.");
        }

        private void CommitRepair(UnitIdentityRegistry.PreparedRepair prepared)
        {
            if (prepared != null) { registry.CommitRepair(prepared); RefreshVariantTables(); }
        }

        private void Prepare(VersionedSaveLoad load)
        {
            lock (engine)
            {
                loadMode = UnitIdentityRepairMode.Active; registry.Clear();
                lifetime.Prepared(MissionLifecycleService.ActiveContext?.SessionId ?? 0);
                if (load.Status == VersionedSaveLoadStatus.NoRecord || load.Status == VersionedSaveLoadStatus.OutOfScope)
                { registry.StageRestore(Array.Empty<UnitIdentityRow>(), lifetime.PreparedSession); return; }
                if (load.Status != VersionedSaveLoadStatus.Restored)
                {
                    loadMode = load.Status == VersionedSaveLoadStatus.TooNew ?
                        UnitIdentityRepairMode.TooNew : UnitIdentityRepairMode.Unreadable;
                    return;
                }
                try
                {
                    if (!load.Entries.TryGetValue("marks", out var bytes)) throw new InvalidDataException("Identity record lacks marks.");
                    registry.StageRestore(UnitIdentityRegistry.Decode(bytes), lifetime.PreparedSession);
                }
                catch { loadMode = UnitIdentityRepairMode.Unreadable; throw; } // Keep the unreadable original.
            }
        }
        private void Loaded(VersionedSaveLoad load)
        {
            // The ordinary archive Post can precede native-world publication. NativeLoaded/Start
            // applies the decoded candidates; no live world is read during Prepared.
            if (Blocked && load.Status == VersionedSaveLoadStatus.Restored)
                throw new InvalidDataException("Shared unit identities could not decode; original bytes are preserved.");
        }
        private void Initializing(MissionLifecycleNotification notification)
        {
            if (notification.IsReplay) return;
            lock (engine)
            {
                long active = MissionLifecycleService.ActiveContext?.SessionId ?? 0;
                if (notification.Phase == MissionInitializationPhase.BeforeLoad &&
                    lifetime.ClearBeforeLoad(notification.Context.SessionId, active, MissionLifecycleService.NativeWorld != null))
                { registry.Clear(); lifetime.Clear(); loadMode = UnitIdentityRepairMode.Active; }
                else if (notification.Phase == MissionInitializationPhase.NativeLoaded) ApplyPrepared(notification);
            }
        }
        private void Started(MissionLifecycleNotification notification) { if (!notification.IsReplay) ApplyPrepared(notification); }
        private void Ended(MissionLifecycleNotification notification)
        {
            if (notification.IsReplay) return;
            lock (engine)
                if (lifetime.ClearEnded(notification.Context.SessionId, MissionLifecycleService.ActiveContext?.SessionId ?? 0))
                { registry.Clear(); lifetime.Clear(); loadMode = UnitIdentityRepairMode.Active; }
        }
        private void ApplyPrepared(MissionLifecycleNotification notification)
        {
            lock (engine)
            {
                if (!ready || Blocked || !UnitIdentityLifetime.CanApply(notification.Context.SessionId,
                    MissionLifecycleService.ActiveContext?.SessionId ?? 0, MissionLifecycleService.NativeWorld?.Mission ?? 0)) return;
                if (registry.ApplyPrepared()) RefreshVariantTables();
            }
        }
    }
}
