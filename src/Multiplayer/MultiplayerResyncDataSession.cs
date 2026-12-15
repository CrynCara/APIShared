using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using APIShared.Networking;
using static APIShared.Multiplayer.MultiplayerResyncDataPacket;
using Record = APIShared.Multiplayer.MultiplayerResyncDataRuntime.Record;
using World = APIShared.Multiplayer.SimulationAgreement.AdmittedResyncWorld;

namespace APIShared.Multiplayer
{
    // The production repair state machine. Native/Unity adapters supply external facts;
    // tests instantiate this same implementation with queued peers, never a second protocol.
    internal sealed partial class MultiplayerResyncDataSession
    {
        internal sealed class Services
        {
            internal Func<World> GetWorld, BindWorld;
            internal Func<World, bool> IsWorldCurrent, VerifyRoster;
            internal Func<bool> IsCohortAdmitted, IsFaulted, IsHost, IsClientReady, HoldsEngineMonitor;
            internal Func<int> NativeRepairState;
            internal Func<long, int, bool> NativeRosterMatches;
            internal Func<long, bool> HasFreeQueueSlot;
            internal Func<long> Timestamp;
            internal Func<long?, long?> SampleFaultTick;
            internal long Frequency;
            internal Func<ulong> NewNonce;
            internal Func<Action, bool> EnqueueUnity;
            internal Func<ulong, MultiplayerResyncDataPacket, NetworkSendResult> Send;
            internal Action<Action> UnderEngineMonitor;
            internal Action<Fault> ReportFault;
            internal Action<long, int, int, long> Completed;
        }
        private readonly object Gate = new object();
        private readonly IReadOnlyList<Record> providers;
        private readonly Services services;
        private readonly Action bindWorld;
        private World observedWorld;
        private long repairNumber;
        private int bindQueued;
        private volatile Attempt current;
        private const int TransferTimeoutSeconds = 90;
        internal MultiplayerResyncDataSession(IReadOnlyList<Record> providers, Services services)
        {
            this.providers = providers ?? throw new ArgumentNullException(nameof(providers));
            this.services = services ?? throw new ArgumentNullException(nameof(services));
            if (services.Frequency <= 0) throw new ArgumentOutOfRangeException(nameof(services.Frequency));
            bindWorld = BindWorldOnUnity;
        }
        internal long? ActiveRepair => current?.Repair;
        internal long TransferredBytes => current?.TransferredBytes ?? 0;

        // Unity must not wait on capture/prepare or hold a UI lock during transport.
        // Validate departures even while a peer has stopped sending packets.
        internal bool TryObserveTransfer(out long bytes, out long expected)
        {
            bytes = expected = 0;
            if (!Monitor.TryEnter(Gate)) return false;
            try
            {
                var attempt = current;
                if (!Live(attempt) || attempt.Released || attempt.Committed) return false;
                long now = services.Timestamp();
                if (now >= attempt.NextRosterCheck)
                {
                    attempt.NextRosterCheck = now + services.Frequency;
                    if (!services.VerifyRoster(attempt.World))
                    {
                        Fail(attempt, "roster-changed", "transfer", "A participant left during multiplayer repair.");
                        return false;
                    }
                }
                bytes = attempt.TransferredBytes;
                expected = attempt.IsHost ? -1 : attempt.ExpectedBytes;
                return true;
            }
            finally { Monitor.Exit(Gate); }
        }
        internal void Reset()
        {
            lock (Gate) { current?.Discard(); current = null; observedWorld = null; repairNumber = 0; }
        }
        private int EarlyRecordCount
        {
            get { int count = 0; foreach (var provider in providers) if (provider.CaptureAtStart) count++; return count; }
        }
        private sealed class Attempt
        {
            internal Attempt(World world, long repair, int recordCount, Func<ulong> nonce)
            {
                Records = new ResyncSnapshot(recordCount);
                World = world; Repair = repair; IsHost = world.Host == world.Local;
                foreach (int slot in world.Peers.Keys) PlayerMask |= 1 << slot;
                if (IsHost)
                {
                    Peers = new Dictionary<ulong, Peer>();
                    foreach (ulong steam in world.Peers.Values)
                        if (steam != world.Local) Peers.Add(steam, new Peer(recordCount));
                }
                else Nonce = nonce();
            }
            internal readonly World World;
            internal readonly long Repair;
            internal readonly bool IsHost;
            internal readonly ulong Nonce;
            internal readonly Dictionary<ulong, Peer> Peers;
            internal readonly int PlayerMask;
            internal readonly ResyncSnapshot Records;
            internal byte[] Incoming;
            internal void Discard()
            {
                Incoming = null;
                Prepared = null;
                Records.Dispose();
            }
            internal byte[] Manifest, ManifestHash;
            internal object[] Prepared;
            internal long Deadline, NextHello, NextRosterCheck;
            internal bool RosterVerified, ReadySubmitted, Released, Committed;
            internal Fault Fault;
            internal int ReceiveIndex = -1, Received;
            internal int RequestedRecords, Advance;
            internal long TransferredBytes, ExpectedBytes;
        }

        internal sealed class Fault
        {
            internal Fault(string code, string phase, string message, long? repair,
                Record record, int? peerSlot, Exception exception, bool providerFailure, long? tick)
            {
                Code = code; Phase = phase; Message = message; Repair = repair;
                Record = record; PeerSlot = peerSlot; Exception = exception; ProviderFailure = providerFailure; Tick = tick;
            }

            internal readonly string Code, Phase, Message;
            internal readonly long? Repair, Tick;
            internal readonly Record Record;
            internal readonly int? PeerSlot;
            internal readonly Exception Exception;
            internal readonly bool ProviderFailure;

            internal string Diagnostic => $"Multiplayer resync data: repair={Repair?.ToString() ?? "unknown"} " +
                $"phase={Phase} record={(Record == null ? "unknown" : Record.Owner + "/" + Record.Id)} " +
                $"peerSlot={PeerSlot?.ToString() ?? "unknown"}; {Message}";
        }

        private sealed class RecordFailure : Exception
        {
            internal RecordFailure(Record record, string operation, Exception error)
                : base(MultiplayerResync.Describe(error), error) { Record = record; Operation = operation; }

            internal readonly Record Record;
            internal readonly string Operation;
        }

        private sealed class Peer
        {
            internal Peer(int recordCount) { Delivered = new bool[recordCount]; }
            internal readonly bool[] Delivered;
            internal ulong Nonce;
            internal bool Ready;
            internal long Deadline;
            internal int Index = -1, Sent, Acknowledged;
        }

        internal void OnNativeStart()
        {
            var world = services.GetWorld();
            if (world == null)
            {
                if (services.IsCohortAdmitted()) Fail(null, "roster-unbound", "start", "The admitted player slots could not be bound before native repair.");
                return;
            }
            lock (Gate)
            {
                if (current != null && ReferenceEquals(current.World, world))
                { Fail(current, "overlapping-repair", "start", "A new native repair overlapped an unfinished repair."); return; }
                if (!ReferenceEquals(observedWorld, world))
                { observedWorld = world; repairNumber = 0; }
                current?.Discard();
                var attempt = current = new Attempt(world, ++repairNumber, providers.Count, services.NewNonce);
                try
                {
                    if (!attempt.IsHost)
                        CaptureRecords(providers, attempt.Records, earlyOnly: false);
                    else if (EarlyRecordCount != 0)
                    {
                        CaptureRecords(providers, attempt.Records, earlyOnly: true);
                        if (EarlyRecordCount == providers.Count) SetManifest(attempt);
                    }
                }
                catch (Exception error) { Fail(attempt, "capture-failed", "start", "Could not capture pre-repair data: " + MultiplayerResync.Describe(error), error); }
            }
        }

        internal void OnEngineRun()
        {
            if (services.GetWorld() == null)
            {
                if (!services.IsFaulted() &&
                    Interlocked.Exchange(ref bindQueued, 1) == 0 &&
                    !services.EnqueueUnity(bindWorld))
                    Volatile.Write(ref bindQueued, 0);
                return;
            }
            if (current == null) return;
            RunAttempt();
        }
        // Keep closures in the active-repair path, beyond ordinary engine-run guards.
        private void RunAttempt()
        {
            lock (Gate)
            {
                var attempt = current;
                if (attempt?.Fault != null && services.IsWorldCurrent(attempt.World))
                {
                    ReportFault(attempt.Fault);
                    return;
                }
                if (!Live(attempt) || attempt.Committed) return;
                try
                {
                    if (services.NativeRepairState() == 0)
                    { Fail(attempt, "native-repair-aborted", "engine-run", "Vanilla aborted the repair before shared data committed."); return; }
                    long now = services.Timestamp();
                    if (CheckDeadline(attempt, now, "engine-run")) return;
                    if (attempt.IsHost) return;
                    if (attempt.Deadline == 0 && services.IsClientReady())
                        SetDeadline(attempt, now);
                    if (attempt.Manifest == null)
                    {
                        if (now >= attempt.NextHello)
                        {
                            attempt.NextHello = now + services.Frequency;
                            QueueUnity(attempt, () =>
                            {
                                if (Live(attempt) && attempt.Manifest == null)
                                    Send(attempt, attempt.World.Host, attempt.Nonce, Kind.Hello);
                            });
                        }
                    }
                    if (attempt.Manifest == null || attempt.ReceiveIndex >= 0 || attempt.Prepared != null ||
                        !services.IsClientReady()) return;
                    attempt.Prepared = Prepare(attempt.Records, release: true);
                    attempt.Records.Dispose();
                    QueueUnity(attempt, () =>
                    {
                        if (!Live(attempt)) return;
                        // A local Chore67 cannot observe the attempt before this assignment.
                        attempt.ReadySubmitted = Send(attempt, attempt.World.Host, attempt.Nonce, Kind.Ready, body: attempt.ManifestHash);
                        if (attempt.ReadySubmitted) SetDeadline(attempt, services.Timestamp());
                    });
                }
                catch (Exception error) { Fail(attempt, "prepare-failed", "engine-run", "Could not prepare repaired mod data: " + MultiplayerResync.Describe(error), error); }
            }
        }

        private void BindWorldOnUnity()
        {
            try { services.BindWorld(); }
            finally { Volatile.Write(ref bindQueued, 0); }
        }

        internal bool AllowHostCompletion(long manager)
        {
            if (!services.IsCohortAdmitted()) return true;
            lock (Gate)
            {
                var attempt = current;
                if (attempt == null)
                {
                    Fail(null, "missing-repair", "host-completion", "Vanilla reached host completion without an opened repair.");
                    return false;
                }
                if (!Live(attempt) || !attempt.IsHost || attempt.Released) return false;
                try
                {
                    if (!services.IsHost() ||
                        !services.NativeRosterMatches(manager, attempt.PlayerMask))
                    { Fail(attempt, "roster-changed", "host-completion", "The native host or repair roster changed."); return false; }
                    if (attempt.Prepared == null)
                    {
                        long now = services.Timestamp();
                        SetDeadline(attempt, now);
                        foreach (var peer in attempt.Peers.Values) peer.Deadline = attempt.Deadline;
                        CaptureRecords(providers, attempt.Records, earlyOnly: false);
                        attempt.Prepared = Prepare(attempt.Records);
                        if (attempt.Manifest == null)
                        {
                            SetManifest(attempt);
                            QueueUnity(attempt, () => AdvertiseManifest(attempt));
                        }
                        else
                            StartDeferredWindows(attempt);
                    }
                    if (!Live(attempt) || !attempt.RosterVerified) return false;
                    foreach (var peer in attempt.Peers.Values) if (!peer.Ready) return false;
                    if (!services.HasFreeQueueSlot(manager))
                    { Fail(attempt, "queue-full", "host-completion", "The host Chore queue is full at resync completion."); return false; }
                    // Vanilla queues the outgoing Chore 67 before executing it locally.
                    // Publish the prepared host state while the queue is still untouched.
                    attempt.Records.Dispose();
                    Commit(attempt);
                    attempt.Released = true;
                    return true;
                }
                catch (Exception error) { Fail(attempt, "host-completion-failed", "host-completion", "Could not prepare host resync data: " + MultiplayerResync.Describe(error), error); return false; }
            }
        }

        // Reviewed 2026-11-24, intentionally kept: a repair needs a desync detected over several admitted ticks,
        // by which time the engine-run bind has happened. An unbound world faults instead of dropping the packet,
        // because a dropped packet would let Vanilla repair without the shared records.
        internal bool AllowRemoteRepairPacket(int sender)
        {
            var world = services.GetWorld() ??
                services.BindWorld();
            if (world == null)
            {
                Fail(null, "roster-unbound", "remote-repair", "The admitted player slots could not be bound before a native repair packet.", peerSlot: sender);
                return false;
            }
            return world.Host != world.Local && sender == world.HostPlayerId;
        }

        internal bool AllowRemoteCompletion(long manager, int sender)
        {
            if (!services.IsCohortAdmitted()) return true;
            lock (Gate)
            {
                var world = services.GetWorld();
                var attempt = current;
                if (world == null) return false;
                if (sender != world.HostPlayerId) return false;
                if (Live(attempt) && !attempt.IsHost && attempt.ReadySubmitted && !attempt.Committed &&
                    services.HasFreeQueueSlot(manager)) return true;
                Fail(attempt, "premature-completion", "remote-completion", "The host completion arrived without a prepared local snapshot or free Chore slot.", peerSlot: sender);
                return false;
            }
        }

        internal bool BeforeNativeComplete()
        {
            if (!services.IsCohortAdmitted()) return true;
            lock (Gate)
            {
                var attempt = current;
                if (!Live(attempt) || attempt.Prepared == null ||
                    !(attempt.IsHost ? attempt.Released : attempt.ReadySubmitted))
                { Fail(attempt, "completion-not-admitted", "native-completion", "Native resync completion was not admitted."); return false; }
                if (attempt.IsHost) return attempt.Committed;
                if (attempt.Committed) return false;
                try
                {
                    Commit(attempt);
                    return true;
                }
                catch (Exception error)
                { Fail(attempt, "commit-failed", "native-completion", "Resync data commit failed: " + MultiplayerResync.Describe(error), error); return false; }
            }
        }

        private void Commit(Attempt attempt)
        {
            for (int i = 0; i < providers.Count; i++)
            {
                var provider = providers[i];
                try { provider.Commit(attempt.Prepared[i]); }
                catch (Exception error) { throw new RecordFailure(provider, "commit", error); }
            }
            attempt.Committed = true;
        }

        internal void OnNativeCompleted()
        {
            Attempt completed;
            lock (Gate)
            {
                completed = current;
                if (completed?.Committed != true) return;
                completed.Discard();
                current = null;
            }
            services.Completed(completed.Repair, providers.Count, completed.RequestedRecords, completed.TransferredBytes);
        }

        // Run and receive share expiry checks: a delayed dispatcher must not revive
        // an already expired attempt merely by delivering a valid next packet.
        private bool CheckDeadline(Attempt attempt, long now, string phase)
        {
            if (attempt.Deadline != 0 && now >= attempt.Deadline)
            { Fail(attempt, "transfer-timeout", phase, "Timed out waiting for the resync data transfer.", index: attempt.ReceiveIndex); return true; }
            if (attempt.IsHost)
                foreach (var peer in attempt.Peers)
                    if (!peer.Value.Ready && peer.Value.Deadline != 0 && now >= peer.Value.Deadline)
                    {
                        Fail(attempt, "peer-timeout", phase, "Timed out waiting for a resync peer to make progress.",
                            index: peer.Value.Index, peerSlot: FindPeerSlot(attempt, peer.Key));
                        return true;
                    }
            return false;
        }

        private void SetDeadline(Attempt attempt, long now) =>
            attempt.Deadline = now + TransferTimeoutSeconds * services.Frequency;

        internal static void CaptureRecords(IReadOnlyList<Record> providers, ResyncSnapshot records, bool earlyOnly)
        {
            for (int i = 0; i < providers.Count; i++)
            {
                var provider = providers[i];
                if (records.Has(i) || earlyOnly && !provider.CaptureAtStart) continue;
                try
                {
                    byte[] bytes = provider.Capture();
                    if (bytes == null || bytes.Length > provider.Maximum)
                        throw new InvalidDataException("Resync provider exceeded its declared bound: " + provider.Id);
                    records.Store(i, bytes);
                }
                catch (Exception error) { throw new RecordFailure(provider, "capture", error); }
            }
        }

        private object[] Prepare(ResyncSnapshot records, bool release = false)
        {
            var replacement = new object[providers.Count];
            for (int i = 0; i < replacement.Length; i++)
            {
                var provider = providers[i];
                try
                {
                    replacement[i] = provider.Prepare(records.Read(i));
                    if (release) records.Remove(i);
                }
                catch (Exception error) { throw new RecordFailure(provider, "prepare", error); }
            }
            return replacement;
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private bool Live(Attempt attempt) => attempt != null && ReferenceEquals(attempt, current) &&
            attempt.Fault == null && services.IsWorldCurrent(attempt.World);

        // Fail(null, ...) must be called while holding the engine monitor: the deferred path below reports
        // only for a live attempt. Every current null caller runs inside the native guards.
        private void Fail(Attempt attempt, string code, string phase, string reason,
            Exception error = null, int index = -1, int? peerSlot = null)
        {
            if (attempt != null && !Live(attempt)) return;
            var providerFailure = error as RecordFailure;
            var record = providerFailure?.Record;
            if (record == null && index >= 0 && index < providers.Count) record = providers[index];
            bool holdsEngineMonitor = services.HoldsEngineMonitor();
            var fault = new Fault(providerFailure == null ? code : "record-" + providerFailure.Operation,
                phase, reason, attempt?.Repair, record, peerSlot,
                providerFailure?.InnerException ?? error, providerFailure != null,
                holdsEngineMonitor ? services.SampleFaultTick?.Invoke(attempt?.World.Session) : null);
            if (attempt != null)
            {
                attempt.Fault = fault;
                try { attempt.Discard(); }
                catch (IOException) { /* The original fault must still reach the terminal guard. */ }
            }
            if (holdsEngineMonitor)
            {
                ReportFault(fault);
                return;
            }
            // Receive holds Gate. Reporting synchronously would take the engine monitor
            // in the opposite order to the native guards.
            services.EnqueueUnity(() =>
            {
                services.UnderEngineMonitor(() =>
                {
                    if (attempt != null && services.IsWorldCurrent(attempt.World)) ReportFault(fault);
                });
            });
        }

        private void ReportFault(Fault fault) => services.ReportFault(fault);

        private static int? FindPeerSlot(Attempt attempt, ulong steamId)
        {
            foreach (var peer in attempt.World.Peers)
                if (peer.Value == steamId) return peer.Key;
            return null;
        }

        private void QueueUnity(Attempt attempt, Action action)
        {
            if (!services.EnqueueUnity(() =>
            {
                lock (Gate)
                    if (Live(attempt))
                        try { action(); }
                        catch (Exception error) { Fail(attempt, "transport-work-failed", "transport-dispatch", MultiplayerResync.Describe(error), error); }
            })) Fail(attempt, "dispatcher-unavailable", "transport-dispatch", "The Unity transport dispatcher is unavailable.");
        }
    }
}
