using System;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // Prepared staging must not enter the engine or touch current storage. It
        // binds the detached state to the actual protected original and its session.
        internal bool TryStagePrivateRestore<TState>(NativeStorageRetirement handle, CriticalSaveParticipant participant,
            VersionedSaveLoad load, byte[] expectedNativeStorageFingerprint, TState state,
            out NativeStoragePrivateRestore<TState> restore, out string reason) where TState : class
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
            if (!source.Registry.TryStageNativeStoragePrivateRestore(participant, load, source, handle.Good,
                    expectedNativeStorageFingerprint, out var origin, out byte[] nativeDigest, out reason)) return false;
            restore = new NativeStoragePrivateRestore<TState>(handle, state, origin, source, nativeDigest, load.MissionSessionId);
            return true;
        }
    }
}
