using System;
using System.Threading;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private PrivateArmoryCapacityOwner privateArmoryCapacityOwner;

        // Election is process-lifetime metadata. The actual world claim still lives
        // in the one protected PR149 selection table.
        private sealed class PrivateArmoryCapacityOwner
        {
            internal readonly NativeStorageRetirement Retirement;
            internal readonly CriticalSaveParticipant Participant;
            internal readonly VersionedSavePreparedSource NativeSource;

            internal PrivateArmoryCapacityOwner(NativeStorageRetirement retirement,
                CriticalSaveParticipant participant, VersionedSavePreparedSource nativeSource)
            { Retirement = retirement; Participant = participant; NativeSource = nativeSource; }
        }

        // Startup composition only, under the actual engine gate. Election by
        // itself does not install the NativeStorage cohort or register a good.
        // This private entry awaits a complete capacity transaction/consumer owner.
        internal bool TryElectPrivateArmoryCapacity(NativeStorageRetirement retirement,
            CriticalSaveParticipant participant, out string reason)
        {
            var nativeSource = criticalPreparedSource;
            if (!OwnsRetirement(retirement) || !HasCriticalWriterEnrollment || nativeSource == null ||
                participant == null || !participant.RequiresNativeStorage ||
                !ReferenceEquals(participant.Registry, nativeSource.Registry) ||
                !StringComparer.Ordinal.Equals(participant.OwnerGuid, retirement.OwnerGuid) ||
                MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
            { reason = "Elect an exact joined retirement participant before the first native world."; return false; }

            lock (importSync)
            {
                var current = privateArmoryCapacityOwner;
                if (current != null)
                { reason = "Private Armory capacity already has a process owner."; return false; }
                var candidate = new PrivateArmoryCapacityOwner(retirement, participant, nativeSource);
                if (!nativeSource.Registry.TryAcquirePrivateArmoryElection(participant, nativeSource,
                    out var lease, out reason)) return false;
                using (lease)
                {
                    if (MissionLifecycleService.NativeWorld != null || MissionLifecycleService.ActiveContext != null)
                    { reason = "The native world started during private Armory election."; return false; }
                    Volatile.Write(ref privateArmoryCapacityOwner, candidate);
                }
                PublishCapacityDemand(true);
            }
            reason = string.Empty;
            return true;
        }

        // An authenticated archive NoRecord is different from an unselected token,
        // a missing delivery or a refused source. A blank editor created-world
        // has a different origin and is not inferred from a missing archive here.
        internal bool TryPublishEmptyPrivateArmoryCapacity(out string reason)
        {
            var owner = Volatile.Read(ref privateArmoryCapacityOwner);
            if (owner == null || !OwnsRetirement(owner.Retirement))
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
                current.ArmoryClaims == null || !ReferenceEquals(current.ConsumerOrigin.Source, owner.Participant.PreparedSource) ||
                !IsCurrentPrivateRestoreSelection(selection, current, owner.NativeSource, stagedSession, world) ||
                !NativeStoragePrivateArmoryOccupancy.TryQuote(probe, occupied, current.ArmoryClaims.Index, out var quote))
            { occupied = 0; return false; }
            occupied = quote.VirtualQuantity;
            return true;
        }
    }
}
