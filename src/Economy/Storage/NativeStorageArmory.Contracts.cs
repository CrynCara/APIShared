using System;
using APIShared.Goods;
using APIShared.Savegames;

namespace APIShared.Economy
{
    public sealed partial class NativeStorageClient
    {
        /// <summary>Elects this owner's protected retirement as the process owner of private Armory capacity.</summary>
        /// <remarks>On initialized Unity startup, enroll a protected save participant requiring NativeStorage
        /// before storage registration, then declare this retired Armory good. Call outside the engine
        /// monitor and before any world, load or save. The owner, retirement and enrolled record must
        /// match exactly. Only one election can succeed in the process. It has no unregister or
        /// cancellation. Failure returns a null capacity and preserves existing retirement readiness.
        /// Prepare and publish a matching world token before the elected Armory capacity can be used.</remarks>
        public bool TryRegisterPrivateArmoryCapacity(NativeStorageRetirement retirement, CriticalSaveParticipant participant,
            out NativeStorageArmoryCapacity capacity, out string reason)
        {
            capacity = null;
            if (retirement == null || participant == null || !StringComparer.Ordinal.Equals(owner, retirement.OwnerGuid) ||
                !StringComparer.Ordinal.Equals(owner, participant.OwnerGuid))
            { reason = "The retirement and protected participant must belong to this NativeStorage client."; return false; }

            if (!retirement.Runtime.TryRegisterPrivateArmoryCapacity(retirement, participant, out var selected, out reason))
                return false;
            capacity = selected.PublicHandle;
            return true;
        }
    }

    /// <summary>Process-lived capacity capability for the elected private owner of one retired Armory good.</summary>
    /// <remarks>The consumer owns its private ledger, exact rack totals, authorization and versioned
    /// record. Select a fresh token for each qualified world and use the existing protected writer
    /// cohort to capture its selected state and matching NativeStorage fingerprint.</remarks>
    public sealed class NativeStorageArmoryCapacity
    {
        private readonly NativeStorageRuntime.PrivateArmoryCapacityOwner owner;

        internal NativeStorageArmoryCapacity(NativeStorageRuntime.PrivateArmoryCapacityOwner owner) => this.owner = owner;

        /// <summary>Exact, case-sensitive plugin owner GUID for this election.</summary>
        public string OwnerGuid => owner.Retirement.OwnerGuid;
        /// <summary>Owner-local saved Armory good identity for this election.</summary>
        public string GoodId => owner.Retirement.GoodId;

        /// <summary>Prepares this owner's complete detached state and rack claims from a protected archive pair.</summary>
        /// <remarks>Call synchronously with the original receiver during this participant's Prepared
        /// delivery. Use the saved 32-byte NativeStorage fingerprint from that same archive. The retired
        /// good must be catalogued as Armory and have zero shared stock and outstanding cargo. Supply
        /// all private rack stock with positive quantities. Preparation snapshots the claims and leaves
        /// the token inert until publication. Refusal returns a null token.</remarks>
        public bool TryPrepareArchive<TState>(VersionedSaveLoad load, byte[] expectedNativeStorageFingerprint,
            TState state, ReadOnlySpan<NativeStorageArmoryClaim> claims, out NativeStorageArmoryWorld<TState> world,
            out string reason) where TState : class
        {
            world = null;
            if (!owner.TryStageRestore(load, expectedNativeStorageFingerprint, state, claims, out var restore, out reason))
                return false;
            world = new NativeStorageArmoryWorld<TState>(owner, restore);
            return true;
        }

        /// <summary>Prepares detached empty state from the exact readable map with an absent consumer record.</summary>
        /// <remarks>Call during this owner's exact MapToPlay or EditorMap Prepared delivery with NoRecord.
        /// The framework never infers this origin from a saved-game load or a missing delivery. This
        /// phase retains no rack claims and grants no state authority before publication. Refusal
        /// returns a null token.</remarks>
        public bool TryPrepareLoadedMap<TState>(VersionedSaveLoad load, TState emptyState,
            out NativeStorageArmoryWorld<TState> world, out string reason) where TState : class
        {
            world = null;
            if (!owner.TryPrepareLoadedMap(load, emptyState, out var prepared, out reason)) return false;
            world = new NativeStorageArmoryWorld<TState>(prepared);
            return true;
        }

        /// <summary>Prepares detached empty state for the exact newly created editor world.</summary>
        /// <remarks>Call on Unity with the actual engine monitor and current EditorCreated context.
        /// This acknowledges the created origin for the exact elected participant and grants no
        /// stock authority before publication. Other protected participants acknowledge their own
        /// origins separately. Refusal returns a null token.</remarks>
        public bool TryPrepareEditorCreated<TState>(MissionContext context, TState emptyState,
            out NativeStorageArmoryWorld<TState> world, out string reason) where TState : class
        {
            world = null;
            if (!owner.TryPrepareEditorCreated(context, emptyState, out var prepared, out reason)) return false;
            world = new NativeStorageArmoryWorld<TState>(prepared);
            return true;
        }
    }

    /// <summary>One prepared private Armory state for the exact elected source and world.</summary>
    /// <remarks>Drop an unselected token to abandon its detached state. A published token may be
    /// used only in its current world and stores no live native handle. The consumer must treat
    /// selected state as immutable and stage all changes separately. These methods run no consumer
    /// callbacks inline and do not write save files.</remarks>
    public sealed class NativeStorageArmoryWorld<TState> where TState : class
    {
        private readonly IArmoryWorldBackend<TState> backend;

        internal NativeStorageArmoryWorld(IArmoryWorldBackend<TState> backend) => this.backend = backend;

        internal NativeStorageArmoryWorld(NativeStorageRuntime.PrivateArmoryCapacityOwner owner,
            NativeStoragePrivateRestore<TState> restore) : this(new ArchiveBackend(owner, restore)) { }

        /// <summary>Publishes the exact token in the completed, managed-ready single-player or editor world.</summary>
        /// <remarks>Hold the actual engine monitor. Initial map and created-editor publication requires
        /// bound shared storage and completed imports. One token wins per generation. Current replay
        /// returns AlreadyApplied and retains any later accepted state. A frozen, stale or competing
        /// publication refuses without changing stock. The first eligible new world publication adds
        /// the dormant zero-stock Armory identity needed by its first protected save.</remarks>
        public bool TryPublish(out GoodsTransactionStatus status, out string reason) =>
            backend.TryPublish(out status, out reason);

        /// <summary>Binds shared storage and publishes the exact loaded-map Armory state.</summary>
        /// <remarks>Call with the actual engine monitor in the completed managed-ready map after
        /// imports finish and outside storage mutation or capture. This can perform the ordinary
        /// shared-storage activation from the matching archive when no earlier gameplay read has
        /// bound it. A stale or incomplete token cannot start activation. If the normal shared
        /// activation succeeds and private selection subsequently refuses, that shared binding
        /// remains. An already selected current token replays with AlreadyApplied. Other token types
        /// and pending imports refuse. This method runs no consumer callbacks and writes no files.</remarks>
        public bool TryBindAndPublishLoadedMap(out GoodsTransactionStatus status, out string reason)
        {
            if (backend is NativeStorageRuntime.PrivateArmoryLoadedMap<TState> map)
                return map.TryBindAndPublish(out status, out reason);

            status = GoodsTransactionStatus.InvalidRequest;
            reason = "Shared binding requires an exact loaded-map Armory token.";
            return false;
        }

        /// <summary>Observes completion of matching foreign imports for this exact loaded map.</summary>
        /// <remarks>Hold the actual engine monitor and pass the elected participant's original
        /// Loaded delivery, once after preparing this token. An exact current map with no pending
        /// imports succeeds with a null observation and no callback. With pending imports the
        /// reservation permits existing capacity-only admission at the first matching foreign
        /// import. It grants no private state authority. The final successful import queues the
        /// callback on Unity after the import boundary. The callback receives this token under the
        /// engine monitor after session, origins, epoch and last receipt are rechecked, outside
        /// registry and import locks. The callback may then attempt TryBindAndPublishLoadedMap.
        /// There is no replay or retry on dispatcher failure. Disposing the observation before
        /// callback admission, or replacing the load generation, revokes the notification.
        /// Incorrect token kinds, receivers or a second reservation refuse with a null observation.</remarks>
        public bool TryObserveLoadedMapImportCompletion(VersionedSaveLoad load,
            Action<NativeStorageArmoryWorld<TState>> completed, out IDisposable observation, out string reason)
        {
            if (backend is NativeStorageRuntime.PrivateArmoryLoadedMap<TState> map)
                return map.TryObserveImportCompletion(this, load, completed, out observation, out reason);

            observation = null;
            reason = "Import completion requires an exact loaded-map Armory token.";
            return false;
        }

        /// <summary>Publishes empty Armory capacity for an exact completed loaded map before private state selection.</summary>
        /// <remarks>Hold the actual engine monitor in the managed-ready map. This permits matching
        /// foreign legacy imports to commit while shared observation still waits for them. It leaves
        /// private state unavailable until TryPublish succeeds. Only a loaded-map token can perform
        /// this operation. Exact current early replay succeeds. A stale or already typed token refuses.</remarks>
        public bool TryPublishCapacityOnly(out string reason)
        {
            if (backend is NativeStorageRuntime.PrivateArmoryLoadedMap<TState> map)
                return map.TryPublishCapacityOnly(out reason);

            reason = "Capacity-only publication requires an exact loaded-map Armory token.";
            return false;
        }

        /// <summary>Reads the selected state for the exact current token under the actual engine monitor.</summary>
        /// <remarks>Refusal returns a null state. Resolve the reference for each operation, including
        /// the enrolled protected capture. A later accepted replacement or load detaches an old
        /// reference. Reading a reference grants no native or command authorization.</remarks>
        public bool TryReadCurrent(out TState state, out string reason) =>
            backend.TryReadCurrent(out state, out reason);

        /// <summary>Atomically selects a new detached state and the changed claims for its rack totals.</summary>
        /// <remarks>Hold the actual engine monitor in the current, idle world outside native add-goods
        /// and protected capture. Supply the exact current state reference, a different detached
        /// replacement, and final totals for only the changed slots. Each slot occurs once. A zero
        /// removes that exact prior identity. Positive increases require the live building identity and
        /// enough combined native and virtual capacity. Empty changes allow a state-only replacement.
        /// Input is used synchronously. Stale state, source, world, capacity or shared publication
        /// refuses without publishing either the replacement or claims. Resolve the state afresh after
        /// success or refusal.</remarks>
        public bool TryReplaceCurrent(TState expectedState, TState replacementState,
            ReadOnlySpan<NativeStorageArmoryClaim> changes, out string reason) =>
            backend.TryReplaceCurrent(expectedState, replacementState, changes, out reason);

        // The generic archive token retains its existing shape and authority.
        private sealed class ArchiveBackend : IArmoryWorldBackend<TState>
        {
            private readonly NativeStorageRuntime.PrivateArmoryCapacityOwner owner;
            private readonly NativeStoragePrivateRestore<TState> restore;

            internal ArchiveBackend(NativeStorageRuntime.PrivateArmoryCapacityOwner owner, NativeStoragePrivateRestore<TState> restore)
            { this.owner = owner; this.restore = restore; }

            public bool TryPublish(out GoodsTransactionStatus status, out string reason) => restore.TryPublish(out status, out reason);

            public bool TryReadCurrent(out TState state, out string reason) => restore.TryReadCurrent(out state, out reason);

            public bool TryReplaceCurrent(TState expectedState, TState replacementState,
                ReadOnlySpan<NativeStorageArmoryClaim> changes, out string reason) =>
                owner.TryReplaceCurrent(restore, expectedState, replacementState, changes, out reason);
        }
    }

    internal interface IArmoryWorldBackend<TState> where TState : class
    {
        bool TryPublish(out GoodsTransactionStatus status, out string reason);
        bool TryReadCurrent(out TState state, out string reason);
        bool TryReplaceCurrent(TState expectedState, TState replacementState,
            ReadOnlySpan<NativeStorageArmoryClaim> changes, out string reason);
    }
}
