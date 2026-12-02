using System;
using System.Threading;

namespace APIShared.Savegames
{
    internal sealed partial class VersionedSaveDataRegistry
    {
        // Explicit persistence-only storage startup. This adds no critical writer,
        // marker or reader requirement, and no other save admission reads the flag.
        internal bool TryTrackStorageRetirementCaptures(VersionedSavePreparedSource source, out string reason)
        {
            lock (sync)
            {
                Slot slot = FindPreparedSource(source);
                if (slot == null || generation != 0 || windowOpen || criticalCreatedWorldStarted || sourceSaveAttempted ||
                    atomicSnapshot != null || VersionedSaveFactoryFrame.Current != null ||
                    slot.Scope != VersionedSaveScope.SaveGamesAndMaps || !slot.SimulationRelevant)
                { reason = "Track the exact storage source during startup before any world or save attempt."; return false; }
                slot.TrackStorageRetirementCaptures = true;
                reason = string.Empty; return true;
            }
        }

        // The existing protected retirement lease already holds sync and fixes
        // the finalized cohort. Confirm the exact enrolled consumer and the
        // original native envelope selected before its Prepared delivery.
        internal bool ValidatePrivateRetirementRestore(VersionedSavePreparedOrigin consumer,
            VersionedSavePreparedOrigin native, byte[] expectedNativeRecordDigest, object world, long sessionId, out string reason)
        {
            if (!Monitor.IsEntered(sync) || consumer == null || !consumer.HasRecord || native == null ||
                !native.MatchesOriginalRecordDigest(expectedNativeRecordDigest))
            { reason = "The exact retained protected consumer and storage originals are required."; return false; }
            return ValidateCriticalWorldPublicationLocked(consumer.Source, consumer, null, world, sessionId, out reason);
        }

        // Closed storage publication gate, not a callback scope or a world-access grant.
        // The caller holds engine -> import metadata, validates its retained actual world,
        // and prebuilds every replacement/receipt before entering. The returned lease
        // permits assignments only. An ordinary tracked reader-2 source does not join the
        // protected writer cohort; a joined source can never take that ordinary path.
        internal bool TryAcquireStorageRetirementCommit(VersionedSavePreparedSource source,
            VersionedSavePreparedOrigin origin, object world, long sessionId, bool protectedSource,
            out CriticalImportCommitLease lease, out string reason)
        {
            lease = null;
            var preparedLease = new CriticalImportCommitLease(sync);
            Monitor.Enter(sync);
            try
            {
                Slot slot = FindPreparedSource(source);
                if (slot == null || origin == null || world == null || sessionId <= 0 || generation <= 0 ||
                    windowOpen || finalizedLoadGeneration != generation ||
                    !ReferenceEquals(origin.Source, source) || !ReferenceEquals(slot.PreparedOrigin, origin) ||
                    origin.Generation != generation || !origin.Completed || !origin.IsReadable ||
                    slot.PreparedOutcome?.Load.MissionSessionId != sessionId ||
                    slot.Scope != VersionedSaveScope.SaveGamesAndMaps || !slot.SimulationRelevant ||
                    !slot.TrackStorageRetirementCaptures || slot.ActiveStorageRetirementCaptures != 0 ||
                    slot.KeepLoaded || slot.PreparedFailed || slot.CreatedWorldOrigin != null ||
                    slot.CriticalCapture != null || slot.ActiveCriticalSourceCaptures != 0 ||
                    atomicSnapshot != null || VersionedSaveFactoryFrame.Current != null)
                { reason = "The exact completed idle storage source generation and native session are required."; return false; }
                if ((protectedSource || slot.CriticalSource?.WriterCohortJoined == true) &&
                    !ValidateCriticalWorldPublicationLocked(source, origin, null, world, sessionId, out reason))
                    return false;
                preparedLease.Acquired(); lease = preparedLease; reason = string.Empty; return true;
            }
            finally { if (lease == null) Monitor.Exit(sync); }
        }
    }
}
