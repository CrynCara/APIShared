using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using APIShared.Goods;
using APIShared.Internal;
using APIShared.Savegames;
using APIShared.Simulation;

namespace APIShared.Economy
{
    // Single owner for physical virtual rows, their private ledger and matching archive entries.
    // All mutations/capture serialize through the actual engine monitor. Native callbacks only
    // read exact published claims; cold restoration runs at a protected matching-world boundary.
    internal sealed unsafe partial class NativeStorageRuntime
    {
        internal static readonly NativeStorageRuntime Instance = new NativeStorageRuntime();
        private readonly Dictionary<CustomGoodId, NativeStoredGood> registered = new Dictionary<CustomGoodId, NativeStoredGood>();
        private NativeStoredGood[] registeredHandles = Array.Empty<NativeStoredGood>();
        private readonly List<NativeStorageGoodRegistration> definitions = new List<NativeStorageGoodRegistration>();
        private readonly Func<int, NativeStorageProbe> readProbe;
        private readonly NativeStorageExchangeEngine exchanges;
        private readonly NativeStorageDeliveryEngine deliveries;
        private readonly Action<bool> publishNativeCapacityDemand;
        internal delegate bool NativeCapacitySetup(out string reason);
        internal delegate bool CapacityTickRegistration(Action<int> callback, out string reason);
        private readonly Func<bool> privateArmoryStartupReady;
        private readonly NativeCapacitySetup ensureNativeCapacity;
        private readonly Func<bool> nativeCapacityAvailable;
        private readonly CapacityTickRegistration registerCapacityTick;
        private bool nativeCapacityInstalled, capacityTickRegistered;
        private object engine, boundWorld;
        private NativeStorageState state;
        private NativeStorageState staged;
        private NativeStoragePreparedLoad preparedLoad;
        private long stagedSession => preparedLoad?.MissionSessionId ?? 0;
        private object blockedWorld;
        private volatile bool ready, blocked;
        private bool attempted;
        private string failure;
        private VersionedSavePreparedSource criticalPreparedSource;
        private bool criticalEnrollmentRequested;
        private bool preparedCreatedWorld;
        private VersionedSavePreparedOrigin preparedStorageOrigin;
        private VersionedSaveCriticalCreatedWorldOrigin preparedCreatedOrigin;
        private volatile bool unreadyArchiveSaveDemand;
        // Even a store with no remaining rows can still hold durable transaction receipts.
        internal bool HasUnreadyArchiveSaveDemand => unreadyArchiveSaveDemand || (ready && !CapacityReady);
        internal bool HasCriticalWriterEnrollment => (ready ||
            (RetirementPersistenceReady && retirementCriticalJoined)) && criticalPreparedSource != null;

        private NativeStorageRuntime() : this(NativeStorageNativeRuntime.UpdateDemand,
            () => WorkerProductionCriticalSaveRuntime.IsAvailable, IsPrivateArmoryStartupReady,
            NativeStorageNativeRuntime.EnsureInstalled, RegisterCapacityTick, () => NativeStorageNativeRuntime.IsInstalled,
            NativeStorageNativeRuntime.TryReserveCapacityPublication) { }

        // Controlled runtime fixtures replace only trusted process leaves. Public callers
        // cannot supply checkpoint authority; the process instance reads its real writer.
        internal NativeStorageRuntime(Action<bool> publishNativeCapacityDemand, Func<bool> retirementCheckpointAvailable,
            Func<bool> nativeCapacityAvailable = null)
            : this(publishNativeCapacityDemand, retirementCheckpointAvailable, IsPrivateArmoryStartupReady,
                NativeStorageNativeRuntime.EnsureInstalled, RegisterCapacityTick, nativeCapacityAvailable) { }

        internal NativeStorageRuntime(Action<bool> publishNativeCapacityDemand, Func<bool> retirementCheckpointAvailable,
            Func<bool> privateArmoryStartupReady, NativeCapacitySetup ensureNativeCapacity,
            CapacityTickRegistration registerCapacityTick, Func<bool> nativeCapacityAvailable = null,
            StockpileCapacityPublication.Reserve reserveExchangeCapacity = null)
        {
            this.retirementCheckpointAvailable = retirementCheckpointAvailable ?? throw new ArgumentNullException(nameof(retirementCheckpointAvailable));
            this.publishNativeCapacityDemand = publishNativeCapacityDemand ?? throw new ArgumentNullException(nameof(publishNativeCapacityDemand));
            this.privateArmoryStartupReady = privateArmoryStartupReady ?? throw new ArgumentNullException(nameof(privateArmoryStartupReady));
            this.ensureNativeCapacity = ensureNativeCapacity ?? throw new ArgumentNullException(nameof(ensureNativeCapacity));
            this.nativeCapacityAvailable = nativeCapacityAvailable ?? (() => true);
            this.registerCapacityTick = registerCapacityTick ?? throw new ArgumentNullException(nameof(registerCapacityTick));
            readProbe = ReadProbe;
            exchanges = new NativeStorageExchangeEngine(GoodsWalletNative.Instance, reserveExchangeCapacity);
            deliveries = new NativeStorageDeliveryEngine(GoodsWalletNative.Instance);
        }
        private bool CapacityReady => ready && nativeCapacityAvailable();
        private const string CapacityUnavailable = "The shared SE stockpile adapter no longer provides native storage capacity protection.";

        internal bool IsCurrentWorldReady
        {
            get
            {
                if (!CapacityReady || blocked || HasPendingImports) return false;
                object current = MissionLifecycleService.NativeWorld;
                if (current == null || !ReferenceEquals(current, Volatile.Read(ref boundWorld))) return false;
                if (criticalEnrollmentRequested || criticalPreparedSource != null)
                {
                    var clock = MissionLifecycleService.NativeClock;
                    if (clock == null || clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown ||
                        clock.Context.Mode.IsRealMultiplayer || !ReferenceEquals(clock.World, current)) return false;
                }
                return ReferenceEquals(current, MissionLifecycleService.NativeWorld);
            }
        }

        internal bool TryRegister(string owner, string localId, NativeStoragePool pool, out NativeStoredGood good, out string reason)
        {
            good = null;
            if (!UnityMainThreadDispatch.IsMainThread || ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
            { reason = "Register storage goods during initialized Unity startup."; return false; }
            CustomGoodId key;
            try { key = new CustomGoodId(owner, localId); }
            catch (ArgumentException error) { reason = error.Message; return false; }
            StoragePool kind = (StoragePool)pool;
            if (!NativeStorageState.ValidKind(kind)) { reason = "Only audited Armory and Granary pools are supported."; return false; }
            if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
            { reason = "Storage goods must register before loading a world."; return false; }
            if (registered.ContainsKey(key) || retirements.ContainsKey(key)) { reason = "This owner already registered the active/retiring storage good."; return false; }
            if (registered.Count >= NativeStorageState.MaximumGoods) { reason = "The storage catalog is full."; return false; }
            if (!EnsureInitialized(out reason)) return false;
            lock (engine)
            {
                if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
                { reason = "A world started during storage registration."; return false; }
                if (!TryAdmitActiveStorageCatalogSlot(out reason)) return false;
                // Allocate both process-owned handles before publishing their registration.
                var handle = new NativeStoredGood(key, kind);
                var published = registeredHandles;
                var nextHandles = new NativeStoredGood[published.Length + 1];
                Array.Copy(published, nextHandles, published.Length);
                nextHandles[published.Length] = handle;
                definitions.Add(new NativeStorageGoodRegistration(key, kind));
                try { registered.Add(key, handle); }
                catch { definitions.RemoveAt(definitions.Count - 1); throw; }
                Volatile.Write(ref registeredHandles, nextHandles);
                good = handle; reason = string.Empty; return true;
            }
        }

        // Public enrollment first validates a metadata-only plan. The native
        // mode request is assigned only after that exact plan commits, so false
        // cannot change a later ordinary reader2 registration into protected3.
        internal bool TryRequestCriticalSaveEnrollment(out string reason)
        {
            if (!CanRequestCriticalSaveEnrollment(out reason)) return false;
            CommitCriticalSaveEnrollmentRequest(); return true;
        }

        internal bool CanRequestCriticalSaveEnrollment(out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
            { reason = "Request protected storage during initialized Unity startup."; return false; }
            if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null ||
                (!criticalEnrollmentRequested && (attempted || ready || persistenceReady || registeredHandles.Length != 0 || stockpileHandles.Length != 0)) ||
                (criticalEnrollmentRequested && attempted && !HasCriticalWriterEnrollment))
            { reason = "Request protection before the first storage registration or world."; return false; }
            if (!WorkerProductionCriticalSaveRuntime.IsAvailable)
            { reason = "The qualified critical writer is unavailable."; return false; }
            reason = string.Empty; return true;
        }

        internal void CommitCriticalSaveEnrollmentRequest() => criticalEnrollmentRequested = true;

        // The normal startup path uses this exact descriptor. Keeping the legacy
        // descriptor at reader2 also makes protected3 archives TooNew/passive in
        // an unenrolled runtime rather than silently dropping their known marker.
        // A stores entry with the stockpile section is record 4/4 (#196): reader 2 and the
        // protected reader 3 report it TooNew and keep its bytes. The ordinary descriptor
        // reads 1..4 but still treats protected3 as not readable (TooNew/passive), exactly
        // as the former reader2 descriptor did.
        // The protected descriptor reads 1..3 and 5 (protected with the stockpile section). An
        // ordinary 4/4 record carries no cohort marker, so it stays TooNew/passive there.
        internal VersionedSaveDataRegistration CreateSaveRegistration(bool critical) =>
            new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, NativeStorageProductionSave.RecordIdentifier,
                critical ? NativeStorageState.ProtectedStockpileRecordVersion : NativeStorageState.StockpileRecordVersion, 1,
                critical ? new[] { "ledger", "stores", NativeStorageProductionSave.CriticalMarkerEntry } : new[] { "ledger", "stores" }, Capture, Loaded)
            { Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true, Prepared = Prepare,
              PassiveVersions = new[] { critical ? NativeStorageState.StockpileRecordVersion : NativeStorageState.ProtectedRecordVersion } };

        private bool EnsureInitialized(out string reason)
        {
            if (ready)
            {
                bool available = CapacityReady;
                reason = available ? string.Empty : CapacityUnavailable;
                return available;
            }
            if (privateArmoryStartupInProgress) { reason = "Private Armory capacity startup is in progress."; return false; }
            if (retirementStartupFailed) { reason = failure ?? "Retirement persistence startup failed; do not promote a partial source."; return false; }
            if (attempted) { reason = failure ?? "Native storage capacity startup did not complete."; return false; }
            // Keep established retirement persistence until active capacity and its tick complete.
            attempted = true;
            try
            {
                engine = GoodsWalletNative.Instance.EngineMonitor ?? throw new InvalidOperationException("The wallet/engine boundary is unavailable.");
                if (!GoodsWalletNative.Instance.IsReady) throw new InvalidOperationException("The checked native wallet is unavailable.");
                if (!EnsureCapacityInstallation(out reason)) throw new InvalidOperationException(reason);
                InitializePersistence();
                if (!EnsureCapacityTick(out reason)) throw new InvalidOperationException(reason);
                PublishCapacityDemand(false);
                // Joining adds permanent demand: publish it only after every other
                // fallible startup operation. Tick remains inert until ready=true.
                if (criticalEnrollmentRequested && !retirementCriticalJoined && !VersionedSaveDataRuntime.TryJoinCriticalWriterCohort(criticalPreparedSource, NativeStorageProductionSave.CriticalMarkerEntry, 3, out reason))
                    throw new InvalidOperationException(reason);
                retirementOnlyStartup = false;
                ready = true; reason = string.Empty; return true;
            }
            catch (Exception error)
            {
                failure = reason = error.Message;
                RuntimeHealth.Failure(ApiSharedRuntime.ProcessInstance.Logger, "native-storage/startup", true,
                    "Native storage unavailable; no stored-good registrations were published: " + error);
                return false;
            }
        }

        private static bool RegisterCapacityTick(Action<int> callback, out string reason) =>
            SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "native-storage/reconcile", callback, out reason, -1000);

        private bool EnsureCapacityInstallation(out string reason)
        {
            if (nativeCapacityInstalled)
            {
                bool available = nativeCapacityAvailable();
                reason = available ? string.Empty : CapacityUnavailable;
                return available;
            }
            NativeStorageState.WarmPublication();
            if (!ensureNativeCapacity(out reason)) return false;
            nativeCapacityInstalled = true;
            return true;
        }

        private bool EnsureCapacityTick(out string reason)
        {
            if (capacityTickRegistered) { reason = string.Empty; return true; }
            if (!registerCapacityTick(Tick, out reason)) return false;
            capacityTickRegistered = true;
            return true;
        }

        private bool Context(bool mutation, out object world, out string reason)
        {
            world = null;
            if (!ready) { reason = failure ?? "Native storage is unavailable."; return false; }
            if (!CapacityReady) { reason = CapacityUnavailable; return false; }
            if (engine == null || !Monitor.IsEntered(engine)) { reason = "The caller must hold the actual engine monitor."; return false; }
            var clock = MissionLifecycleService.NativeClock;
            if (clock == null || clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown)
            { reason = "No confirmed known native world is available."; return false; }
            if (mutation && !GoodsWalletNative.Instance.HasAuthorityContext)
            { reason = "Multiplayer mutation requires a native tick or authenticated Chore boundary."; return false; }
            world = clock.World;
            if (world == null || !ReferenceEquals(world, MissionLifecycleService.NativeWorld))
            { reason = "The current native world changed."; return false; }
            reason = string.Empty; return true;
        }

        // Archive Prepared is synchronous but lifecycle observer delivery may be queued by nested
        // loads. Bind only the staged session matching the exact currently published world; no stale
        // BeforeLoad/End callback is allowed to clear a replacement's state.
        private bool EnsureWorld(out object world, out string reason)
        {
            if (!Context(false, out world, out reason)) return false;
            if (HasPendingImports)
            { reason = "The matching legacy storage imports must all commit before shared state activation."; return false; }
            var current = MissionLifecycleService.NativeWorld;
            var clock = MissionLifecycleService.NativeClock;
            if ((criticalEnrollmentRequested || criticalPreparedSource != null) &&
                (clock == null || clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown ||
                    clock.Context.Mode.IsRealMultiplayer || !ReferenceEquals(clock.World, world)))
            { reason = "Protected native storage activation requires its exact known single-player/editor world."; return false; }
            // Creating a blank editor map has no archive callback. Only that explicit native
            // operation may synthesize NoRecord; a missing callback on a loaded map/save must
            // never silently erase its unknown state, including after a previous blocked load.
            if (current != null && clock != null &&
                CanCreateWithoutArchive(stagedSession, current.Mission, clock.Context.StartKind) &&
                (!blocked || !ReferenceEquals(current, blockedWorld)) &&
                current.Mission == (MissionLifecycleService.ActiveContext?.SessionId ?? 0))
            {
                var empty = CreateEmpty();
                var elected = Volatile.Read(ref privateArmoryCapacityOwner);
                if (elected != null && !empty.TryRegisterDormantArmory(elected.Retirement.Good, out reason))
                    return Block(reason);
                preparedLoad = NativeStoragePreparedLoad.ForBlankWorld(empty, current.Mission);
                preparedCreatedWorld = true;
                staged = empty; blocked = false; blockedWorld = null; failure = null; passiveCargoRecord = false;
                preparedStorageOrigin = null; preparedCreatedOrigin = null;
                Volatile.Write(ref boundWorld, null);
            }
            if (criticalPreparedSource != null && !preparedCreatedWorld && saveHandle?.KeepsLoadedRecord == true)
                return Block(reason = "The original storage cohort record must remain passive.");
            if (blocked) { reason = failure ?? "The native-storage record is blocked."; return false; }
            if (ReferenceEquals(world, boundWorld) && state != null) return true;
            if (current == null || staged == null || stagedSession == 0 || stagedSession != current.Mission ||
                stagedSession != (MissionLifecycleService.ActiveContext?.SessionId ?? 0))
            { reason = "The matching storage archive is not prepared yet."; return false; }
            NativeStoragePreparedLoad prepared = preparedLoad;
            NativeStorageState pending = staged;
            VersionedSavePreparedOrigin archiveOrigin = preparedStorageOrigin;
            VersionedSaveCriticalCreatedWorldOrigin createdOrigin = preparedCreatedOrigin;
            if (!pending.Reconcile(readProbe, out NativeStorageState candidate, out reason)) return Block(reason);
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "World replacement interrupted storage activation."; return false; }
            if (preparedCreatedWorld && criticalPreparedSource != null && createdOrigin == null)
            {
                // Retain the token minted for this exact empty candidate. A later
                // metadata reset must not be repaired by recapturing a new token.
                if (!criticalPreparedSource.Registry.TryAuthorizeCriticalCreatedWorld(criticalPreparedSource, world,
                    current.Mission, out createdOrigin, out reason)) return false;
                preparedCreatedOrigin = createdOrigin;
            }
            if (criticalPreparedSource != null)
            {
                // Planned and validated before the lease; a refused lease leaves no marker behind.
                if (!TryActivateStockpile(prepared.Absent, candidate, out NativeStorageState activated,
                    out StockpileMarkerWrite[] markerWrites, out reason)) return false;
                if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "World replacement interrupted storage activation."; return false; }
                lock (importSync)
                {
                    if (HasPendingImports || !ReferenceEquals(preparedLoad, prepared) || !ReferenceEquals(staged, pending) ||
                        !ReferenceEquals(preparedStorageOrigin, archiveOrigin) || !ReferenceEquals(preparedCreatedOrigin, createdOrigin))
                    { reason = "The protected storage candidate or its retained origin changed."; return false; }
                    // The registry guard closes invalidation after validation and
                    // before publication. Only preallocated assignments run inside.
                    if (!criticalPreparedSource.Registry.TryAcquireCriticalWorldPublication(criticalPreparedSource,
                        archiveOrigin, createdOrigin, world, current.Mission, out var lease, out reason)) return false;
                    using (lease)
                    {
                        // Raw marker stores only: every address and value was validated above.
                        if (markerWrites.Length != 0) StockpileAccess.Store(markerWrites);
                        state = activated; Volatile.Write(ref boundWorld, world); staged = null;
                    }
                }
                if (markerWrites.Length != 0) StockpileAccess.Refresh(markerWrites);
                candidate = activated;
            }
            else
            {
                // Stockpile markers are bound (or re-applied/released) together with the world;
                // the raw stores run right before publication under the same monitor scope.
                if (!TryActivateStockpile(prepared.Absent, candidate, out NativeStorageState activated,
                    out StockpileMarkerWrite[] markerWrites, out reason)) return false;
                if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "World replacement interrupted storage activation."; return false; }
                if (markerWrites.Length != 0) StockpileAccess.Store(markerWrites);
                state = activated; Volatile.Write(ref boundWorld, world); staged = null;
                if (markerWrites.Length != 0) StockpileAccess.Refresh(markerWrites);
                candidate = activated;
            }
            prepared.ReleaseState();
            PublishCapacityDemand(candidate.HasRows);
            reason = string.Empty; return true;
        }

        internal static bool CanCreateWithoutArchive(long preparedSession, long currentSession, MissionStartKind kind) =>
            currentSession != 0 && preparedSession != currentSession && kind == MissionStartKind.EditorCreated;

        private NativeStorageState CreateEmpty()
        {
            var empty = new NativeStorageState();
            foreach (var entry in definitions)
                if (!empty.TryRegisterDefinition(entry, out string error)) throw new InvalidDataException(error);
            return empty;
        }

        private bool Block(string reason)
        {
            failure = reason; blocked = true;
            // Metadata refresh keeps this identity. Only a genuinely new explicit blank
            // world may recover without an archive; the same Ready world cannot erase a refusal.
            blockedWorld = MissionLifecycleService.NativeWorld;
            PublishCapacityDemand(true); // Unknown occupied storage cannot safely admit more goods.
            return false;
        }

        // All owned demand decisions and their native-DWORD publication share the
        // revocation gate. A late empty-stock result cannot undo a newer protected
        // load/unload barrier. The ordinary unenrolled path retains its exact input.
        private void PublishCapacityDemand(bool requested)
        {
            if (retirementOnlyStartup) return;
            if (!criticalEnrollmentRequested && criticalPreparedSource == null)
            { publishNativeCapacityDemand(requested); return; }
            lock (importSync)
                publishNativeCapacityDemand(requested || HasPendingImports || blocked ||
                    privateArmoryCapacityOwner != null || Volatile.Read(ref boundWorld) == null);
        }

        // No native occupancy is implied by cargo alone. Unbound protected state,
        // however, remains conservative until exact activation/import binds it.
        internal void RefreshImportPublicationDemand() => PublishCapacityDemand(HasPendingImports || blocked || state?.HasRows == true);

        private static NativeStorageProbe ReadProbe(int slot) =>
            NativeStorageNativeRuntime.TryRead(slot, out NativeStorageProbe probe) ? probe : default;

        internal bool TryObserve(int slot, out NativeStorageSnapshot snapshot, out string reason)
        {
            snapshot = default;
            if (!EnsureWorld(out object world, out reason)) return false;
            if (!NativeStorageNativeRuntime.TryRead(slot, out NativeStorageProbe probe) || !probe.IsLive)
            { reason = "The building is not an exact live supported storage."; return false; }
            if (!TryGetEffectiveOccupied(probe, world, out int occupied))
            { reason = "The exact elected Armory capacity still awaits a supported world selection."; return false; }
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "The native world changed during observation."; return false; }
            snapshot = new NativeStorageSnapshot(world, probe, occupied); reason = string.Empty; return true;
        }

        internal bool TryGetStock(CustomGoodId good, int player, out GoodsBalance balance, out string reason)
        {
            balance = default;
            if (!EnsureWorld(out _, out reason)) return false;
            if (!state.TryGetBalance(good, player, out balance)) { reason = "The good or player is unavailable."; return false; }
            reason = string.Empty; return true;
        }

        // At the raw boundary the new world is not yet bound. Read only the matching staged
        // archive and count only stock on unchanged live storage identities.
        internal bool TryPeekRestoredStock(CustomGoodId good, long missionSession, int player, out int quantity)
        {
            quantity = 0;
            if (!CapacityReady || blocked || HasPendingImports || engine == null || !Monitor.IsEntered(engine) ||
                missionSession <= 0 || missionSession != MissionLifecycleService.ExecutingSessionId ||
                stagedSession != missionSession || staged == null) return false;
            foreach (var row in staged.RowsForGood(good))
            {
                if (row.Player != player || row.Kind != StoragePool.Granary) continue;
                var probe = readProbe(row.Slot);
                if (probe.IsLive && probe.GlobalId == row.GlobalId && probe.PlayerId == player && probe.Kind == row.Kind)
                    quantity += row.Quantity;
            }
            return true;
        }

        internal ReadOnlySpan<NativeStorageState.Row> ObserveGoodRows(CustomGoodId good) =>
            EnsureWorld(out _, out _) ? state.RowsForGood(good) : default;

        internal bool TryGetQuantity(NativeStoredGood good, NativeStorageSnapshot expected, out int quantity, out string reason)
        {
            quantity = 0;
            // Registration handles are immutable/process-lived; the shared lookup reads their
            // published array and does not race the Unity startup dictionary.
            if (!IsRegistrationReady(good)) { reason = "The exact registered output handle is unavailable."; return false; }
            try
            {
                if (!EnsureWorld(out object world, out reason)) return false;
                if (!ReferenceEquals(expected.World, world)) { reason = "The storage observation belongs to another native world."; return false; }
                NativeStorageNativeRuntime.TryRead(expected.BuildingId, out NativeStorageProbe current);
                if (!TryReadQuantity(state, good.Key, world, blocked, expected, current, out quantity, out reason)) return false;
                if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) || blocked)
                { quantity = 0; reason = "The native world changed during quantity observation."; return false; }
                return true;
            }
            catch (Exception error)
            { quantity = 0; reason = "Storage quantity observation failed: " + error.Message; return false; }
        }

        // The production binding supplies a protected current native probe after EnsureWorld.
        // Kept value-only so lifetime/identity rejection can be tested without executing game code.
        internal static bool TryReadQuantity(NativeStorageState owner, CustomGoodId good, object world, bool blockedRecord,
            NativeStorageSnapshot expected, NativeStorageProbe current, out int quantity, out string reason)
        {
            quantity = 0;
            if (owner == null || world == null || blockedRecord)
            { reason = "The matching storage state is pending, blocked or unavailable."; return false; }
            if (!ReferenceEquals(expected.World, world)) { reason = "The storage observation belongs to another native world."; return false; }
            NativeStorageProbe prior = expected.Probe;
            if (!prior.IsLive || !current.IsLive || prior.Slot != current.Slot || prior.GlobalId != current.GlobalId ||
                prior.PlayerId != current.PlayerId || prior.Kind != current.Kind)
            { reason = "The observed storage was destroyed, reused, captured or retyped."; return false; }
            return owner.TryGetQuantity(good, current, out quantity, out reason);
        }
        internal bool TryGetSequence(string owner, out long sequence, out string reason)
        {
            sequence = 0;
            if (productionSave != null) { reason = "A production save checkpoint is frozen."; return false; }
            if (!Context(true, out _, out reason) || !EnsureWorld(out _, out reason) || !Reconcile(out reason)) return false;
            sequence = state.GetLastSequence(owner); reason = string.Empty; return true;
        }

        // Lock-free read for the native stockpile guards (AddGood admission, BD490 arrival). True
        // only for an exact published claim of the bound current world; it never binds a world.
        internal bool IsStockpileClaimed(int slot, uint globalId)
        {
            object world = Volatile.Read(ref boundWorld);
            NativeStorageState current = state;
            return world != null && current != null && ReferenceEquals(world, MissionLifecycleService.NativeWorld) &&
                current.IsStockpileClaimed(slot, globalId);
        }

        internal bool TryGetNativeOccupied(NativeStorageProbe probe, out int occupied)
        {
            occupied = 0;
            if (!EnsureWorld(out object world, out _)) return false;
            return TryGetEffectiveOccupied(probe, world, out occupied);
        }

        internal bool TryExchange(NativeStoredGood good, NativeStorageSnapshot expected, long sequence, int quantityDelta, int goldDelta,
            out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest;
            if (productionSave != null) { reason = "A production save checkpoint is frozen."; return false; }
            if (NativeStorageNativeRuntime.B6100Depth != 0)
            { reason = "Storage exchanges cannot change capacity inside a native add-goods Pre/Original/Post chain."; return false; }
            if (!Context(true, out object world, out reason) || !EnsureWorld(out world, out reason)) return false;
            if (!ReferenceEquals(expected.World, world)) { reason = "The storage observation belongs to another native world."; return false; }
            // Like batch retries, an existing receipt must be resolved before maintenance
            // can advance the sequence and evict it. First-time world binding stays above.
            if (exchanges.ProbeExchangeReceipt(state, good.Key, expected, sequence, quantityDelta, goldDelta, out var receipt, out reason))
            { status = receipt; return status == GoodsTransactionStatus.AlreadyApplied; }
            if (!Reconcile(out reason)) return false;
            NativeStorageNativeRuntime.TryRead(expected.BuildingId, out NativeStorageProbe current);
            var armory = ArmoryTransaction.Capture(this, world, expected.Probe.Kind);
            bool applied = exchanges.TryExchange(state, good.Key, expected, current, sequence, quantityDelta,
                goldDelta, readProbe, out status, out reason, armory);
            if (applied) PublishCapacityDemand(state.HasRows);
            return applied;
        }

        private bool Reconcile(out string reason) => Reconcile(true, out reason);

        private bool Reconcile(bool allowStockpileWrites, out string reason)
        {
            if (productionSave != null) { reason = "A production save checkpoint is frozen."; return false; }
            // A reentrant maintenance request cannot replace the state owned by an
            // in-flight commit. Refuse this overlap without faulting its world;
            // genuine probe failures still block after preparation is released.
            if (state.HasPreparedPublication) { reason = "An exchange is prepared."; return false; }
            object world = boundWorld;
            if (!state.Reconcile(readProbe, out NativeStorageState next, out reason)) return Block(reason);
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld)) { reason = "The native world changed during reconciliation."; return false; }
            // Stockpile repairs/releases are native stores: only with mutation authority, and
            // never from a save capture (which may run on the Extender's save thread).
            if (!ReconcileStockpileClaims(next, allowStockpileWrites && GoodsWalletNative.Instance.HasAuthorityContext,
                out next, out reason)) return Block(reason);
            state = next;
            PublishCapacityDemand(next.HasRows);
            return true;
        }

        private void Tick(int ignored)
        {
            if (productionSave != null) return;
            if (!ready || engine == null || !Monitor.IsEntered(engine) || !GoodsWalletNative.Instance.HasAuthorityContext) return;
            if (!EnsureWorld(out _, out _)) return;
            if (state.HasRows || state.HasStockpileClaims) Reconcile(out _);
        }

        private bool Capture(VersionedSaveWriter writer)
        {
            if (!ready && !RetirementPersistenceReady) return false;
            lock (engine)
            {
                if (retirementOnlyStartup) return CaptureRetirementOnly(writer);
                if (productionSave != null)
                {
                    if (!productionSave.Matches(state, MissionLifecycleService.NativeWorld) || blocked) return false;
                    productionSave.Write(writer); return true;
                }
                if (!EnsureWorld(out object world, out _)) return false;
                if (GoodsWalletNative.Instance.HasAuthorityContext && !Reconcile(false, out _)) return false;
                state.Capture(out byte[] ledger, out byte[] stores);
                if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) || blocked) return false;
                // Cargo history requires reader 2 and the stockpile section reader 4; untouched worlds
                // retain byte-identical v1 envelopes.
                if (state.RecordVersion > writer.CurrentVersion) return false;
                writer.UseVersion(state.RecordVersion, state.RecordVersion);
                writer.Write("ledger", ledger); writer.Write("stores", stores); return true;
            }
        }

        // A registered callback outlives partial startup failure. Only exact
        // causally associated absence proves there is no virtual occupancy to
        // protect; even readable legacy stores can contain saved physical rows.
        internal static bool FailedInitializationRequiresProtection(VersionedSaveLoad load, long executingSession) =>
            load == null || load.MissionSessionId <= 0 || load.MissionSessionId != executingSession ||
            (load.Status != VersionedSaveLoadStatus.NoRecord && load.Status != VersionedSaveLoadStatus.OutOfScope);

        private void Prepare(VersionedSaveLoad load)
        {
            lock (engine)
            {
                long executingSession = MissionLifecycleService.ExecutingSessionId;
                if (!ready && !RetirementPersistenceReady)
                {
                    bool protect = FailedInitializationRequiresProtection(load, executingSession);
                    // Same owned transition drives capacity protection and native
                    // save demand. Keep original bytes; never publish failed state.
                    unreadyArchiveSaveDemand = protect;
                    PublishCapacityDemand(protect);
                    throw new InvalidOperationException(failure ?? "Native storage startup has not completed; preserve the original archive.");
                }
                unreadyArchiveSaveDemand = false;
                blocked = false; blockedWorld = null; failure = null; staged = null; preparedCreatedWorld = false;
                preparedStorageOrigin = null; preparedCreatedOrigin = null;
                Volatile.Write(ref boundWorld, null);
                var originSource = RetirementSource;
                if (originSource != null &&
                    !originSource.TryGetCurrent(load, out preparedStorageOrigin, out string originReason))
                {
                    Block(originReason);
                    throw new InvalidOperationException(originReason);
                }
                PublishCapacityDemand(true);
                var prepared = new NativeStoragePreparedLoad();
                preparedLoad = prepared;
                try { prepared.Prepare(definitions, load, executingSession); }
                finally
                {
                    staged = prepared.State;
                    passiveCargoRecord = prepared.MayContainCargo;
                    if (prepared.Blocked) Block(prepared.Reason);
                }
            }
        }

        private void Loaded(VersionedSaveLoad load)
        {
            if (blocked && load.Status == VersionedSaveLoadStatus.Restored)
                throw new InvalidDataException("Storage restoration is blocked; preserve the original archive bytes.");
        }
    }
}
