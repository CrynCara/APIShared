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
        private static int pendingTick;
        private static long pendingRevision;
        private static int verifying;
        private static long? rosterTick;
        private static bool waitingForConvergence;
        private static bool reportedRecurring;
        private static Record[] checkpointProviders = Array.Empty<Record>();
        private static long completedCheckpointRepair;
        private static int checkpointSendFailure;
        private static readonly int[] checkpointCaptureFailures = new int[MaxRecords];

        private static void ResetCheckpoints()
        {
            lock (CheckpointGate)
            {
                pendingTick = 0;
                reportedRecurring = waitingForConvergence = false;
                checkpointWorld = null;
                completedCheckpointRepair = 0;
                History.Clear();
            }
            Volatile.Write(ref checkpointSendFailure, 0);
            Array.Clear(checkpointCaptureFailures, 0, checkpointCaptureFailures.Length);
        }

        private static void CompleteCheckpointGeneration(long repair)
        {
            lock (CheckpointGate)
            {
                pendingTick = 0;
                completedCheckpointRepair = repair;
                History.Clear();
            }
        }

        // Runs after the regular APIShared tick subscribers. A comparison can request
        // admission at a later native boundary but never executes or completes repair here.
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
                    pendingTick = 0;
                    var state = History.Capture(tick, digests, out var expired);
                    if (expired.HasValue && expired.Value.Value.Peers.Count < world.Peers.Count - 1)
                        NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_INCOMPLETE tick={expired.Value.Key} " +
                            $"reports={expired.Value.Value.Peers.Count} expected={world.Peers.Count - 1}");
                    Evaluate(world, tick, records);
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
            Volatile.Write(ref checkpointCaptureFailures[index], 0);
        }

        private static void ReportCheckpointCaptureFailure(int tick, int index, Record record, Exception error)
        {
            if (Interlocked.Exchange(ref checkpointCaptureFailures[index], 1) != 0) return;
            NativeApiLog.Warning(log, $"RESYNC_CHECKPOINT_CAPTURE_FAILED tick={tick} record={record.Owner}/{record.Id} reason={MultiplayerResync.Describe(error)}");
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
                Evaluate(world, packet.Index, records);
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
                pendingTick = 0;
                reportedRecurring = waitingForConvergence = false;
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

        private static void Evaluate(World world, int sample, Record[] records)
        {
            var result = History.CompareLatest(world.Peers.Count - 1, records, out int tick);
            if (sample != tick && sample != tick - CheckpointInterval) return;
            if (result != CheckpointHistory.Result.Drift)
            {
                pendingTick = 0;
                if (result == CheckpointHistory.Result.Clean) reportedRecurring = waitingForConvergence = false;
                return;
            }
            if (waitingForConvergence)
            {
                if (!reportedRecurring)
                {
                    reportedRecurring = true;
                    NativeApiLog.Warning(log, $"RESYNC_DRIFT_PERSISTS tick={tick} automatic retry suppressed");
                }
                return;
            }
            if (pendingTick == tick || MultiplayerResyncEvents.IsInProgress) return;
            rosterTick = null;
            pendingRevision = MultiplayerResync.Revision;
            Volatile.Write(ref pendingTick, tick);
            NativeApiLog.Warning(log, $"RESYNC_DRIFT_CONFIRMED tick={tick} trigger={MultiplayerResyncDataNativeRuntime.TriggerEnabled}");
        }

        // Called only at the host's normal equal-report exit. The request belongs
        // to this exact world, repair revision and checkpoint. No managed enqueue.
        internal static bool TryArm(long manager)
        {
            if (Volatile.Read(ref pendingTick) == 0 || !MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor ||
                MultiplayerResyncEvents.IsInProgress ||
                Economy.WorkerProductionWorldSafety.IsFaulted) return false;
            World world = SimulationAgreement.GetAdmittedResyncWorld();
            if (world == null || world.Local != world.Host) return false;
            bool unity = UnityMainThreadDispatch.IsMainThread;
            if (unity && !SimulationAgreement.VerifyLiveResyncRoster(world)) return false;
            long? now = SampleFaultTick(world.Session);
            lock (CheckpointGate)
            {
                if (pendingTick <= 0 || pendingRevision != MultiplayerResync.Revision || waitingForConvergence ||
                    !ReferenceEquals(world, checkpointWorld) || !now.HasValue || now.Value <= pendingTick ||
                    now.Value >= (long)pendingTick + CheckpointInterval) return false;
                if (!unity && (!rosterTick.HasValue || now.Value < rosterTick.Value || now.Value - rosterTick.Value > 1))
                {
                    if (Interlocked.Exchange(ref verifying, 1) == 0 &&
                        !UnityMainThreadDispatch.TryEnqueue(VerifyPendingRoster)) Volatile.Write(ref verifying, 0);
                    return false;
                }
                if (!MultiplayerResyncDataNativeRuntime.CanRequest(manager, world, pendingTick)) return false;
                pendingTick = 0;
                waitingForConvergence = true;
                return true;
            }
        }

        // Platform state is Unity-owned. On a worker engine run require a fresh
        // main-thread witness and always check occupied native slots again at use.
        private static void VerifyPendingRoster()
        {
            try
            {
                var world = SimulationAgreement.GetAdmittedResyncWorld();
                if (world == null || !SimulationAgreement.VerifyLiveResyncRoster(world)) return;
                RunUnderEngineMonitor(() => {
                    lock (CheckpointGate)
                        if (ReferenceEquals(world, checkpointWorld) && pendingTick > 0 &&
                            pendingRevision == MultiplayerResync.Revision && SimulationAgreement.VerifyLiveResyncRoster(world))
                            rosterTick = SampleFaultTick(world.Session);
                });
            }
            finally { Volatile.Write(ref verifying, 0); }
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
                if (state.Peers.TryGetValue(sender, out var previous))
                {
                    if (!previous.AsSpan().SequenceEqual(digests)) state.Conflicted = true;
                    return null;
                }
                state.Peers.Add(sender, digests);
                return state.Host;
            }

            internal enum Result { Incomplete, Clean, Unconfirmed, Drift }

            // Only the latest two adjacent host samples are actionable. Re-evaluating
            // both also handles clients that deliver the older sample last.
            internal Result CompareLatest(int peers, Record[] records, out int tick)
            {
                tick = latestHost;
                if (!hasHost || peers < 1 || latestHost <= CheckpointInterval ||
                    !captured.TryGetValue(latestHost, out var now) ||
                    !captured.TryGetValue(latestHost - CheckpointInterval, out var before) ||
                    now.Conflicted || before.Conflicted || now.Peers.Count != peers || before.Peers.Count != peers)
                    return Result.Incomplete;
                bool clean = true, confirmed = false;
                foreach (var peer in now.Peers)
                {
                    if (!before.Peers.TryGetValue(peer.Key, out var prior)) return Result.Incomplete;
                    for (int i = 0; i < records.Length; i++)
                    {
                        if (!records[i].Automatic) continue;
                        int offset = i * DigestBytes;
                        bool first = !before.Host.AsSpan(offset, DigestBytes).SequenceEqual(prior.AsSpan(offset, DigestBytes));
                        bool second = !now.Host.AsSpan(offset, DigestBytes).SequenceEqual(peer.Value.AsSpan(offset, DigestBytes));
                        clean &= !first && !second;
                        confirmed |= first && second;
                    }
                }
                return confirmed ? Result.Drift : clean ? Result.Clean : Result.Unconfirmed;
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
            internal bool Conflicted;
            internal byte[] Host;
            internal readonly Dictionary<ulong, byte[]> Peers = new Dictionary<ulong, byte[]>();
        }
    }
}
