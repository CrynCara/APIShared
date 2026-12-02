using System;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // A nonnull attachment is distinct from ordinary retirement even when the
        // immutable index is empty. It can be used only through the winning token.
        internal sealed class PrivateArmoryRestoreClaims
        {
            internal readonly NativeStoragePrivateArmoryOccupancy Index;

            internal PrivateArmoryRestoreClaims(NativeStoragePrivateArmoryOccupancy index)
            { Index = index; }
        }

        // Stages an immutable typed rack snapshot and detached caller state from
        // the same exact protected Prepared delivery. It elects no capacity owner
        // and does not expose either value before provider publication.
        internal bool TryStagePrivateArmoryRestore<TState>(NativeStorageRetirement handle, CriticalSaveParticipant participant,
            VersionedSaveLoad load, byte[] expectedNativeStorageFingerprint, TState state,
            ReadOnlySpan<NativeStorageArmoryClaim> claims,
            out NativeStoragePrivateRestore<TState> restore, out string reason) where TState : class
        {
            restore = null;
            if (!NativeStoragePrivateArmoryOccupancy.TryBuild(claims, out var index, out reason)) return false;
            return TryStagePrivateRestore(handle, participant, load, expectedNativeStorageFingerprint, state,
                out restore, out reason, new PrivateArmoryRestoreClaims(index));
        }

        // Prepared staging must not enter the engine or touch current storage. It
        // binds the detached state to the actual protected original and its session.
        internal bool TryStagePrivateRestore<TState>(NativeStorageRetirement handle, CriticalSaveParticipant participant,
            VersionedSaveLoad load, byte[] expectedNativeStorageFingerprint, TState state,
            out NativeStoragePrivateRestore<TState> restore, out string reason,
            PrivateArmoryRestoreClaims armoryClaims = null) where TState : class
        {
            restore = null;
            var source = criticalPreparedSource;
            if (handle == null || !ReferenceEquals(handle.Runtime, this) || source == null ||
                participant == null || !participant.RequiresNativeStorage ||
                !StringComparer.Ordinal.Equals(handle.OwnerGuid, participant.OwnerGuid) ||
                !ReferenceEquals(participant.Registry, source.Registry))
            { reason = "The exact retirement owner and joined NativeStorage participant are required."; return false; }
            if (load == null || load.Status != VersionedSaveLoadStatus.Restored || load.MissionSessionId <= 0 ||
                load.MissionSessionId != MissionLifecycleService.ExecutingSessionId ||
                state == null || expectedNativeStorageFingerprint?.Length != 32)
            { reason = "The original associated Prepared record, detached state and SHA-256 fingerprint are required."; return false; }
            // Explicit empty Armory claims have the same pool requirement as populated claims.
            StoragePool? requiredPool = armoryClaims == null ? (StoragePool?)null : StoragePool.Armory;
            if (!source.Registry.TryStageNativeStoragePrivateRestore(participant, load, source, handle.Good,
                    requiredPool, expectedNativeStorageFingerprint, out var origin, out byte[] nativeDigest, out reason)) return false;
            restore = new NativeStoragePrivateRestore<TState>(handle, state, origin, source, nativeDigest, load.MissionSessionId, armoryClaims);
            return true;
        }
    }
}
