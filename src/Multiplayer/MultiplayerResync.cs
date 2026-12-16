using System;

namespace APIShared.Multiplayer
{
    /// <summary>A process registration. Check CanSimulate only for real multiplayer work in external hooks.</summary>
    public sealed class ResyncRegistration
    {
        internal ResyncRegistration() { }
        /// <summary>False before admission, during repair, after a terminal fault and after retirement.</summary>
        public bool CanSimulate => SimulationAgreement.IsResyncCohortAdmitted &&
            !MultiplayerResyncEvents.IsInProgress && !Economy.WorkerProductionWorldSafety.IsFaulted;
    }

    /// <summary>Atomic startup registration for authoritative records and derived caches.</summary>
    /// <remarks>Call on Unity after native initialization before the first world or MP lobby.
    /// Owner and record IDs follow <see cref="MultiplayerResyncData"/>. Registrations last for
    /// the process with no replay or cancellation. Register identical bundles on all peers.
    /// Callbacks run synchronously under the engine monitor. Never block, call UI, or reenter
    /// the engine. A critical callback failure terminates the agreed simulation.</remarks>
    public static class MultiplayerResync
    {
        /// <summary>Process-local token for invalidating UI prompts across repair and world changes.</summary>
        public static long Revision => MultiplayerResyncEvents.Registry.Revision;

        internal static string Describe(Exception error)
        {
            try { return error?.Message ?? "Unknown failure"; }
            catch { return "Exception message unavailable"; }
        }

        /// <summary>Register derived state only. Runs at executed start and after successful completion,
        /// ordered by order, owner and ID. This does not enroll a record in the data agreement.</summary>
        public static bool TryRegisterRebuild(string ownerGuid, string recordId, Action started,
            Action completed, out string reason, int order = 0) =>
            MultiplayerResyncEvents.TryRegister(ownerGuid, recordId, started, completed, out reason, order);

        /// <summary>Register an owned state with automatic canonical checkpoints.</summary>
        public static bool TryRegister<T>(string ownerGuid, string recordId, int schemaVersion,
            ResyncState<T> state, out ResyncRegistration registration, out string reason)
        {
            if (state == null) { registration = null; reason = "State is required."; return false; }
            return TryRegister<T>(ownerGuid, recordId, schemaVersion, state.MaximumBytes, state.Capture,
                state.Prepare, state.Commit, out registration, out reason, checkpoint: state.Capture, automatic: true);
        }

        /// <summary>Register a required record. Capture private canonical bytes after native repair,
        /// or at executed start only for frozen state. Prepare validates bytes against the repaired
        /// world without mutations. Commit publishes the prepared replacement without allocation or exceptions.
        /// A pure checkpoint can opt into automatic drift detection. Freeze runs at -100 before
        /// world invalidation, started and completed at order. All hooks are admitted together.</summary>
        public static bool TryRegister<T>(string ownerGuid, string recordId, int schemaVersion, int maximumBytes,
            Func<byte[]> capture, Func<ReadOnlyMemory<byte>, T> prepare, Action<T> commit,
            out ResyncRegistration registration, out string reason, Action started = null, Action completed = null,
            int order = 0, bool captureAtStart = false, Action freeze = null, Func<byte[]> checkpoint = null,
            bool automatic = false, Func<T> prepareReset = null)
        {
            registration = null;
            if (automatic && checkpoint == null || freeze != null && (!captureAtStart || order <= 0))
            { reason = "Automatic comparison requires a checkpoint. Freeze requires early capture and positive order."; return false; }
            var options = new MultiplayerResyncRecordOptions<T> {
                CaptureAtStart = captureAtStart, CaptureCheckpoint = checkpoint, PrepareReset = prepareReset,
                RepairPolicy = prepareReset == null ? MultiplayerResyncRepairPolicy.HostStateRequired : MultiplayerResyncRepairPolicy.ResetOrRebuild
            };
            if (!MultiplayerResyncData.TryCreateRecord(ownerGuid, recordId, schemaVersion, maximumBytes,
                capture, prepare, commit, options, out var record, out reason)) return false;
            record.Automatic = automatic;
            record.LifecycleOrder = order;
            record.LifecycleFlags = (freeze == null ? 0 : 1) | (started == null ? 0 : 2) | (completed == null ? 0 : 4);
            bool Admit(out string failure)
            {
                if (checkpoint != null && !Simulation.SimulationTickEvents.Registry.TryActivateAfterPublication(out failure))
                    return false;
                return MultiplayerResyncDataRuntime.TryRegister(record, out failure);
            }
            Action Guard(Action callback) => () => {
                if (SimulationAgreement.IsResyncCohortAdmitted) callback?.Invoke();
            };
            if (!MultiplayerResyncEvents.Registry.TryBundle(ownerGuid, recordId, Guard(started), Guard(completed),
                out reason, order, freeze == null ? null : Guard(freeze), Admit)) return false;
            registration = new ResyncRegistration();
            return true;
        }

        /// <summary>Same registration contract for callers that do not need an external hook gate.</summary>
        public static bool TryRegister<T>(string ownerGuid, string recordId, int schemaVersion, int maximumBytes,
            Func<byte[]> capture, Func<ReadOnlyMemory<byte>, T> prepare, Action<T> commit,
            out string reason, Action started = null, Action completed = null, int order = 0,
            bool captureAtStart = false, Action freeze = null, Func<byte[]> checkpoint = null, bool automatic = false) =>
            TryRegister(ownerGuid, recordId, schemaVersion, maximumBytes, capture, prepare, commit, out _, out reason,
                started, completed, order, captureAtStart, freeze, checkpoint, automatic);
    }
}
