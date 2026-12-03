using System.Threading;

namespace APIShared.Savegames
{
    internal sealed partial class VersionedSaveDataRegistry
    {
        // The startup origin is checked and held through the existing preallocated
        // metadata lease. BeginLoad cannot race the first publication of election.
        internal bool TryAcquirePrivateArmoryElection(CriticalSaveParticipant participant,
            VersionedSavePreparedSource storageSource, out CriticalImportCommitLease lease, out string reason)
        {
            lease = null;
            var prepared = new CriticalImportCommitLease(sync);
            Monitor.Enter(sync);
            try
            {
                var member = FindPreparedSource(participant?.PreparedSource);
                var storage = FindPreparedSource(storageSource);
                if (generation != 0 || windowOpen || criticalCreatedWorldStarted || sourceSaveAttempted ||
                    member == null || storage == null || member.CriticalSource?.WriterCohortJoined != true ||
                    !ReferenceEquals(member.CriticalSource, participant.CriticalSource) ||
                    !ReferenceEquals(member.Handle, participant.Handle) || !IsRegisteredPrivateArmoryParticipant(participant) ||
                    nativeStorageCriticalSource == null || !ReferenceEquals(storage.CriticalSource, nativeStorageCriticalSource))
                { reason = "The exact joined critical participant and NativeStorage startup source are required."; return false; }
                prepared.Acquired();
                lease = prepared;
                reason = string.Empty;
                return true;
            }
            finally { if (lease == null) Monitor.Exit(sync); }
        }

        // Cold startup only, under the registry lease. Matching metadata does not
        // confer the identity of the participant returned by enrollment.
        private bool IsRegisteredPrivateArmoryParticipant(CriticalSaveParticipant participant)
        {
            foreach (var enrolled in criticalParticipants)
                if (ReferenceEquals(enrolled.Participant, participant)) return true;
            return false;
        }

        // The Loaded receiver is a separate object from Prepared. Both are paired
        // to the same slot before the completed generation can authorize a world.
        internal bool TryValidatePrivateArmoryLoadedReceiver(VersionedSavePreparedOrigin consumer,
            VersionedSavePreparedOrigin storage, VersionedSaveLoad load, out string reason)
        {
            lock (sync)
            {
                var member = FindPreparedSource(consumer?.Source);
                var native = FindPreparedSource(storage?.Source);
                if (windowOpen || deliveringLoadGeneration != generation || member == null || native == null ||
                    load == null || !ReferenceEquals(activeLoadedReceiver, load) || !ReferenceEquals(member.PreparedOutcome?.Load, load) ||
                    !ReferenceEquals(member.PreparedOrigin, consumer) || !ReferenceEquals(native.PreparedOrigin, storage) ||
                    consumer.Generation != generation || storage.Generation != generation || !consumer.Completed || !storage.Completed ||
                    member.PreparedFailed || native.PreparedFailed || member.KeepLoaded || native.Handle.KeepsLoadedRecord ||
                    consumer.HasRecord || load.Status != VersionedSaveLoadStatus.NoRecord || load.Source != storage.LoadSource)
                { reason = "The exact paired loaded-map receiver is required during Loaded delivery."; return false; }
                reason = string.Empty; return true;
            }
        }

        internal bool TryReadPrivateArmoryArchiveAbsence(VersionedSavePreparedSource source,
            object world, long sessionId, out VersionedSavePreparedOrigin origin, out string reason)
        {
            origin = null;
            lock (sync)
            {
                var candidate = FindPreparedSource(source)?.PreparedOrigin;
                if (!ValidatePrivateArmoryArchiveAbsenceInLease(source, candidate, world, sessionId, out reason))
                    return false;
                origin = candidate;
                return true;
            }
        }

        internal bool ValidatePrivateArmoryArchiveAbsenceInLease(VersionedSavePreparedSource source,
            VersionedSavePreparedOrigin origin, object world, long sessionId, out string reason)
        {
            if (!Monitor.IsEntered(sync) || origin?.Status != VersionedSaveLoadStatus.NoRecord || origin.HasRecord)
            { reason = "An exact readable archive NoRecord origin is required for empty Armory capacity."; return false; }
            return ValidatePrivateArmoryConsumerInLease(source, origin, world, sessionId, out reason);
        }

        internal bool ValidatePrivateArmoryConsumerInLease(VersionedSavePreparedSource source,
            VersionedSavePreparedOrigin origin, object world, long sessionId, out string reason) =>
            ValidatePrivateArmoryConsumerInLease(source, origin, null, world, sessionId, out reason);

        internal bool ValidatePrivateArmoryConsumerInLease(VersionedSavePreparedSource source,
            VersionedSavePreparedOrigin origin, VersionedSaveCriticalCreatedWorldOrigin createdOrigin,
            object world, long sessionId, out string reason)
        {
            if (!Monitor.IsEntered(sync))
            { reason = "Armory publication requires the retained protected registry lease."; return false; }
            return ValidateCriticalWorldPublicationLocked(source, origin, createdOrigin, world, sessionId, out reason);
        }
    }
}
