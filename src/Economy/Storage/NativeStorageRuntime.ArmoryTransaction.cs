using System;
using System.Threading;
using APIShared.Savegames;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        // An elected Armory mutation retains the exact immutable private
        // selection and the shared publication from which the plan was built.
        // The normal path carries default and takes no additional locks.
        internal readonly struct ArmoryTransaction
        {
            private readonly NativeStorageRuntime runtime;
            private readonly PrivateArmoryCapacityOwner owner;
            private readonly PrivateRestoreSet set;
            private readonly PrivateRestoreSelection selection;
            private readonly object world, physical, cargo;
            private readonly NativeStorageState storage;
            private readonly long session;

            private ArmoryTransaction(NativeStorageRuntime runtime, PrivateArmoryCapacityOwner owner,
                PrivateRestoreSet set, PrivateRestoreSelection selection, object world, long session)
            {
                this.runtime = runtime; this.owner = owner; this.set = set; this.selection = selection;
                this.world = world; this.session = session;
                storage = runtime.state;
                physical = storage?.PublicationIdentity;
                cargo = storage?.CargoPublicationIdentity;
            }

            internal bool IsElected => runtime != null;
            internal bool CanPrepare => !IsElected || selection != null;
            internal NativeStoragePrivateArmoryOccupancy Occupancy => selection?.ArmoryClaims.Index;

            internal static ArmoryTransaction Capture(NativeStorageRuntime runtime, object world, StoragePool pool)
            {
                if (pool != StoragePool.Armory) return default;
                return CaptureElected(runtime, Volatile.Read(ref runtime.privateArmoryCapacityOwner), world);
            }

            internal static ArmoryTransaction CaptureBatch(NativeStorageRuntime runtime, NativeStorageBatch batch)
            {
                var elected = Volatile.Read(ref runtime.privateArmoryCapacityOwner);
                if (elected == null) return default;
                for (int index = 0; index < batch.Count; index++)
                    if (batch[index].Expected.Kind == StoragePool.Armory)
                        return CaptureElected(runtime, elected, batch.World);
                return default;
            }

            internal static bool TryCaptureImport(NativeStorageRuntime runtime, object world,
                NativeStorageImportPlan plan, out ArmoryTransaction transaction, out string reason)
            {
                var elected = Volatile.Read(ref runtime.privateArmoryCapacityOwner);
                transaction = CaptureElected(runtime, elected, world);
                if (elected != null && (ReferenceEquals(elected.Participant, plan.Participant) || !transaction.CanPrepare))
                { reason = "The exact elected private Armory selection must precede other legacy imports."; return false; }
                reason = string.Empty;
                return true;
            }

            private static ArmoryTransaction CaptureElected(NativeStorageRuntime runtime, PrivateArmoryCapacityOwner owner, object world)
            {
                if (owner == null) return default;
                var selected = Volatile.Read(ref runtime.privateRestoreSet);
                long activeSession = runtime.stagedSession;
                PrivateRestoreSelection entry = null;
                if (selected != null && selected.Selections.TryGetValue(owner.Retirement, out var candidate) &&
                    candidate.ArmoryClaims != null && ReferenceEquals(candidate.ConsumerSource, owner.Participant.PreparedSource) &&
                    runtime.IsCurrentPrivateRestoreSelection(selected, candidate, owner.NativeSource, activeSession, world))
                    entry = candidate;
                return new ArmoryTransaction(runtime, owner, selected, entry, world, activeSession);
            }

            // Native re-probes stay above the registry lease. In particular, a
            // probe to a replaced slot cannot validate an old prepared change.
            internal bool ConfirmDestination(NativeStorageProbe expected, out string reason)
            {
                reason = string.Empty;
                if (!IsElected) return true;
                var current = runtime.readProbe(expected.Slot);
                if (current.IsLive && NativeStorageBatch.SameIdentity(expected, current) &&
                    current.NativeUsed == expected.NativeUsed && current.Capacity == expected.Capacity) return true;
                reason = "The exact destination or its native occupancy changed during the Armory transaction.";
                return false;
            }

            private bool HasCurrentSelection() =>
                selection != null && ReferenceEquals(world, MissionLifecycleService.NativeWorld) &&
                ReferenceEquals(owner, Volatile.Read(ref runtime.privateArmoryCapacityOwner)) &&
                ReferenceEquals(set, Volatile.Read(ref runtime.privateRestoreSet)) &&
                runtime.IsCurrentPrivateRestoreSelection(set, selection, owner.NativeSource, session, world);

            private bool IsCurrent() =>
                HasCurrentSelection() && storage != null && ReferenceEquals(runtime.state, storage) &&
                ReferenceEquals(storage.PublicationIdentity, physical) && ReferenceEquals(storage.CargoPublicationIdentity, cargo) &&
                ReferenceEquals(world, Volatile.Read(ref runtime.boundWorld)) &&
                runtime.productionSave == null && !runtime.HasPendingImports && NativeStorageNativeRuntime.B6100Depth == 0;

            // The import owns its separate staged/current shared state, pending
            // cohort and original receipts. Recheck only this exact attached capacity
            // revision under the final import lease, before the first effect.
            internal bool ValidateInImportLease(out string reason)
            {
                reason = string.Empty;
                if (!IsElected) return true;
                if (!HasCurrentSelection() || selection.NativeCreatedOrigin != null)
                { reason = "Legacy import requires the exact elected archived private Armory selection."; return false; }
                var registry = owner.NativeSource.Registry;
                return registry.ValidatePrivateArmoryConsumerInLease(owner.NativeSource,
                    selection.NativeOrigin, world, session, out reason) &&
                    registry.ValidatePrivateArmoryConsumerInLease(owner.Participant.PreparedSource,
                    selection.ConsumerOrigin, world, session, out reason);
            }

            // Existing callers already hold the real engine monitor. Hold import
            // synchronization and the protected registry continuously through the
            // assignment-only raw wallet/cargo and storage publish aperture.
            internal bool TryAcquire(out CommitLease commit, out string reason)
            {
                commit = default; reason = string.Empty;
                if (!IsElected) return true;
                if (runtime.engine == null || !Monitor.IsEntered(runtime.engine))
                { reason = "The actual engine monitor must protect the elected Armory transaction."; return false; }
                var gate = runtime.importSync;
                CriticalImportCommitLease registryLease = null;
                bool transferred = false;
                Monitor.Enter(gate);
                try
                {
                    if (!IsCurrent())
                    { reason = "The elected private Armory capacity changed before storage publication."; return false; }
                    var registry = owner.NativeSource.Registry;
                    if (!registry.TryAcquireCriticalWorldPublication(owner.NativeSource, selection.NativeOrigin,
                        selection.NativeCreatedOrigin, world, session, out registryLease, out reason)) return false;
                    if (!registry.ValidatePrivateArmoryConsumerInLease(owner.Participant.PreparedSource,
                        selection.ConsumerOrigin, selection.ConsumerCreatedOrigin, world, session, out reason)) return false;
                    if (!IsCurrent())
                    { reason = "The elected private Armory capacity changed at storage publication."; return false; }
                    commit = new CommitLease(gate, registryLease);
                    transferred = true;
                    return true;
                }
                finally
                {
                    if (!transferred)
                    {
                        registryLease?.Dispose();
                        Monitor.Exit(gate);
                    }
                }
            }

            // Internal single-use scope. Existing commit owners consume one
            // returned local and release the registry before import synchronization.
            internal readonly struct CommitLease : IDisposable
            {
                private readonly object gate;
                private readonly CriticalImportCommitLease registry;
                internal CommitLease(object gate, CriticalImportCommitLease registry)
                { this.gate = gate; this.registry = registry; }
                public void Dispose()
                {
                    if (gate == null) return;
                    registry.Dispose();
                    Monitor.Exit(gate);
                }
            }
        }
    }
}
