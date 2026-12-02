using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading;
using APIShared.Economy;
using APIShared.Goods;

namespace APIShared.Savegames
{
    internal static class NativeStorageCheckpointFingerprint
    {
        // NSF1 frames the two provider payloads. Both lengths distinguish two
        // partitions that contain identical bytes when concatenated.
        internal static byte[] Compute(byte[] ledger, byte[] stores)
        {
            var header = new byte[] { (byte)'N', (byte)'S', (byte)'F', (byte)'1', 0, 0, 0, 0, 0, 0, 0, 0 };
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)ledger.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)stores.Length);
            using (var sha = SHA256.Create())
            {
                sha.TransformBlock(header, 0, header.Length, null, 0);
                sha.TransformBlock(ledger, 0, ledger.Length, null, 0);
                sha.TransformBlock(stores, 0, stores.Length, null, 0);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return sha.Hash;
            }
        }
    }

    internal sealed partial class VersionedSaveDataRegistry
    {
        internal bool TryValidateFrozenNativeStorageCompanion(CriticalSaveParticipant participant,
            VersionedSavePreparedSource storageSource, long expectedGeneration, object world, long session, out string reason)
        {
            lock (sync)
            {
                if (generation != expectedGeneration || storageSource == null ||
                    !TryGetNativeStorageCompanion(participant, out var companion) ||
                    !ReferenceEquals(companion.PreparedSource, storageSource))
                { reason = "The exact joined NativeStorage source and saved generation are required."; return false; }
                return TryValidateWriterWorld(world, session, out reason);
            }
        }

        internal bool TryReadPreparedNativeStorageFingerprint(CriticalSaveParticipant participant,
            VersionedSaveLoad load, out byte[] fingerprint, out string reason) =>
            TryReadPreparedNativeStorageCompanion(participant, load, null, default, null, null, out fingerprint,
                out _, out _, out reason);

        internal bool TryStageNativeStoragePrivateRestore(CriticalSaveParticipant participant, VersionedSaveLoad load,
            VersionedSavePreparedSource storageSource, CustomGoodId retiredGood, StoragePool? requiredPool, byte[] expectedFingerprint,
            out VersionedSavePreparedOrigin participantOrigin, out byte[] nativeRecordDigest, out string reason)
        {
            if (storageSource == null)
            {
                participantOrigin = null; nativeRecordDigest = null;
                reason = "The exact protected NativeStorage source is required."; return false;
            }
            return TryReadPreparedNativeStorageCompanion(participant, load, storageSource, retiredGood, requiredPool, expectedFingerprint,
                out _, out participantOrigin, out nativeRecordDigest, out reason);
        }

        private bool TryReadPreparedNativeStorageCompanion(CriticalSaveParticipant participant, VersionedSaveLoad load,
            VersionedSavePreparedSource storageSource, CustomGoodId retiredGood, StoragePool? requiredPool, byte[] expectedFingerprint,
            out byte[] fingerprint, out VersionedSavePreparedOrigin participantOrigin, out byte[] nativeRecordDigest,
            out string reason)
        {
            fingerprint = null; participantOrigin = null; nativeRecordDigest = null;
            if (!participant.TryGetPreparedOrigin(participant.OwnerGuid, load, out var origin, out reason)) return false;

            byte[] ownRecord, nativeRecord, marker;
            VersionedSaveCriticalSource companion;
            Slot native;
            lock (sync)
            {
                if (!windowOpen || generation != origin.Generation ||
                    !TryGetNativeStorageCompanion(participant, out companion) ||
                    (storageSource != null && !ReferenceEquals(storageSource, companion.PreparedSource)))
                { reason = "The exact joined participant and original load window are required."; return false; }

                var own = FindPreparedSource(participant.PreparedSource);
                native = FindPreparedSource(companion.PreparedSource);
                ownRecord = own.PreparedOutcome?.LoadedBytes;
                nativeRecord = SelectedOriginal(native);
                marker = WriterCohortMarker();
            }

            // Registry-owned original buffers cannot be modified by Prepared receiver
            // copies. Retain bounded references and decode/hash outside the lock.
            if (!TryDecodeFingerprintRecord(ownRecord, participant.CriticalSource, marker, out _) ||
                !TryDecodeFingerprintRecord(nativeRecord, companion, marker, out var nativeEntries) ||
                !nativeEntries.TryGet("ledger", out byte[] ledger) || !nativeEntries.TryGet("stores", out byte[] stores))
            { reason = "Both original enrolled records and the protected storage pair are required."; return false; }

            byte[] observed = NativeStorageCheckpointFingerprint.Compute(ledger, stores);
            byte[] envelopeDigest = null;
            if (storageSource != null && !TryCertifyRetiredCompanion(retiredGood, requiredPool, nativeRecord, ledger, stores,
                expectedFingerprint, observed, out envelopeDigest, out reason)) return false;
            lock (sync)
            {
                if (!participant.TryGetPreparedOrigin(participant.OwnerGuid, load, out _, out reason)) return false;
                if (!ReferenceEquals(nativeRecord, SelectedOriginal(native)))
                { reason = "The original NativeStorage selection changed during the fingerprint read."; return false; }
                fingerprint = observed; participantOrigin = origin; nativeRecordDigest = envelopeDigest;
                return true;
            }
        }

        // Only private staging needs this work. Decode the original pair independent of
        // current registrations and live balances: a same-world debit cannot turn its
        // original into a retired checkpoint. Keep only its protected envelope digest.
        private static bool TryCertifyRetiredCompanion(CustomGoodId retiredGood, StoragePool? requiredPool,
            byte[] nativeRecord, byte[] ledger,
            byte[] stores, byte[] expectedFingerprint, byte[] observed, out byte[] envelopeDigest, out string reason)
        {
            envelopeDigest = null;
            if (!VersionedSavePreparedOrigin.MatchesSha256(expectedFingerprint, observed))
            { reason = "The original NativeStorage pair does not match the private record's fingerprint."; return false; }
            if (!NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(), ledger, stores,
                    out var original, out reason) || !original.TryValidateRetiredTarget(retiredGood, requiredPool, out reason)) return false;
            try
            {
                using (var sha = SHA256.Create()) envelopeDigest = sha.ComputeHash(nativeRecord);
                reason = string.Empty; return true;
            }
            catch (CryptographicException error)
            { reason = "The original NativeStorage envelope digest is unavailable: " + error.Message; return false; }
        }

        // The prepared outcome owns the selection even when it found no original.
        // A late transport delivery cannot replace that outcome. Pending and the
        // restored outcome refer to the same immutable array for a normal delivery.
        private static byte[] SelectedOriginal(Slot slot) =>
            slot.PreparedOutcome == null ? slot.Pending : slot.PreparedOutcome.LoadedBytes;

        // Calls hold sync. The enrolled shared source is chosen by the existing
        // single registry owner, never by a consumer-supplied identifier or entry.
        private bool TryGetNativeStorageCompanion(CriticalSaveParticipant participant,
            out VersionedSaveCriticalSource companion)
        {
            companion = nativeStorageCriticalSource;
            if (participant?.RequiresNativeStorage != true || !ReferenceEquals(participant.Registry, this) ||
                companion?.WriterCohortJoined != true) return false;
            var consumer = FindPreparedSource(participant.PreparedSource);
            var storage = FindPreparedSource(companion.PreparedSource);
            return ReferenceEquals(storage?.CriticalSource, companion) && consumer?.CriticalSource?.WriterCohortJoined == true &&
                ReferenceEquals(consumer.CriticalSource, participant.CriticalSource);
        }

        private static bool TryDecodeFingerprintRecord(byte[] record, VersionedSaveCriticalSource source,
            byte[] expectedMarker, out VersionedSaveEntries entries)
        {
            entries = null;
            if (record == null) return false;
            var decode = VersionedSaveRecordCodec.Decode(record, source.PreparedSource.CurrentVersion);
            if (decode.Status != VersionedSaveRecordCodec.DecodeStatus.Valid ||
                decode.RecordVersion < source.MinimumCutoverReader || decode.MinimumReaderVersion < source.MinimumCutoverReader ||
                !decode.Entries.TryGet(source.ReservedEntry, out byte[] marker) || !SameCohortMarker(marker, expectedMarker)) return false;
            entries = decode.Entries; return true;
        }

        // A consumer may mutate its copied Prepared payload. Confirmation must
        // instead read the original stored envelope and receive another copy.
        // Legacy readers and migrations cannot synthesize a stored marker.
        // Active staging requires the exact current TLS/thread delivery. Later
        // cold validation additionally waits for EndLoad (including Loaded/Post
        // failures), not merely the completion of the Prepared callback.
        // This is provenance metadata, never native-world publication authority.
        internal bool TryReadCriticalPreparedMarker(VersionedSaveCriticalSource source,
            VersionedSavePreparedOrigin origin, out byte[] marker, out bool present, out string reason)
        {
            marker = null; present = false;
            lock (sync)
            {
                Slot slot = FindPreparedSource(source?.PreparedSource);
                if (slot == null || !ReferenceEquals(slot.CriticalSource, source) || origin == null ||
                    !ReferenceEquals(slot.PreparedOrigin, origin) || origin.Generation != generation || !origin.IsReadable)
                { reason = "The exact readable current enrolled source origin is required."; return false; }
                bool active = windowOpen && origin.Active && ReferenceEquals(activePreparedOrigin, origin) &&
                    origin.CallbackThread == Thread.CurrentThread.ManagedThreadId;
                bool finalized = !windowOpen && finalizedLoadGeneration == generation && origin.Completed;
                if (!active && !finalized)
                { reason = "Read the marker in its exact active Prepared delivery or after the complete load window."; return false; }
                VersionedSaveLoad load = slot.PreparedOutcome?.Load;
                if (load == null || load.Status != origin.Status)
                { reason = "The registry-owned prepared outcome changed."; return false; }
                byte[] original = slot.PreparedOutcome.LoadedBytes;
                if (original == null || !VersionedSaveRecordCodec.HasSignature(original))
                { reason = string.Empty; return true; }
                var decoded = VersionedSaveRecordCodec.Decode(original, source.PreparedSource.CurrentVersion);
                if (decoded.Status != VersionedSaveRecordCodec.DecodeStatus.Valid)
                { reason = "The original enrolled source envelope cannot be read."; return false; }
                if (decoded.Entries.TryGet(source.ReservedEntry, out byte[] saved))
                {
                    if (decoded.RecordVersion < source.MinimumCutoverReader || decoded.MinimumReaderVersion < source.MinimumCutoverReader)
                    { reason = "The stored cutover marker has an older compatibility envelope."; return false; }
                    marker = (byte[])saved.Clone(); present = true;
                }
                reason = string.Empty; return true;
            }
        }
    }
}
