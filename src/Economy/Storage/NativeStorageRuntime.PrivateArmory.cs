using System;
using System.Threading;
using APIShared.Internal;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private PrivateArmoryCapacityOwner privateArmoryCapacityOwner;
        // Only initialized Unity startup changes this reservation. It prevents
        // reentrant startup from registering the permanent capacity tick twice.
        private bool privateArmoryStartupInProgress;

        // Election is process-lifetime metadata. The actual world claim still lives
        // in the one protected retirement selection table.
        internal sealed class PrivateArmoryCapacityOwner
        {
            internal readonly NativeStorageRetirement Retirement;
            internal readonly CriticalSaveParticipant Participant;
            internal readonly VersionedSavePreparedSource NativeSource;
            internal readonly NativeStorageArmoryCapacity PublicHandle;

            internal PrivateArmoryCapacityOwner(NativeStorageRetirement retirement,
                CriticalSaveParticipant participant, VersionedSavePreparedSource nativeSource)
            {
                Retirement = retirement;
                Participant = participant;
                NativeSource = nativeSource;
                PublicHandle = new NativeStorageArmoryCapacity(this);
            }

            // Prepared can run ahead of native activation. The exact elected binding
            // scopes staging and the registry verifies the original delivery.
            internal bool TryStageRestore<TState>(VersionedSaveLoad load, byte[] fingerprint, TState state,
                ReadOnlySpan<NativeStorageArmoryClaim> claims,
                out NativeStoragePrivateRestore<TState> restore, out string reason) where TState : class
            {
                var runtime = Retirement.Runtime;
                if (!ReferenceEquals(this, Volatile.Read(ref runtime.privateArmoryCapacityOwner)))
                { restore = null; reason = "The exact elected Armory capacity owner is required."; return false; }
                return runtime.TryStagePrivateArmoryRestore(Retirement, Participant, load, fingerprint, state,
                    claims, out restore, out reason);
            }

            internal bool TryPublishArchivedAbsence(out string reason) =>
                Retirement.Runtime.TryPublishEmptyPrivateArmoryCapacity(this, out reason);

            // The owner supplies a detached empty state only in its own original
            // map NoRecord callback. Capacity-only absence remains a separate phase.
            internal bool TryPrepareLoadedMap<TState>(VersionedSaveLoad load, TState emptyState,
                out PrivateArmoryLoadedMap<TState> token, out string reason) where TState : class =>
                Retirement.Runtime.TryPreparePrivateArmoryLoadedMap(this, load, emptyState, out token, out reason);

            // Acknowledge the explicit editor-created context on Unity with the
            // engine held. Supply an owner-validated detached empty initial state.
            internal bool TryPrepareEditorCreated<TState>(MissionContext context, TState emptyState,
                out PrivateArmoryEditorCreated<TState> token, out string reason) where TState : class =>
                Retirement.Runtime.TryPreparePrivateArmoryEditorCreated(this, context, emptyState, out token, out reason);

            // Call with the actual engine monitor in the current paired archive
            // world. Prepare replacementState separately from the selected object.
            // Its changed rack totals must match changes, including zero removals.
            // The provider takes the reference on success and keeps state and claims
            // in one publication. The owner resolves the new selection for every
            // operation. Leave selected and previously returned snapshots immutable.
            // A retained prior snapshot no longer authorizes changes after replacement.
            internal bool TryReplaceCurrent<TState>(NativeStoragePrivateRestore<TState> restore, TState expectedState,
                TState replacementState, ReadOnlySpan<NativeStorageArmoryClaim> changes,
                out string reason) where TState : class =>
                Retirement.Runtime.TryReplacePrivateArmoryState(this, restore, expectedState, replacementState, changes, out reason);
        }

        private static bool IsPrivateArmoryStartupReady() =>
            UnityMainThreadDispatch.IsMainThread && ApiSharedRuntime.ProcessInstance.State == NativeApiState.Ready &&
            GoodsWalletNative.Instance.IsReady;

        // Start from an existing protected retirement declaration during initialized
        // Unity startup. Own the engine boundary here so native setup can run outside
        // it and outside the save registry. Only the final lease changes authority.
        internal bool TryRegisterPrivateArmoryCapacity(NativeStorageRetirement retirement,
            CriticalSaveParticipant participant, out PrivateArmoryCapacityOwner owner, out string reason)
        {
            owner = null;
            var gate = engine;
            if (!privateArmoryStartupReady() || gate == null || Monitor.IsEntered(gate))
            { reason = "Register private Armory capacity during initialized Unity startup outside the engine monitor."; return false; }

            PrivateArmoryCapacityOwner candidate;
            lock (gate)
            {
                if (privateArmoryStartupInProgress)
                { reason = "Private Armory capacity startup is already in progress."; return false; }
                if (ready && !CapacityReady) { reason = CapacityUnavailable; return false; }
                if (!TryCreatePrivateArmoryOwner(retirement, participant, out candidate, out reason)) return false;
                if (ready) return TryPublishPrivateArmoryOwner(candidate, false, out owner, out reason);

                // Validate the same startup boundary before any permanent setup.
                // The lease is released because setup can call another publisher.
                if (!candidate.NativeSource.Registry.TryAcquirePrivateArmoryElection(participant,
                    candidate.NativeSource, out var preflight, out reason)) return false;
                preflight.Dispose();
                privateArmoryStartupInProgress = true;
            }

            try
            {
                if (!TryPreparePrivateArmoryCapacity(out reason)) return false;
                lock (gate)
                    return TryPublishPrivateArmoryOwner(candidate, true, out owner, out reason);
            }
            finally
            {
                lock (gate) privateArmoryStartupInProgress = false;
            }
        }

        private bool TryPreparePrivateArmoryCapacity(out string reason)
        {
            // Preparation may leave a permanent installation or registered tick.
            // Their dispatch remains dormant while the retirement-only owner is live.
            try { return EnsureCapacityInstallation(out reason) && EnsureCapacityTick(out reason); }
            catch (Exception error) { reason = error.Message; return false; }
        }

        // Existing managed callers supply the engine boundary and simulate activation
        // themselves. Keep the metadata-only entrance on the same election path.
        internal bool TryElectPrivateArmoryCapacity(NativeStorageRetirement retirement,
            CriticalSaveParticipant participant, out string reason)
        {
            if (privateArmoryStartupInProgress)
            { reason = "Private Armory capacity startup is already in progress."; return false; }
            return TryCreatePrivateArmoryOwner(retirement, participant, out var candidate, out reason) &&
                TryPublishPrivateArmoryOwner(candidate, false, out _, out reason);
        }

        private bool TryCreatePrivateArmoryOwner(NativeStorageRetirement retirement, CriticalSaveParticipant participant,
            out PrivateArmoryCapacityOwner owner, out string reason)
        {
            owner = null;
            var nativeSource = criticalPreparedSource;
            if (!OwnsRetirement(retirement) || !HasCriticalWriterEnrollment || nativeSource == null ||
                participant == null || !participant.RequiresNativeStorage ||
                !ReferenceEquals(participant.Registry, nativeSource.Registry) ||
                !StringComparer.Ordinal.Equals(participant.OwnerGuid, retirement.OwnerGuid) ||
                !PrivateArmoryStartupWindowOpen)
            { reason = "Elect an exact joined retirement participant before the first native world."; return false; }
            if (Volatile.Read(ref privateArmoryCapacityOwner) != null)
            { reason = "Private Armory capacity already has a process owner."; return false; }
            if (!TryRequirePrivateArmoryCatalogSlot(out reason)) return false;
            owner = new PrivateArmoryCapacityOwner(retirement, participant, nativeSource);
            reason = string.Empty;
            return true;
        }

        private static bool PrivateArmoryStartupWindowOpen =>
            MissionLifecycleService.NativeWorld == null && MissionLifecycleService.ActiveContext == null;

        // These checks run under the engine monitor. The pending election reserves its
        // dormant editor-checkpoint entry until setup either publishes or unwinds.
        private bool TryRequirePrivateArmoryCatalogSlot(out string reason)
        {
            if (definitions.Count >= NativeStorageState.MaximumGoods)
            { reason = "Private Armory requires one free storage catalog entry for editor checkpoints."; return false; }
            reason = string.Empty;
            return true;
        }

        private bool TryAdmitActiveStorageCatalogSlot(out string reason)
        {
            bool reserved = privateArmoryStartupInProgress || privateArmoryCapacityOwner != null;
            if (definitions.Count >= NativeStorageState.MaximumGoods - (reserved ? 1 : 0))
            {
                reason = reserved ? "Private Armory reserves the final entry in the storage catalog." : "The storage catalog is full.";
                return false;
            }
            reason = string.Empty;
            return true;
        }

        private bool TryPublishPrivateArmoryOwner(PrivateArmoryCapacityOwner candidate, bool promote,
            out PrivateArmoryCapacityOwner owner, out string reason)
        {
            owner = null;
            if (!OwnsRetirement(candidate.Retirement) || !ReferenceEquals(candidate.NativeSource, criticalPreparedSource) ||
                !HasCriticalWriterEnrollment || (promote && (!RetirementPersistenceReady || !nativeCapacityInstalled || !capacityTickRegistered)))
            { reason = "The prepared private Armory owner or its startup state changed."; return false; }

            lock (importSync)
            {
                if (privateArmoryCapacityOwner != null)
                { reason = "Private Armory capacity already has a process owner."; return false; }
                if (!TryRequirePrivateArmoryCatalogSlot(out reason)) return false;
                if (!candidate.NativeSource.Registry.TryAcquirePrivateArmoryElection(candidate.Participant, candidate.NativeSource,
                    out var lease, out reason)) return false;
                using (lease)
                {
                    if (!PrivateArmoryStartupWindowOpen)
                    { reason = "The native world started during private Armory election."; return false; }
                    Volatile.Write(ref privateArmoryCapacityOwner, candidate);
                    if (promote)
                    {
                        attempted = true;
                        retirementOnlyStartup = false;
                        ready = true;
                    }
                }
                PublishCapacityDemand(true);
                owner = candidate;
            }
            reason = string.Empty;
            return true;
        }

        // An authenticated archive NoRecord is different from an unselected token,
        // a missing delivery or a refused source. A blank editor created-world
        // has a different origin and is not inferred from a missing archive here.
        internal bool TryPublishEmptyPrivateArmoryCapacity(out string reason) =>
            TryPublishEmptyPrivateArmoryCapacity(Volatile.Read(ref privateArmoryCapacityOwner), out reason);

        private bool TryPublishEmptyPrivateArmoryCapacity(PrivateArmoryCapacityOwner owner, out string reason) =>
            TryPublishEmptyPrivateArmoryCapacity(owner, null, 0, out reason);

        private bool TryPublishEmptyPrivateArmoryCapacity(PrivateArmoryCapacityOwner owner,
            VersionedSavePreparedOrigin expectedMapOrigin, long expectedMapSession, out string reason)
        {
            if (!CapacityReady) { reason = CapacityUnavailable; return false; }
            if (owner == null || !ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) ||
                !OwnsRetirement(owner.Retirement))
            { reason = "The elected Armory source and actual engine monitor are required."; return false; }

            lock (importSync)
            {
                // An all-legacy archive may have genuine NoRecord for this
                // elected participant and still need unrelated legacy imports.
                // No ordinary/private populated retirement can bypass the barrier.
                var pending = pendingImports;
                if (!RetirementContext(out object world, out _, out reason, pending)) return false;
                if (!TryGetPrivateRestoreClock(stagedSession, out var clock) || !ReferenceEquals(clock.World, world))
                { reason = "An exact completed, managed-ready archived world is required."; return false; }
                var storageOrigin = preparedStorageOrigin;
                var registry = owner.NativeSource.Registry;
                if (!registry.TryReadPrivateArmoryArchiveAbsence(owner.Participant.PreparedSource,
                    world, clock.Context.SessionId, out var absence, out reason)) return false;
                if (expectedMapOrigin != null && (!ReferenceEquals(absence, expectedMapOrigin) ||
                    expectedMapSession != clock.Context.SessionId || storageOrigin.LoadSource != absence.LoadSource ||
                    !MatchesPrivateArmoryLoadedMap(absence.LoadSource, clock.Context.StartKind)))
                { reason = "The exact loaded-map absence and native world are required for this token."; return false; }
                long generation = absence.Generation, epoch = WorkerProductionWorldSafety.Generation;
                if (!CanPublishArmoryAbsenceWithPendingImports(owner, pending, generation, clock.Context.SessionId, out reason))
                    return false;
                var selected = Volatile.Read(ref privateRestoreSet);
                PrivateRestoreSelection prior = null;
                bool repeat = selected?.Generation == generation &&
                    selected.Selections.TryGetValue(owner.Retirement, out prior);
                PrivateRestoreSet replacement = null;
                if (repeat)
                {
                    if (prior.Token != null || !ReferenceEquals(prior.ConsumerOrigin, absence) ||
                        !ReferenceEquals(prior.NativeOrigin, storageOrigin) || !MatchesPrivateRestoreWorld(prior, world, epoch))
                    { reason = "Another exact Armory selection already owns this generation."; return false; }
                }
                else
                {
                    var entry = new PrivateRestoreSelection(null, storageOrigin, absence, world, epoch,
                        new PrivateArmoryRestoreClaims(null));
                    replacement = new PrivateRestoreSet(generation, selected, owner.Retirement, entry);
                }
                if (!registry.TryAcquireCriticalWorldPublication(owner.NativeSource, storageOrigin, null,
                    world, clock.Context.SessionId, out var lease, out reason)) return false;
                using (lease)
                {
                    if (!registry.ValidatePrivateArmoryArchiveAbsenceInLease(owner.Participant.PreparedSource, absence,
                        world, clock.Context.SessionId, out reason)) return false;
                    if (!ReferenceEquals(clock, MissionLifecycleService.NativeClock) ||
                        !ReferenceEquals(storageOrigin, preparedStorageOrigin) || WorkerProductionWorldSafety.Generation != epoch ||
                        !ReferenceEquals(pending, pendingImports))
                    { reason = "World replacement interrupted the empty Armory publication."; return false; }
                    if (!repeat) Volatile.Write(ref privateRestoreSet, replacement);
                }
            }
            reason = string.Empty;
            return true;
        }

        private bool CanPublishArmoryAbsenceWithPendingImports(PrivateArmoryCapacityOwner owner,
            NativeStorageImportPlan[] pending, long generation, long sessionId, out string reason)
        {
            reason = string.Empty;
            if (!ReferenceEquals(pending, pendingImports))
            { reason = "The pending legacy imports changed during the empty Armory selection."; return false; }
            foreach (var plan in pending)
                if (ReferenceEquals(plan.Participant, owner.Participant) ||
                    !ReferenceEquals(plan.Participant.Registry, owner.NativeSource.Registry) ||
                    plan.Origin.Generation != generation || !plan.Origin.Completed || plan.MissionSessionId != sessionId)
                { reason = "Only other owners' completed matching legacy imports may wait behind the empty Armory selection."; return false; }
            return true;
        }

        private bool TryGetEffectiveOccupied(NativeStorageProbe probe, object world, out int occupied)
        {
            occupied = state.GetOccupied(probe.Slot, probe.GlobalId, probe.PlayerId, probe.Kind);
            if (probe.Kind != StoragePool.Armory) return true;
            var owner = Volatile.Read(ref privateArmoryCapacityOwner);
            if (owner == null) return true;

            var selection = Volatile.Read(ref privateRestoreSet);
            if (selection == null || !selection.Selections.TryGetValue(owner.Retirement, out var current) ||
                current.ArmoryClaims == null || !ReferenceEquals(current.ConsumerSource, owner.Participant.PreparedSource) ||
                !IsCurrentPrivateRestoreSelection(selection, current, owner.NativeSource, stagedSession, world) ||
                !NativeStoragePrivateArmoryOccupancy.TryQuote(probe, occupied, current.ArmoryClaims.Index, out var quote))
            { occupied = 0; return false; }
            occupied = quote.VirtualQuantity;
            return true;
        }
    }
}
