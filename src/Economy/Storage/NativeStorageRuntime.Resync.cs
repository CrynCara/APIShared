using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using APIShared.Multiplayer;

namespace APIShared.Economy
{
    internal sealed unsafe partial class NativeStorageRuntime
    {
        private const int StorageRepairCatalogOffset = 1 + sizeof(int);
        private const int StorageRepairHeaderBytes = StorageRepairCatalogOffset + NativeStorageState.ActiveCatalogDigestBytes;
        private const byte PassiveStorageRepair = 0;
        private const byte ActiveStorageRepair = 1;
        private const byte BlockedStorageRepair = 2;

        private sealed class StorageRepairCandidate
        {
            internal readonly NativeStorageState State;
            internal readonly object World;
            internal readonly bool CapacityDemand;

            internal StorageRepairCandidate(NativeStorageState state, object world)
            {
                State = state;
                World = world;
                CapacityDemand = state.HasRows;
            }
        }

        internal void RegisterResync()
        {
            if (!MultiplayerResyncData.TryRegister(APISharedPlugin.PluginGuid,
                NativeStorageProductionSave.RecordIdentifier, 1,
                StorageRepairHeaderBytes + 2 * NativeStorageState.MaximumSnapshotBytes,
                CaptureStorageRepair, PrepareStorageRepair, CommitStorageRepair, out string reason))
                throw new InvalidOperationException("Native storage resync data unavailable: " + reason);
        }

        private byte GetStorageRepairMode()
        {
            if (criticalEnrollmentRequested || criticalPreparedSource != null || retirementOnlyStartup || !ready)
                return PassiveStorageRepair;
            if (!Monitor.IsEntered(engine))
                throw new InvalidOperationException("Native storage repair requires the engine monitor.");
            if (blocked) return BlockedStorageRepair;
            if (!CapacityReady || productionSave != null || HasPendingImports)
                throw new InvalidOperationException("Native storage repair cannot use the current storage owner.");
            return ActiveStorageRepair;
        }

        private NativeStorageState GetStorageRepairState()
        {
            var world = MissionLifecycleService.NativeWorld;
            if (world == null || MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer != true)
                throw new InvalidOperationException("Native storage repair requires a live multiplayer world.");
            var current = ReferenceEquals(world, boundWorld) ? state :
                stagedSession == world.Mission ? staged : null;
            if (current == null || current.HasPreparedPublication || current.HasStockpileClaims || current.HasCargoHistory)
                throw new InvalidOperationException("Native storage repair has no supported state for this world.");
            return current;
        }

        private byte[] CaptureStorageRepair()
        {
            byte mode = GetStorageRepairMode();
            if (mode != ActiveStorageRepair) return new[] { mode };

            var current = GetStorageRepairState();
            // Reconcile on a detached owner. Native playback has already changed the world
            // against which physical allocations are retained, but capture publishes nothing.
            if (!current.Reconcile(readProbe, out NativeStorageState snapshot, out string reason))
                throw new InvalidDataException(reason);
            snapshot.Capture(out byte[] ledger, out byte[] stores);
            var bytes = new byte[StorageRepairHeaderBytes + ledger.Length + stores.Length];
            bytes[0] = mode;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), ledger.Length);
            snapshot.CaptureActiveCatalogDigest().CopyTo(bytes, StorageRepairCatalogOffset);
            ledger.CopyTo(bytes, StorageRepairHeaderBytes);
            stores.CopyTo(bytes, StorageRepairHeaderBytes + ledger.Length);
            return bytes;
        }

        private StorageRepairCandidate PrepareStorageRepair(ReadOnlyMemory<byte> record)
        {
            ReadOnlySpan<byte> bytes = record.Span;
            byte mode = GetStorageRepairMode();
            if (bytes.IsEmpty || bytes[0] != mode)
                throw new InvalidDataException("Peers disagree on the native storage repair mode.");
            if (mode != ActiveStorageRepair)
            {
                if (bytes.Length != 1) throw new InvalidDataException("Invalid passive storage repair record.");
                return null;
            }

            var current = GetStorageRepairState();
            if (bytes.Length < StorageRepairHeaderBytes)
                throw new InvalidDataException("Truncated native storage repair header.");
            int ledgerLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(1));
            int remaining = bytes.Length - StorageRepairHeaderBytes;
            if (ledgerLength <= 0 || ledgerLength >= remaining ||
                ledgerLength > NativeStorageState.MaximumSnapshotBytes ||
                remaining - ledgerLength > NativeStorageState.MaximumSnapshotBytes)
                throw new InvalidDataException("Invalid native storage repair length.");
            if (!NativeStorageState.TryRestore(definitions, bytes.Slice(StorageRepairHeaderBytes, ledgerLength).ToArray(),
                bytes.Slice(StorageRepairHeaderBytes + ledgerLength).ToArray(), out var candidate, out string reason))
                throw new InvalidDataException(reason);
            var hostCatalog = bytes.Slice(StorageRepairCatalogOffset, NativeStorageState.ActiveCatalogDigestBytes);
            if (!hostCatalog.SequenceEqual(current.CaptureActiveCatalogDigest()) ||
                !hostCatalog.SequenceEqual(candidate.CaptureActiveCatalogDigest()))
                throw new InvalidDataException("Peers disagree on active native storage registrations.");
            if (candidate.HasStockpileClaims || candidate.HasCargoHistory || !candidate.MatchesRepairWorld(readProbe))
                throw new InvalidDataException("Native storage repair does not match the repaired world.");
            return new StorageRepairCandidate(candidate, MissionLifecycleService.NativeWorld);
        }

        private void CommitStorageRepair(StorageRepairCandidate candidate)
        {
            if (candidate == null) return;
            state = candidate.State;
            Volatile.Write(ref boundWorld, candidate.World);
            staged = null;
            publishNativeCapacityDemand(candidate.CapacityDemand);
        }
    }
}
