using System;
using System.Threading;
using APIShared.Internal;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // One elected Armory owner can retain one request in the current load
        // generation. Only an actual final import can post it. No tick checks it.
        private LoadedMapImportObservation loadedMapImportObservation;

        private sealed class LoadedMapImportObservation : IDisposable
        {
            internal readonly PrivateArmoryCapacityOwner Owner;
            internal readonly VersionedSavePreparedOrigin Consumer, Native;
            internal readonly long Session;
            internal readonly object Token;
            internal readonly Action Notify;
            internal Action Handler;
            internal NativeStorageImportPlan LastImport;
            internal object World;
            internal long Epoch;

            internal LoadedMapImportObservation(PrivateArmoryCapacityOwner owner, VersionedSavePreparedOrigin consumer,
                VersionedSavePreparedOrigin native, long session, object token, Action handler)
            {
                Owner = owner; Consumer = consumer; Native = native; Session = session;
                Token = token; Handler = handler; Notify = Dispatch;
            }

            private void Dispatch() => Owner.Retirement.Runtime.DeliverLoadedMapImportCompletion(this);

            public void Dispose() => Owner.Retirement.Runtime.CancelLoadedMapImportObservation(this);
        }

        private bool TryObserveLoadedMapImports<TState>(PrivateArmoryLoadedMap<TState> token,
            NativeStorageArmoryWorld<TState> handle, VersionedSaveLoad load, Action<NativeStorageArmoryWorld<TState>> completed,
            out IDisposable observation, out string reason) where TState : class
        {
            observation = null;
            var owner = token.Owner;
            var native = preparedStorageOrigin;
            if (completed == null || !OwnsRetirement(owner.Retirement) || !ready || blocked || preparedCreatedWorld ||
                !ReferenceEquals(owner, Volatile.Read(ref privateArmoryCapacityOwner)) || native == null ||
                token.Session != stagedSession || token.Session != MissionLifecycleService.ExecutingSessionId ||
                token.Session != load?.MissionSessionId || load.Source != token.Origin.LoadSource)
            { reason = "An exact loaded-map Armory callback under the engine monitor is required."; return false; }

            lock (importSync)
            {
                if (importGeneration != token.Origin.Generation || !ReferenceEquals(native, preparedStorageOrigin))
                { reason = "The matching import generation or native source changed."; return false; }
                if (!owner.NativeSource.Registry.TryValidatePrivateArmoryLoadedReceiver(token.Origin, native, load, out reason))
                    return false;
                if (pendingImports.Length == 0) return true;
                if (loadedMapImportObservation != null || !UnityMainThreadDispatch.IsInitialized)
                { reason = "A free loaded-map observation and initialized Unity dispatcher are required."; return false; }
                var request = new LoadedMapImportObservation(owner, token.Origin, native, token.Session, token,
                    () => completed(handle));
                Volatile.Write(ref loadedMapImportObservation, request);
                observation = request;
                return true;
            }
        }

        private bool TryPublishObservedMapCapacity(object world, NativeStorageImportPlan plan)
        {
            var observed = Volatile.Read(ref loadedMapImportObservation);
            if (observed == null) return false;
            lock (importSync)
            {
                if (!ReferenceEquals(observed, loadedMapImportObservation) || observed.LastImport != null ||
                    observed.Session != plan.MissionSessionId || observed.Consumer.Generation != plan.Origin.Generation ||
                    !ReferenceEquals(observed.Native, preparedStorageOrigin) ||
                    ReferenceEquals(observed.Owner.Participant, plan.Participant) ||
                    !TryGetPrivateRestoreClock(observed.Session, out var clock) || !ReferenceEquals(world, clock.World)) return false;
                // The existing capacity-only publisher validates the exact absence, both
                // archive origins and the completed pending cohort before it exposes capacity.
                return TryPublishEmptyPrivateArmoryCapacity(observed.Owner, observed.Consumer, observed.Session, out _);
            }
        }

        // Called inside the final import publication lease, with no user code or allocation.
        private LoadedMapImportObservation MarkLoadedMapImportCompletion(object world, NativeStorageImportPlan plan)
        {
            var observed = loadedMapImportObservation;
            if (observed == null || observed.LastImport != null || observed.Session != plan.MissionSessionId ||
                observed.Consumer.Generation != plan.Origin.Generation ||
                !ReferenceEquals(observed.Native, preparedStorageOrigin) ||
                ReferenceEquals(observed.Owner.Participant, plan.Participant)) return null;
            observed.LastImport = plan;
            observed.World = world;
            observed.Epoch = WorkerProductionWorldSafety.Generation;
            return observed;
        }

        private static void QueueLoadedMapImportCompletion(LoadedMapImportObservation observed)
        {
            if (observed == null) return;
            try
            {
                // Post even when the importer is on Unity. Its preallocated actor state
                // assignment still follows the returning import call under the engine gate.
                if (UnityMainThreadDispatch.TryEnqueue(observed.Notify)) return;
            }
            catch (Exception)
            {
                // Dispatch is best effort after commit. It cannot change an Applied receipt.
            }
            observed.Dispose();
        }

        private void CancelLoadedMapImportObservation(LoadedMapImportObservation observed)
        {
            lock (importSync)
            {
                if (!ReferenceEquals(observed, loadedMapImportObservation)) return;
                Volatile.Write(ref loadedMapImportObservation, null);
                observed.Handler = null;
            }
        }

        private void DeliverLoadedMapImportCompletion(LoadedMapImportObservation observed)
        {
            var gate = engine;
            if (gate == null) { observed.Dispose(); return; }
            lock (gate)
            {
                Action handler;
                lock (importSync)
                {
                    if (!ReferenceEquals(observed, loadedMapImportObservation)) return;
                    handler = observed.Handler;
                    CancelLoadedMapImportObservation(observed);
                    var owner = observed.Owner;
                    var plan = observed.LastImport;
                    var selected = Volatile.Read(ref privateRestoreSet);
                    if (handler == null || plan == null || !OwnsRetirement(owner.Retirement) || !CanReplacePrivateArmoryState() ||
                        importGeneration != observed.Consumer.Generation || !ReferenceEquals(importWorld, observed.World) ||
                        completedImports == null || !completedImports.TryGetValue(plan.Participant, out var committed) ||
                        !ReferenceEquals(committed, plan) ||
                        !ReferenceEquals(observed.Native, preparedStorageOrigin) ||
                        !TryGetPrivateRestoreClock(observed.Session, out var clock) || !ReferenceEquals(clock.World, observed.World) ||
                        observed.Epoch != WorkerProductionWorldSafety.Generation || selected?.Generation != observed.Consumer.Generation ||
                        !selected.Selections.TryGetValue(owner.Retirement, out var entry) ||
                        !ReferenceEquals(entry.ConsumerOrigin, observed.Consumer) || !ReferenceEquals(entry.NativeOrigin, observed.Native) ||
                        (entry.Token != null && !ReferenceEquals(entry.Token, observed.Token)) ||
                        !MatchesPrivateRestoreWorld(entry, observed.World, observed.Epoch)) return;
                    var registry = owner.NativeSource.Registry;
                    if (!registry.TryAcquireCriticalWorldPublication(owner.NativeSource, observed.Native, null, observed.World,
                        observed.Session, out var lease, out _)) return;
                    using (lease)
                    {
                        if (!registry.ValidatePrivateArmoryArchiveAbsenceInLease(owner.Participant.PreparedSource,
                            observed.Consumer, observed.World, observed.Session, out _)) return;
                    }
                }
                // The consumer can now publish the exact token. Its typed API rechecks
                // the world again if metadata changed after releasing the registry lease.
                handler();
            }
        }
    }
}
