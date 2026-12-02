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

        private sealed class PrivateRestoreSet
        {
            internal readonly long Generation;
            internal readonly Dictionary<NativeStorageRetirement, PrivateRestoreSelection> Selections;

            internal PrivateRestoreSet(long generation, PrivateRestoreSet previous,
                NativeStorageRetirement handle, PrivateRestoreSelection selection)
            {
                Generation = generation;
                Selections = previous?.Generation == generation
                    ? new Dictionary<NativeStorageRetirement, PrivateRestoreSelection>(previous.Selections)
                    : new Dictionary<NativeStorageRetirement, PrivateRestoreSelection>();
                Selections.Add(handle, selection);
            }
        }

        private sealed class PrivateRestoreSelection
        {
            internal readonly object Token;
            internal readonly VersionedSavePreparedOrigin NativeOrigin;
            internal readonly WeakReference<object> World;
            internal readonly long NativeEpoch;

            internal PrivateRestoreSelection(object token, VersionedSavePreparedOrigin nativeOrigin, object world, long nativeEpoch)
            {
                Token = token; NativeOrigin = nativeOrigin;
                World = new WeakReference<object>(world); NativeEpoch = nativeEpoch;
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
                if (!current.TryValidateRetiredTarget(token.Handle.Good, out reason)) return false;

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
                    var entry = new PrivateRestoreSelection(token, nativeOrigin, world, nativeEpoch);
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
            if (!OwnsRetirement(token.Handle))
            { reason = "The exact retirement handle and actual engine monitor are required."; return false; }

            var selected = Volatile.Read(ref privateRestoreSet);
            var consumer = token.ConsumerOrigin;
            if (selected == null || selected.Generation != consumer.Generation ||
                !selected.Selections.TryGetValue(token.Handle, out var entry) || !ReferenceEquals(entry.Token, token))
            { reason = "This private state is not selected."; return false; }
            if (blocked || !TryGetPrivateRestoreClock(token.SessionId, out var clock) ||
                !MatchesPrivateRestoreWorld(entry, clock.World, WorkerProductionWorldSafety.Generation) ||
                !ReferenceEquals(entry.NativeOrigin, preparedStorageOrigin) ||
                !consumer.Completed || !entry.NativeOrigin.Completed ||
                !ReferenceEquals(clock, MissionLifecycleService.NativeClock) ||
                consumer.Generation != token.NativeSource.Registry.CurrentGeneration)
            { reason = "The selected private state has lost its source or native world."; return false; }

            current = token.State; reason = string.Empty; return true;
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
