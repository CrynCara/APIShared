using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Goods;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // A generation owns one immutable table. Candidate dictionaries are built
        // before the registry lease. Readers need only the engine monitor and the
        // selected generation and origin checks.
        private PrivateRestoreSet privateRestoreSet;
        // Only the engine-bound private operation changes this guard.
        private bool privateArmoryReplacementInProgress;

        private sealed class PrivateRestoreSet
        {
            internal readonly long Generation;
            internal readonly Dictionary<NativeStorageRetirement, PrivateRestoreSelection> Selections;

            internal PrivateRestoreSet(long generation, PrivateRestoreSet previous,
                NativeStorageRetirement handle, PrivateRestoreSelection selection, bool replace = false)
            {
                Generation = generation;
                Selections = previous?.Generation == generation
                    ? new Dictionary<NativeStorageRetirement, PrivateRestoreSelection>(previous.Selections)
                    : new Dictionary<NativeStorageRetirement, PrivateRestoreSelection>();
                if (replace) Selections[handle] = selection;
                else Selections.Add(handle, selection);
            }
        }

        private sealed class PrivateRestoreSelection
        {
            internal readonly object Token, State;
            internal readonly VersionedSavePreparedOrigin NativeOrigin, ConsumerOrigin;
            internal readonly VersionedSaveCriticalCreatedWorldOrigin NativeCreatedOrigin, ConsumerCreatedOrigin;
            internal VersionedSavePreparedSource ConsumerSource => ConsumerOrigin?.Source ?? ConsumerCreatedOrigin.Source;
            internal readonly WeakReference<object> World;
            internal readonly long NativeEpoch;
            internal readonly PrivateArmoryRestoreClaims ArmoryClaims;

            internal PrivateRestoreSelection(object token, VersionedSavePreparedOrigin nativeOrigin,
                VersionedSavePreparedOrigin consumerOrigin, object world, long nativeEpoch, PrivateArmoryRestoreClaims armoryClaims,
                object state = null)
            {
                Token = token; State = state; ArmoryClaims = armoryClaims; NativeOrigin = nativeOrigin; ConsumerOrigin = consumerOrigin;
                World = new WeakReference<object>(world); NativeEpoch = nativeEpoch;
            }

            internal PrivateRestoreSelection(object token, object state, VersionedSaveCriticalCreatedWorldOrigin nativeOrigin,
                VersionedSaveCriticalCreatedWorldOrigin consumerOrigin, object world, long nativeEpoch)
            {
                Token = token; State = state; ArmoryClaims = new PrivateArmoryRestoreClaims(null);
                NativeCreatedOrigin = nativeOrigin; ConsumerCreatedOrigin = consumerOrigin;
                World = new WeakReference<object>(world); NativeEpoch = nativeEpoch;
            }

            internal PrivateRestoreSelection(PrivateRestoreSelection previous, object state, PrivateArmoryRestoreClaims armoryClaims)
            {
                Token = previous.Token; State = state; ArmoryClaims = armoryClaims;
                NativeOrigin = previous.NativeOrigin; ConsumerOrigin = previous.ConsumerOrigin;
                NativeCreatedOrigin = previous.NativeCreatedOrigin; ConsumerCreatedOrigin = previous.ConsumerCreatedOrigin;
                World = previous.World; NativeEpoch = previous.NativeEpoch;
            }
        }

        // The registry notifies outside its monitor. importSync serializes this
        // cleanup with publication. A later generation stays visible to readers
        // even when its notification has not yet acquired this lock.
        private void ReleasePrivateRestoresBefore(long generation)
        {
            if (privateRestoreSet?.Generation < generation)
                Volatile.Write(ref privateRestoreSet, null);
        }

        internal bool TryPublishPrivateRestore<TState>(NativeStoragePrivateRestore<TState> token,
            out GoodsTransactionStatus status, out string reason) where TState : class
        {
            status = GoodsTransactionStatus.InvalidRequest;
            if (!OwnsRetirement(token.Handle))
            { reason = "The exact retirement handle and actual engine monitor are required."; return false; }

            lock (importSync)
            {
                var elected = privateArmoryCapacityOwner;
                if (elected != null && ReferenceEquals(elected.Retirement, token.Handle) &&
                    (token.ArmoryClaims == null || !ReferenceEquals(token.ConsumerOrigin.Source, elected.Participant.PreparedSource)))
                { reason = "Only the elected protected Armory source can select this retirement handle."; return false; }
                var source = RetirementSource;
                var nativeOrigin = preparedStorageOrigin;
                var checkpointEngine = WorkerProductionWorldSafety.EngineGate;
                long generation = token.ConsumerOrigin.Generation;
                if (source == null || !ReferenceEquals(source, token.NativeSource) ||
                    nativeOrigin == null || !nativeOrigin.HasRecord || nativeOrigin.Generation != generation ||
                    source.Registry.CurrentGeneration != generation || !ReferenceEquals(checkpointEngine, engine))
                { reason = "The matching protected storage origin and engine generation are required."; return false; }
                if (!RetirementContext(out object world, out NativeStorageState current, out reason)) return false;
                if (stagedSession != token.SessionId || !nativeOrigin.Completed ||
                    !TryGetPrivateRestoreClock(token.SessionId, out var clock) || !ReferenceEquals(clock.World, world))
                { reason = "The exact managed-ready archive mission is required."; return false; }
                StoragePool? requiredPool = token.ArmoryClaims == null ? (StoragePool?)null : StoragePool.Armory;
                if (!current.TryValidateRetiredTarget(token.Handle.Good, requiredPool, out reason)) return false;

                long nativeEpoch = WorkerProductionWorldSafety.Generation;
                var selected = privateRestoreSet;
                PrivateRestoreSelection prior = null;
                bool repeat = selected?.Generation == generation &&
                    selected.Selections.TryGetValue(token.Handle, out prior);
                PrivateRestoreSet candidate = null;
                if (repeat)
                {
                    if (!ReferenceEquals(prior.Token, token) || !MatchesPrivateRestoreWorld(prior, world, nativeEpoch) ||
                        !ReferenceEquals(prior.NativeOrigin, nativeOrigin))
                    { reason = "Another or superseded private selection owns this retirement generation."; return false; }
                }
                else
                {
                    var entry = new PrivateRestoreSelection(token, nativeOrigin, token.ConsumerOrigin, world, nativeEpoch,
                        token.ArmoryClaims, token.State);
                    candidate = new PrivateRestoreSet(generation, selected, token.Handle, entry);
                }

                // Native epoch transitions use the same engine monitor. No native
                // query, allocation or callback belongs inside the registry lease.
                if (WorkerProductionWorldSafety.Generation != nativeEpoch ||
                    !ReferenceEquals(clock, MissionLifecycleService.NativeClock) ||
                    !ReferenceEquals(nativeOrigin, preparedStorageOrigin))
                { reason = "The archive world changed before private publication."; return false; }
                var registry = source.Registry;
                if (!registry.TryAcquireStorageRetirementCommit(source, nativeOrigin, world, token.SessionId, true,
                    out var lease, out reason)) return false;
                using (lease)
                {
                    if (!registry.ValidatePrivateRetirementRestore(token.ConsumerOrigin, nativeOrigin,
                        token.NativeRecordDigest, world, token.SessionId, out reason)) return false;
                    if (!ReferenceEquals(clock, MissionLifecycleService.NativeClock))
                    { reason = "The managed-ready world changed before private publication."; return false; }
                    if (!repeat) Volatile.Write(ref privateRestoreSet, candidate);
                }
                status = repeat ? GoodsTransactionStatus.AlreadyApplied : GoodsTransactionStatus.Applied;
                reason = string.Empty; return true;
            }
        }

        internal bool TryReadPrivateRestore<TState>(NativeStoragePrivateRestore<TState> token,
            out TState current, out string reason) where TState : class
        {
            current = null;
            if (!TryReadPrivateRestoreSelection(token, out _, out var selected, out reason)) return false;
            current = (TState)selected.State;
            return true;
        }

        // Only a published exact source may supply Armory capacity. True with a
        // null index is an actual empty prepared snapshot. Ordinary or obsolete
        // selections return false, so an elected caller cannot interpret absence as zero.
        internal bool TryReadPrivateArmoryRestore<TState>(NativeStoragePrivateRestore<TState> token,
            out NativeStoragePrivateArmoryOccupancy occupancy, out string reason) where TState : class
        {
            occupancy = null;
            if (!TryReadPrivateRestoreSelection(token, out _, out var selected, out reason)) return false;
            if (selected.ArmoryClaims == null)
            { reason = "The selected private state supplies no Armory claims."; return false; }
            occupancy = selected.ArmoryClaims.Index;
            return true;
        }

        private bool TryReadPrivateRestoreSelection<TState>(NativeStoragePrivateRestore<TState> token,
            out PrivateRestoreSet selected, out PrivateRestoreSelection selection, out string reason) where TState : class
        {
            selected = null; selection = null;
            if (!OwnsRetirement(token.Handle))
            { reason = "The exact retirement handle and actual engine monitor are required."; return false; }

            selected = Volatile.Read(ref privateRestoreSet);
            var consumer = token.ConsumerOrigin;
            if (selected == null || selected.Generation != consumer.Generation ||
                !selected.Selections.TryGetValue(token.Handle, out var entry) || !ReferenceEquals(entry.Token, token))
            { reason = "This private state is not selected."; return false; }
            if (!IsCurrentPrivateRestoreSelection(selected, entry, token.NativeSource, token.SessionId, null))
            { reason = "The selected private state has lost its source or native world."; return false; }

            selection = entry; reason = string.Empty; return true;
        }

        private bool TryReplacePrivateArmoryState<TState>(PrivateArmoryCapacityOwner owner,
            NativeStoragePrivateRestore<TState> token, TState expectedState, TState replacementState,
            ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim> changes, out string reason) where TState : class
        {
            if (token == null || !ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) ||
                !ReferenceEquals(owner.Retirement, token.Handle) || !OwnsRetirement(token.Handle))
            { reason = "The elected Armory owner, exact token and actual engine monitor are required."; return false; }
            if (!CanPreparePrivateArmoryReplacement(expectedState, replacementState, changes.Length, out reason) ||
                !TryReadPrivateRestoreSelection(token, out var selected, out var current, out reason)) return false;
            return TryReplaceSelectedPrivateArmoryState(owner, selected, current, expectedState, replacementState,
                changes, out reason);
        }

        private bool CanPreparePrivateArmoryReplacement(object expectedState, object replacementState, int changeCount,
            out string reason)
        {
            if (privateArmoryReplacementInProgress || !CanReplacePrivateArmoryState())
            { reason = "Replace private Armory state only in an idle, bound world outside native add-goods."; return false; }
            if (expectedState == null || replacementState == null || ReferenceEquals(expectedState, replacementState) ||
                changeCount > NativeStoragePrivateArmoryOccupancy.MaximumLiveChanges)
            { reason = "A distinct detached state and bounded rack changes are required."; return false; }
            reason = string.Empty;
            return true;
        }

        private bool TryReplaceSelectedPrivateArmoryState(PrivateArmoryCapacityOwner owner,
            PrivateRestoreSet selected, PrivateRestoreSelection current, object expectedState, object replacementState,
            ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim> changes, out string reason)
        {
            // Each entrance validates its exact token before reaching this path.
            // The common witness pins that selection, its actual origin pair and
            // the shared NativeStorage publication through the final assignment.
            if (current.ArmoryClaims == null || !ReferenceEquals(current.ConsumerSource, owner.Participant.PreparedSource) ||
                !ReferenceEquals(current.State, expectedState))
            { reason = "The exact elected source must still select the expected state."; return false; }

            var world = MissionLifecycleService.NativeWorld;
            var shared = state;
            var witness = ArmoryTransaction.Capture(this, world, StoragePool.Armory);
            if (!witness.IsElected || !witness.CanPrepare || !ReferenceEquals(selected, Volatile.Read(ref privateRestoreSet)))
            { reason = "The exact shared world and private selection are required."; return false; }

            privateArmoryReplacementInProgress = true;
            try
            {
                // Consume caller-owned data before any trusted probe can reenter.
                Span<NativeStoragePrivateArmoryOccupancy.Claim> ownedChanges = changes.Length <= 16
                    ? stackalloc NativeStoragePrivateArmoryOccupancy.Claim[changes.Length]
                    : new NativeStoragePrivateArmoryOccupancy.Claim[changes.Length];
                changes.CopyTo(ownedChanges);
                var previous = current.ArmoryClaims.Index;
                if (!NativeStoragePrivateArmoryOccupancy.TryApplyLiveChanges(previous, ownedChanges, out var next, out reason) ||
                    !TryConfirmPrivateArmoryIncreases(shared, witness, previous, ownedChanges, out reason)) return false;

                var claims = ReferenceEquals(previous, next) ? current.ArmoryClaims : new PrivateArmoryRestoreClaims(next);
                var replacement = new PrivateRestoreSelection(current, replacementState, claims);
                var candidate = new PrivateRestoreSet(selected.Generation, selected, owner.Retirement, replacement, replace: true);
                if (!witness.TryAcquire(out var lease, out reason)) return false;
                using (lease)
                {
                    // The witness pins the exact private table and both shared
                    // publication stamps after all reads. Reject a prepared shared
                    // operation even if its publication stamp has not changed yet.
                    if (!CanReplacePrivateArmoryState() || !ReferenceEquals(selected, Volatile.Read(ref privateRestoreSet)))
                    { reason = "The private or shared Armory operation changed before publication."; return false; }
                    Volatile.Write(ref privateRestoreSet, candidate);
                }
                reason = string.Empty;
                return true;
            }
            finally { privateArmoryReplacementInProgress = false; }
        }

        private bool CanReplacePrivateArmoryState() =>
            IsCurrentWorldReady && state != null && !state.HasPreparedPublication &&
            productionSave == null && NativeStorageNativeRuntime.B6100Depth == 0;

        private bool TryConfirmPrivateArmoryIncreases(NativeStorageState shared, ArmoryTransaction witness,
            NativeStoragePrivateArmoryOccupancy previous, ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim> changes,
            out string reason)
        {
            Span<NativeStorageProbe> destinations = changes.Length <= 16
                ? stackalloc NativeStorageProbe[changes.Length] : new NativeStorageProbe[changes.Length];
            int count = 0;
            foreach (var change in changes)
            {
                int increase = change.Quantity - (previous?.GetQuantity(change) ?? 0);
                if (increase <= 0) continue;
                var probe = readProbe(change.Slot);
                if (!probe.IsLive || probe.Kind != StoragePool.Armory || probe.Slot != change.Slot ||
                    probe.GlobalId != change.GlobalId || probe.PlayerId != change.Player)
                { reason = "The increased claim requires the exact current Armory."; return false; }
                int occupied = shared.GetOccupied(probe.Slot, probe.GlobalId, probe.PlayerId, probe.Kind);
                if (!NativeStoragePrivateArmoryOccupancy.TryQuote(probe, occupied, previous, out var quote) ||
                    increase > quote.Available)
                { reason = "The private increase exceeds current combined Armory capacity."; return false; }
                destinations[count++] = probe;
            }
            for (int index = 0; index < count; index++)
                if (!witness.ConfirmDestination(destinations[index], out reason)) return false;
            reason = string.Empty;
            return true;
        }

        // The cold selection uses a registry lease. Hot readers retain the immutable
        // entry and confirm both origin completion and the current generation after
        // the world/epoch checks, including the interval before observer cleanup.
        private bool IsCurrentPrivateRestoreSelection(PrivateRestoreSet selected, PrivateRestoreSelection entry,
            VersionedSavePreparedSource nativeSource, long sessionId, object expectedWorld)
        {
            if (blocked || !TryGetPrivateRestoreClock(sessionId, out var clock) ||
                (expectedWorld != null && !ReferenceEquals(expectedWorld, clock.World)) ||
                !MatchesPrivateRestoreWorld(entry, clock.World, WorkerProductionWorldSafety.Generation))
                return false;
            bool originsCurrent = entry.NativeCreatedOrigin == null
                ? ReferenceEquals(entry.NativeOrigin, preparedStorageOrigin) && entry.ConsumerOrigin.Completed && entry.NativeOrigin.Completed
                : preparedCreatedWorld && clock.Context.StartKind == MissionStartKind.EditorCreated &&
                    ReferenceEquals(entry.NativeCreatedOrigin, preparedCreatedOrigin) &&
                    entry.ConsumerCreatedOrigin.IsCurrent && entry.NativeCreatedOrigin.IsCurrent;
            return originsCurrent && ReferenceEquals(clock, MissionLifecycleService.NativeClock) &&
                selected.Generation == nativeSource.Registry.CurrentGeneration;
        }

        private bool TryGetPrivateRestoreClock(long sessionId, out MissionLifecycleState.NativeClockState clock)
        {
            clock = MissionLifecycleService.NativeClock;
            // The native load can complete before the managed Ready transition.
            // A current clock must identify the actual started mission context.
            return ReferenceEquals(WorkerProductionWorldSafety.EngineGate, engine) &&
                !WorkerProductionWorldSafety.IsFaulted && clock?.World != null && sessionId > 0 &&
                MissionLifecycleService.HasStartedMission &&
                ReferenceEquals(clock.Context, MissionLifecycleService.ActiveContext) &&
                clock.Context.SessionId == sessionId && clock.World.Mission == sessionId &&
                clock.Context.Mode.Kind != GameModes.GameModeKind.Unknown &&
                !clock.Context.Mode.IsRealMultiplayer && !clock.Context.Mode.HasConflictingCustomizedOrigin;
        }

        private static bool MatchesPrivateRestoreWorld(PrivateRestoreSelection entry, object world, long nativeEpoch) =>
            world != null && entry.NativeEpoch == nativeEpoch &&
            entry.World.TryGetTarget(out object selectedWorld) && ReferenceEquals(selectedWorld, world);
    }
}
