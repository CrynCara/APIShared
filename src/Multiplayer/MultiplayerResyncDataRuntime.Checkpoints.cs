using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using static APIShared.Multiplayer.MultiplayerResyncDataPacket;
using World = APIShared.Multiplayer.SimulationAgreement.AdmittedResyncWorld;

namespace APIShared.Multiplayer
{
    internal static partial class MultiplayerResyncDataRuntime
    {
        internal const int CheckpointInterval = 200;
        private const int RetainedCheckpoints = 8;
        private static readonly object CheckpointGate = new object();
        private static readonly CheckpointHistory History = new CheckpointHistory();
        private static World checkpointWorld;
        private static Record[] checkpointProviders = Array.Empty<Record>();
        private static long completedCheckpointRepair;
        private static int checkpointSendFailure;
        private static int checkpointCaptureFailures;

        private static void ResetCheckpoints()
        {
            lock (CheckpointGate)
            {
                checkpointWorld = null;
                completedCheckpointRepair = 0;
                History.Clear();
            }
            Volatile.Write(ref checkpointSendFailure, 0);
            Volatile.Write(ref checkpointCaptureFailures, 0);
        }

        private static void CompleteCheckpointGeneration(long repair)
        {
            lock (CheckpointGate)
            {
                completedCheckpointRepair = repair;
                History.Clear();
            }
        }

        // Runs after the regular APIShared tick subscribers. Checkpoints are diagnostic
        // and cannot enter or release a repair or publish any provider's state.
        internal static void CaptureCheckpoint(long sessionId, int tick)
        {
            if (tick % CheckpointInterval != 0 || !MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor ||
                MultiplayerResyncEvents.IsInProgress || MultiplayerResyncNativeRuntime.NativeRepairState != 0) return;
            World world = SimulationAgreement.GetAdmittedResyncWorld();
            Record[] records = checkpointProviders;
            if (world == null || world.Session != sessionId || records.Length == 0) return;
            var digests = new byte[records.Length * DigestBytes];
            for (int i = 0; i < records.Length; i++)
            {
                Record record = records[i];
                try
                {
                    byte[] digest = CaptureCheckpointDigest(record);
                    digest.CopyTo(digests, i * DigestBytes);
                    ClearCheckpointCaptureFailure(i);
                }
                catch (Exception error)
                {
                    ReportCheckpointCaptureFailure(tick, i, record, error);
                    // The ordered digest vector has no partial-report representation.
                    // A fabricated digest would produce false actionable drift.
                    return;
                }
            }
            long generation;
            lock (CheckpointGate)
            {
                if (!SelectCheckpointWorld(world)) return;
                generation = completedCheckpointRepair + 1;
                if (world.Local == world.Host)
                {
                    var state = History.Capture(tick, digests, out var expired);
                    if (expired.HasValue && expired.Value.Value.Peers.Count < world.Peers.Count - 1)
                        NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_INCOMPLETE tick={expired.Value.Key} " +
                            $"reports={expired.Value.Value.Peers.Count} expected={world.Peers.Count - 1}");
                    foreach (var peer in state.Peers) CompareCheckpoint(tick, peer.Key, digests, peer.Value, records);
                    return;
                }
            }
            QueueCheckpoint(world, new MultiplayerResyncDataPacket(Kind.Checkpoint, world.Lobby, world.Round,
                world.Epoch, generation, 1, tick, 0, digests));
        }

        internal static byte[] CaptureCheckpointDigest(Record record)
        {
            byte[] bytes = record.CaptureCheckpoint();
            if (bytes == null || bytes.Length > record.Maximum)
                throw new InvalidOperationException("Checkpoint did not supply bytes within its declared bound.");
            return Hash(bytes);
        }

        private static void ClearCheckpointCaptureFailure(int index)
        {
            int seen = Volatile.Read(ref checkpointCaptureFailures);
            int bit = 1 << index;
            if ((seen & bit) != 0) Interlocked.CompareExchange(ref checkpointCaptureFailures, seen & ~bit, seen);
        }

        private static void ReportCheckpointCaptureFailure(int tick, int index, Record record, Exception error)
        {
            int seen = Volatile.Read(ref checkpointCaptureFailures);
            int bit = 1 << index;
            if ((seen & bit) != 0) return;
            if (Interlocked.CompareExchange(ref checkpointCaptureFailures, seen | bit, seen) != seen) return;
            NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_CAPTURE_FAILED tick={tick} record={record.Owner}/{record.Id} reason={error.Message}");
        }

        private static void QueueCheckpoint(World world, MultiplayerResyncDataPacket packet)
        {
            if (!UnityMainThreadDispatch.TryEnqueue(() =>
            {
                if (!SimulationAgreement.IsAdmittedResyncWorldCurrent(world)) return;
                var result = channel.SendToSteamPeer(packet, world.Host);
                if (result.Submitted) Volatile.Write(ref checkpointSendFailure, 0);
                else ReportCheckpointSendFailure(packet.Index, result.Reason);
            }))
                ReportCheckpointSendFailure(packet.Index, "Unity dispatch did not accept the report.");
        }

        private static void ReportCheckpointSendFailure(int tick, string reason)
        {
            if (Interlocked.Exchange(ref checkpointSendFailure, 1) == 0)
                NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_SEND_FAILED tick={tick} reason={reason}");
        }

        private static void ReceiveCheckpoint(ulong sender, MultiplayerResyncDataPacket packet)
        {
            World world = SimulationAgreement.GetAdmittedResyncWorld();
            Record[] records = checkpointProviders;
            if (world == null || world.Local != world.Host || sender == world.Host || packet.Lobby != world.Lobby ||
                packet.Round != world.Round || packet.Epoch != world.Epoch || records.Length == 0 ||
                packet.Body.Length != records.Length * DigestBytes || !IsCheckpointPeer(world, sender)) return;
            lock (CheckpointGate)
            {
                if (!SelectCheckpointWorld(world) || packet.Repair != completedCheckpointRepair + 1) return;
                byte[] host = History.Observe(packet.Index, sender, packet.Body);
                if (host != null) CompareCheckpoint(packet.Index, sender, host, packet.Body, records);
            }
        }

        private static bool IsCheckpointPeer(World world, ulong sender)
        {
            foreach (ulong peer in world.Peers.Values)
                if (peer == sender) return true;
            return false;
        }

        private static bool SelectCheckpointWorld(World world)
        {
            if (!SimulationAgreement.IsAdmittedResyncWorldCurrent(world)) return false;
            if (!ReferenceEquals(checkpointWorld, world))
            {
                checkpointWorld = world;
                History.Clear();
            }
            return true;
        }

        private static void CompareCheckpoint(int tick, ulong peer, byte[] host, byte[] actual, Record[] records)
        {
            for (int i = 0; i < records.Length; i++)
            {
                int offset = i * DigestBytes;
                if (host.AsSpan(offset, DigestBytes).SequenceEqual(actual.AsSpan(offset, DigestBytes))) continue;
                var record = records[i];
                NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_MISMATCH tick={tick} peer={peer} record={record.Owner}/{record.Id}");
            }
        }

        internal sealed class CheckpointHistory
        {
            private readonly Dictionary<int, Checkpoint> captured = new Dictionary<int, Checkpoint>();
            private readonly Dictionary<int, Checkpoint> ahead = new Dictionary<int, Checkpoint>();
            private readonly Queue<int> capturedOrder = new Queue<int>();
            private bool hasHost;
            private int latestHost;

            internal Checkpoint Capture(int tick, byte[] digest, out KeyValuePair<int, Checkpoint>? expired)
            {
                expired = null;
                if (!ahead.TryGetValue(tick, out var state)) state = new Checkpoint();
                state.Host = digest;
                hasHost = true;
                latestHost = tick;
                // Peer-arrival order cannot evict any sample actually produced by the host.
                foreach (int pending in new List<int>(ahead.Keys))
                    if (!IsUpcoming(tick, pending)) ahead.Remove(pending);
                if (capturedOrder.Count == RetainedCheckpoints)
                {
                    int old = capturedOrder.Dequeue();
                    expired = new KeyValuePair<int, Checkpoint>(old, captured[old]);
                    captured.Remove(old);
                }
                capturedOrder.Enqueue(tick);
                captured.Add(tick, state);
                return state;
            }

            internal byte[] Observe(int tick, ulong sender, byte[] digests)
            {
                if (!captured.TryGetValue(tick, out var state) && !ahead.TryGetValue(tick, out state))
                {
                    if ((hasHost && !IsUpcoming(latestHost, tick)) || ahead.Count == RetainedCheckpoints) return null;
                    state = new Checkpoint();
                    ahead.Add(tick, state);
                }
                if (state.Peers.ContainsKey(sender)) return null;
                state.Peers.Add(sender, digests);
                return state.Host;
            }

            private static bool IsUpcoming(int current, int reported)
            {
                int distance = unchecked(reported - current);
                return distance > 0 && distance <= RetainedCheckpoints * CheckpointInterval;
            }

            internal void Clear()
            {
                captured.Clear();
                ahead.Clear();
                capturedOrder.Clear();
                hasHost = false;
            }
        }

        internal sealed class Checkpoint
        {
            internal byte[] Host;
            internal readonly Dictionary<ulong, byte[]> Peers = new Dictionary<ulong, byte[]>();
        }
    }
}
