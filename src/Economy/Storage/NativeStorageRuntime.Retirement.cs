using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Goods;
using APIShared.Internal;
using APIShared.Savegames;
using APIShared.Simulation;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private readonly Func<bool> retirementCheckpointAvailable;
        private readonly Dictionary<CustomGoodId, NativeStorageRetirement> retirements = new Dictionary<CustomGoodId, NativeStorageRetirement>();
        private bool persistenceReady, retirementOnlyStartup, retirementTracking, retirementStartupFailed, retirementCriticalJoined;
        private VersionedSavePreparedSource retirementPreparedSource;
        private bool RetirementPersistenceReady => retirementOnlyStartup && persistenceReady && retirementTracking &&
            !retirementStartupFailed && (!criticalEnrollmentRequested || retirementCriticalJoined);
        private VersionedSavePreparedSource RetirementSource => criticalPreparedSource ?? retirementPreparedSource;
        // The current world clears on unload, but a retirement declaration is startup-only.
        private static bool RetirementStartupWindowOpen => MissionLifecycleService.LastAttemptId == 0 &&
            MissionLifecycleService.NativeWorld == null && MissionLifecycleService.ActiveContext == null;

        internal bool TryRegisterRetirement(string owner, string localId, out NativeStorageRetirement retirement, out string reason)
        {
            retirement = null;
            if (!UnityMainThreadDispatch.IsMainThread || ApiSharedRuntime.ProcessInstance.State != NativeApiState.Ready)
            { reason = "Declare retirement during initialized Unity startup."; return false; }
            CustomGoodId key;
            try { key = new CustomGoodId(owner, localId); }
            catch (ArgumentException error) { reason = error.Message; return false; }
            if (!RetirementStartupWindowOpen)
            { reason = "Declare retirement before loading a world."; return false; }
            if (registered.ContainsKey(key) || retirements.ContainsKey(key))
            { reason = "This exact good already has an active or retirement registration."; return false; }
            if (retirements.Count >= NativeStorageState.MaximumGoods)
            { reason = "The retirement declaration bound is full."; return false; }
            if (retirementStartupFailed || (attempted && !ready))
            { reason = failure ?? "A partial capacity startup cannot become a retirement-only owner."; return false; }
            try
            {
                if (!persistenceReady)
                {
                    retirementOnlyStartup = true;
                    engine = GoodsWalletNative.Instance.EngineMonitor ?? throw new InvalidOperationException("The actual engine monitor is unavailable.");
                    if (!GoodsWalletNative.Instance.IsReady) throw new InvalidOperationException("The checked native wallet is unavailable.");
                    InitializePersistence();
                }
                if (!EnsureRetirementTracking(out reason))
                { retirementStartupFailed = true; failure = reason; return false; }
                if (criticalEnrollmentRequested && retirementOnlyStartup && !retirementCriticalJoined)
                {
                    if (!VersionedSaveDataRuntime.TryJoinCriticalWriterCohort(criticalPreparedSource,
                        NativeStorageProductionSave.CriticalMarkerEntry, 3, out reason))
                    { retirementStartupFailed = true; return false; }
                    retirementCriticalJoined = true;
                }
                var handle = new NativeStorageRetirement(this, key);
                lock (engine)
                {
                    if (!RetirementStartupWindowOpen)
                    { reason = "A world started during retirement registration."; return false; }
                    retirements.Add(key, handle);
                }
                retirement = handle; reason = string.Empty; return true;
            }
            catch (Exception error) { retirementStartupFailed = true; failure = reason = "Retirement startup failed: " + error.Message; return false; }
        }

        // Used by the original capacity startup at its original persistence position. Only
        // explicit retirement startup omits EnsureInstalled/tick; no fake good is registered.
        private void InitializePersistence()
        {
            if (persistenceReady) return;
            if (criticalEnrollmentRequested && !WorkerProductionCriticalSaveRuntime.IsAvailable)
                throw new InvalidOperationException("Protected native storage requires the available qualified critical writer.");
            if (!VersionedSaveData.TryRegister(CreateSaveRegistration(criticalEnrollmentRequested), out saveHandle, out string reason))
                throw new InvalidOperationException(reason);
            if (criticalEnrollmentRequested && !VersionedSaveDataRuntime.TryTrackPreparedSource(APISharedPlugin.PluginGuid,
                saveHandle, out criticalPreparedSource, out reason)) throw new InvalidOperationException(reason);
            if (criticalEnrollmentRequested && !VersionedSaveDataRuntime.TryObserveGeneration(ImportGenerationChanged, out reason))
                throw new InvalidOperationException(reason);
            persistenceReady = true;
        }

        private bool EnsureRetirementTracking(out string reason)
        {
            if (retirementTracking) { reason = string.Empty; return true; }
            if (RetirementSource == null && !VersionedSaveDataRuntime.TryTrackPreparedSource(APISharedPlugin.PluginGuid,
                saveHandle, out retirementPreparedSource, out reason)) return false;
            var source = RetirementSource;
            if (!source.Registry.TryTrackStorageRetirementCaptures(source, out reason)) return false;
            if (criticalPreparedSource == null && !VersionedSaveDataRuntime.TryObserveGeneration(ImportGenerationChanged, out reason)) return false;
            retirementTracking = true; reason = string.Empty; return true;
        }

        // Select, never activate/reconcile: a refused operation cannot debit any other owner.
        private bool RetirementContext(out object world, out NativeStorageState current, out string reason,
            NativeStorageImportPlan[] permittedPendingAbsence = null)
        {
            world = null; current = null;
            if ((!ready && !RetirementPersistenceReady) || !retirementTracking || RetirementSource == null ||
                engine == null || !Monitor.IsEntered(engine) || blocked || productionSave != null ||
                (HasPendingImports && !ReferenceEquals(pendingImports, permittedPendingAbsence)) ||
                NativeStorageNativeRuntime.B6100Depth != 0 || saveHandle == null || saveHandle.KeepsLoadedRecord)
            { reason = "Retirement requires the idle initialized engine owner and a readable source outside native add-goods/frozen saves."; return false; }
            var clock = MissionLifecycleService.NativeClock;
            if (clock == null || clock.Context.Mode.Kind == GameModes.GameModeKind.Unknown || clock.Context.Mode.IsRealMultiplayer ||
                clock.Context.SessionId <= 0 || clock.Context.SessionId != stagedSession ||
                (MissionLifecycleService.ActiveContext?.SessionId ?? 0) != stagedSession ||
                !ReferenceEquals(clock.World, MissionLifecycleService.NativeWorld))
            { reason = "The exact completed single-player/editor archive world is required."; return false; }
            world = clock.World;
            current = ReferenceEquals(world, Volatile.Read(ref boundWorld)) ? state : staged;
            if (world == null || current == null || preparedStorageOrigin == null || current.HasPreparedPublication)
            { reason = "No matching completed storage source is staged for this world."; return false; }
            if ((criticalEnrollmentRequested || current.HasCargoHistory) && !retirementCheckpointAvailable())
            { reason = "The retained protected/cargo state requires its available qualified checkpoint owner."; return false; }
            reason = string.Empty; return true;
        }

        internal bool TryPrepareRetirement(NativeStorageRetirement handle, out NativeStorageRetirementPlan plan, out string reason)
        {
            plan = null;
            if (!OwnsRetirement(handle) || !RetirementContext(out object world, out NativeStorageState before, out reason))
            { reason = "The exact declared retirement handle/current engine world is required."; return false; }
            var origin = preparedStorageOrigin; var prepared = preparedLoad;
            var source = RetirementSource;
            if (!source.Registry.TryAcquireStorageRetirementCommit(source, origin, world, stagedSession,
                criticalEnrollmentRequested, out var validation, out reason)) return false;
            validation.Dispose();
            bool known = false;
            foreach (var registration in before.GetRegistrations(false)) if (registration.Good.Equals(handle.Good)) { known = true; break; }
            NativeStorageState candidate = before; NativeStorageState.Row[] rows = Array.Empty<NativeStorageState.Row>();
            if (known && !before.TryRetire(handle.Good, out candidate, out rows, out reason)) return false;
            var preparedPlan = new NativeStorageRetirementPlan(handle, world, stagedSession, before, candidate, rows, origin, prepared);
            if (!ValidateRetirementPlan(preparedPlan, false, out reason)) return false;
            plan = preparedPlan; reason = string.Empty; return true;
        }

        internal bool TryCommitRetirement(NativeStorageRetirement handle, NativeStorageRetirementPlan plan,
            out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest;
            if (!OwnsRetirement(handle) || plan == null || !ReferenceEquals(plan.Handle, handle))
            { reason = "The plan belongs to another retirement capability."; return false; }
            lock (importSync)
            {
                if (!ValidateRetirementPlan(plan, plan.Committed, out reason)) return false;
                var source = RetirementSource;
                if (!source.Registry.TryAcquireStorageRetirementCommit(source, plan.Origin, plan.World,
                    plan.MissionSessionId, criticalEnrollmentRequested, out var lease, out reason)) return false;
                using (lease)
                {
                    if (plan.Committed) { status = GoodsTransactionStatus.AlreadyApplied; reason = string.Empty; return true; }
                    state = plan.Candidate; Volatile.Write(ref boundWorld, plan.World); staged = null; plan.Committed = true;
                }
                plan.Prepared.ReleaseState();
                PublishCapacityDemand(state.HasRows);
            }
            status = GoodsTransactionStatus.Applied; reason = string.Empty; return true;
        }

        private bool OwnsRetirement(NativeStorageRetirement handle) => engine != null && Monitor.IsEntered(engine) && handle != null && ReferenceEquals(handle.Runtime, this) &&
            retirements.TryGetValue(handle.Good, out var actual) && ReferenceEquals(handle, actual);

        private bool ValidateRetirementPlan(NativeStorageRetirementPlan plan, bool retry, out string reason)
        {
            if (!RetirementContext(out object world, out NativeStorageState current, out reason)) return false;
            if (!ReferenceEquals(world, plan.World) || stagedSession != plan.MissionSessionId ||
                !ReferenceEquals(preparedStorageOrigin, plan.Origin) || !ReferenceEquals(preparedLoad, plan.Prepared) ||
                !ReferenceEquals(current, retry ? plan.Candidate : plan.Before) ||
                (!retry && (!ReferenceEquals(current.PublicationIdentity, plan.Publication) || !ReferenceEquals(current.CargoPublicationIdentity, plan.CargoPublication))))
            { reason = "The prepared retirement source, world or storage publication changed."; return false; }
            if (retry)
            {
                if (!ReferenceEquals(current.PublicationIdentity, plan.CandidatePublication) ||
                    !ReferenceEquals(current.CargoPublicationIdentity, plan.CandidateCargoPublication))
                { reason = "The committed retirement result has since changed."; return false; }
                reason = string.Empty; return true;
            }
            foreach (var row in plan.Allocations)
            {
                NativeStorageProbe probe = readProbe(row.BuildingId);
                if (!probe.IsLive || probe.GlobalId != row.GlobalId || probe.PlayerId != row.PlayerId || probe.Kind != (StoragePool)row.Pool)
                { reason = "A target storage building was destroyed, reused, captured or retyped."; return false; }
            }
            // Probes are outside the registry lease; recheck metadata under that lease at commit.
            if (!RetirementContext(out object finalWorld, out NativeStorageState final, out reason) ||
                !ReferenceEquals(world, finalWorld) || !ReferenceEquals(current, final) ||
                !ReferenceEquals(preparedStorageOrigin, plan.Origin) || !ReferenceEquals(preparedLoad, plan.Prepared) ||
                stagedSession != plan.MissionSessionId || !ReferenceEquals(current.PublicationIdentity, plan.Publication) ||
                !ReferenceEquals(current.CargoPublicationIdentity, plan.CargoPublication))
            { reason = "The native world changed while reading target storage."; return false; }
            reason = string.Empty; return true;
        }

        // Persistence-only capture keeps foreign rows untouched, with no capacity install,
        // reconciliation or automatic private-ledger certification. A cargo/protected final
        // checkpoint still has to use the established qualified production save owner.
        private bool CaptureRetirementOnly(VersionedSaveWriter writer)
        {
            if (productionSave != null)
            {
                if (!productionSave.Matches(state, MissionLifecycleService.NativeWorld) || blocked) return false;
                productionSave.Write(writer); return true;
            }
            if (!RetirementContext(out object world, out NativeStorageState current, out _)) return false;
            current.Capture(out byte[] goods, out byte[] stores);
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) || blocked) return false;
            if (current.RecordVersion > writer.CurrentVersion) return false;
            writer.UseVersion(current.RecordVersion, current.RecordVersion);
            writer.Write("ledger", goods); writer.Write("stores", stores); return true;
        }
    }
}
