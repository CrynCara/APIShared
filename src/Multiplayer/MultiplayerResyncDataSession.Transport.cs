using System;
using System.Buffers.Binary;
using System.IO;
using APIShared.Networking;
using static APIShared.Multiplayer.MultiplayerResyncDataPacket;

namespace APIShared.Multiplayer
{
    internal sealed partial class MultiplayerResyncDataSession
    {
        internal void Receive(ulong sender, MultiplayerResyncDataPacket packet)
        {
            lock (Gate)
            {
                var attempt = current;
                if (!Live(attempt) || attempt.Released || packet.Lobby != attempt.World.Lobby ||
                    packet.Round != attempt.World.Round || packet.Epoch != attempt.World.Epoch ||
                    packet.Repair != attempt.Repair) return;

                Peer peer = null;
                if (attempt.IsHost)
                {
                    if (!attempt.Peers.TryGetValue(sender, out peer)) return;
                    if (packet.Operation != Kind.Hello && peer.Nonce != packet.Nonce) return;
                }
                else if (sender != attempt.World.Host || packet.Nonce != attempt.Nonce) return;

                try
                {
                    if (CheckDeadline(attempt, services.Timestamp(), "receive")) return;
                    UpdateRosterProof(attempt);
                    if (!Live(attempt)) return;
                    if (attempt.IsHost) ReceiveFromClient(attempt, peer, sender, packet);
                    else if (packet.Operation == Kind.Manifest) ReceiveManifest(attempt, packet.Body);
                    else if (packet.Operation == Kind.Chunk) ReceiveChunk(attempt, packet);
                    else if (packet.Operation == Kind.Advance)
                    {
                        if (packet.Offset <= attempt.Advance) return;
                        attempt.Advance = packet.Offset;
                        if (attempt.Deadline != 0) SetDeadline(attempt, services.Timestamp());
                    }
                    else throw new InvalidDataException("Unexpected message from the resync host.");
                }
                catch (Exception error)
                {
                    Fail(attempt, "packet-rejected", "receive-" + packet.Operation,
                        $"{MultiplayerResync.Describe(error)} index={packet.Index} offset={packet.Offset}", error, packet.Index,
                        FindPeerSlot(attempt, sender));
                }
            }
        }

        private void UpdateRosterProof(Attempt attempt)
        {
            attempt.RosterVerified = services.VerifyRoster(attempt.World);
            if (!attempt.RosterVerified) Fail(attempt, "roster-changed", "verify-roster", "The admitted resync roster changed.");
        }

        private void ReceiveFromClient(Attempt attempt, Peer peer, ulong sender, MultiplayerResyncDataPacket packet)
        {
            switch (packet.Operation)
            {
                case Kind.Hello:
                    if (peer.Nonce != 0 && peer.Nonce != packet.Nonce)
                        throw new InvalidDataException("A resync peer changed its attempt nonce.");
                    bool firstHello = peer.Nonce == 0;
                    peer.Nonce = packet.Nonce;
                    if (attempt.Manifest != null)
                        Send(attempt, sender, peer.Nonce, Kind.Manifest, body: attempt.Manifest);
                    if (firstHello) MadeProgress(attempt, peer);
                    return;
                case Kind.Ready:
                    if (attempt.ManifestHash == null || peer.Index >= 0 ||
                        !packet.Body.AsSpan().SequenceEqual(attempt.ManifestHash))
                        throw new InvalidDataException("A resync peer acknowledged an unfinished or different manifest.");
                    if (peer.Ready) return;
                    peer.Ready = true;
                    MadeProgress(attempt, peer);
                    return;
                case Kind.Request:
                case Kind.Progress:
                    if (attempt.Manifest == null || packet.Index >= providers.Count || peer.Ready)
                        throw new InvalidDataException("Unexpected record transfer request or progress.");
                    break;
                default:
                    throw new InvalidDataException("Unexpected message from a resync peer.");
            }

            int length = attempt.Records.Length(packet.Index);
            if (packet.Operation == Kind.Request)
            {
                if (length == 0 || peer.Index >= 0 || peer.Delivered[packet.Index])
                    throw new InvalidDataException("A resync peer requested an invalid record or overlapped transfers.");
                peer.Index = packet.Index;
                peer.Sent = peer.Acknowledged = 0;
                attempt.RequestedRecords++;
                MadeProgress(attempt, peer);
            }
            else
            {
                if (peer.Index != packet.Index || !IsExpectedProgress(length, peer.Sent, peer.Acknowledged, packet.Offset))
                    throw new InvalidDataException("A resync peer acknowledged data outside the active window.");
                peer.Acknowledged = packet.Offset;
                MadeProgress(attempt, peer);
                if (peer.Acknowledged == length)
                {
                    peer.Delivered[packet.Index] = true;
                    peer.Index = -1;
                    return;
                }
            }

            SendWindow(attempt, sender, peer);
        }

        // Only finite, validated state transitions count. Hello/Ready retries and
        // repeated manifests cannot keep a stalled repair alive. Notify ready clients
        // too: their matching snapshot may finish long before another peer's transfer.
        private void MadeProgress(Attempt attempt, Peer peer)
        {
            if (attempt.Deadline != 0)
            {
                SetDeadline(attempt, services.Timestamp());
                peer.Deadline = attempt.Deadline;
            }
            int advance = ++attempt.Advance;
            foreach (var entry in attempt.Peers)
                if (entry.Value.Nonce != 0)
                    Send(attempt, entry.Key, entry.Value.Nonce, Kind.Advance, offset: advance);
        }

        private void SendWindow(Attempt attempt, ulong recipient, Peer peer)
        {
            int end = GetHostWindowEnd(attempt.Prepared != null, attempt.Records.Length(peer.Index), peer.Acknowledged);
            while (peer.Sent < end && Live(attempt))
            {
                int length = Math.Min(ChunkBytes, end - peer.Sent);
                if (!Send(attempt, recipient, peer.Nonce, Kind.Chunk, peer.Index, peer.Sent,
                    attempt.Records.Slice(peer.Index, peer.Sent, length))) return;
                peer.Sent += length;
                attempt.TransferredBytes += length;
            }
        }

        // Early requests are remembered without competing with native repair payloads.
        internal static int GetHostWindowEnd(bool hostPrepared, int length, int acknowledged) =>
            hostPrepared ? Math.Min(length, acknowledged + Window * ChunkBytes) : 0;

        private void StartDeferredWindows(Attempt attempt)
        {
            foreach (var peer in attempt.Peers.Values)
            {
                if (peer.Index < 0) continue;
                QueueUnity(attempt, () => SendDeferredWindows(attempt));
                return;
            }
            if (!attempt.RosterVerified) QueueUnity(attempt, () => UpdateRosterProof(attempt));
        }

        private void SendDeferredWindows(Attempt attempt)
        {
            foreach (var entry in attempt.Peers)
                if (entry.Value.Index >= 0 && entry.Value.Sent == 0)
                    SendWindow(attempt, entry.Key, entry.Value);
        }

        private void SetManifest(Attempt attempt)
        {
            attempt.Manifest = EncodeManifest(attempt.Records);
            attempt.ManifestHash = Hash(attempt.Manifest);
        }

        private void AdvertiseManifest(Attempt attempt)
        {
            foreach (var peer in attempt.Peers)
                if (peer.Value.Nonce != 0)
                    Send(attempt, peer.Key, peer.Value.Nonce, Kind.Manifest, body: attempt.Manifest);
            if (Live(attempt)) UpdateRosterProof(attempt);
        }

        internal static bool IsExpectedProgress(int length, int sent, int acknowledged, int offset) =>
            offset > acknowledged && offset == sent && offset == Math.Min(length, acknowledged + Window * ChunkBytes);

        private byte[] EncodeManifest(ResyncSnapshot records)
        {
            var manifest = new byte[providers.Count * ManifestEntryBytes];
            for (int i = 0; i < providers.Count; i++)
            {
                var entry = manifest.AsSpan(i * ManifestEntryBytes, ManifestEntryBytes);
                BinaryPrimitives.WriteInt32LittleEndian(entry, records.Length(i));
                records.Digest(i).CopyTo(entry.Slice(sizeof(int)));
            }
            return manifest;
        }

        private void ReceiveManifest(Attempt attempt, byte[] manifest)
        {
            if (attempt.Manifest != null)
            {
                if (!manifest.AsSpan().SequenceEqual(attempt.Manifest))
                    throw new InvalidDataException("The host changed its resync manifest.");
                return;
            }

            if (manifest.Length != providers.Count * ManifestEntryBytes)
                throw new InvalidDataException("Unexpected resync manifest record count.");
            var records = attempt.Records;
            for (int i = 0; i < providers.Count; i++)
            {
                int length = RecordLength(manifest, i);
                if (length < 0 || length > providers[i].Maximum)
                    throw new InvalidDataException($"Resync manifest record {i} ({providers[i].Owner}/{providers[i].Id}) exceeds its admitted bound.");
                var digest = manifest.AsSpan(i * ManifestEntryBytes + sizeof(int), DigestBytes);
                if (length == records.Length(i) && records.Digest(i).SequenceEqual(digest)) continue;
                records.Remove(i);
                if (length == 0)
                {
                    if (!MatchesRecordDigest(manifest, i, Array.Empty<byte>()))
                        throw new InvalidDataException($"Invalid digest for empty resync record {i} ({providers[i].Owner}/{providers[i].Id}).");
                    records.Store(i, Array.Empty<byte>());
                }
                else attempt.ExpectedBytes += length;
            }

            attempt.Manifest = manifest;
            attempt.ManifestHash = Hash(manifest);
            // An early manifest can arrive while Vanilla still has substantial repair work.
            if (attempt.Deadline != 0) SetDeadline(attempt, services.Timestamp());
            RequestNext(attempt);
        }

        private static int RecordLength(byte[] manifest, int index) =>
            BinaryPrimitives.ReadInt32LittleEndian(manifest.AsSpan(index * ManifestEntryBytes, sizeof(int)));

        private static bool MatchesRecordDigest(byte[] manifest, int index, byte[] bytes) =>
            manifest.AsSpan(index * ManifestEntryBytes + sizeof(int), DigestBytes).SequenceEqual(Hash(bytes));

        private void RequestNext(Attempt attempt)
        {
            int index = attempt.ReceiveIndex + 1;
            while (index < providers.Count && attempt.Records.Has(index)) index++;
            if (index == providers.Count) { attempt.ReceiveIndex = -1; return; }
            attempt.ReceiveIndex = index;
            attempt.Received = 0;
            int length = RecordLength(attempt.Manifest, index);
            attempt.Records.ReserveIncoming(length);
            attempt.Incoming = new byte[length];
            attempt.RequestedRecords++;
            Send(attempt, attempt.World.Host, attempt.Nonce, Kind.Request, attempt.ReceiveIndex);
        }

        private void ReceiveChunk(Attempt attempt, MultiplayerResyncDataPacket packet)
        {
            if (attempt.ReceiveIndex != packet.Index || attempt.Received != packet.Offset)
                throw new InvalidDataException("Resync chunk arrived outside its requested record or offset.");
            byte[] record = attempt.Incoming;
            if (packet.Body.Length != Math.Min(ChunkBytes, record.Length - attempt.Received))
                throw new InvalidDataException("Invalid resync chunk length.");
            packet.Body.AsSpan().CopyTo(record.AsSpan(attempt.Received));
            attempt.Received += packet.Body.Length;
            attempt.TransferredBytes += packet.Body.Length;
            bool complete = attempt.Received == record.Length;
            if (complete)
            {
                attempt.Records.Store(packet.Index, record, takeOwnership: true);
                attempt.Incoming = null;
                if (!attempt.Records.Digest(packet.Index).SequenceEqual(
                    attempt.Manifest.AsSpan(packet.Index * ManifestEntryBytes + sizeof(int), DigestBytes)))
                    throw new InvalidDataException("Resync record digest mismatch.");
            }
            if (attempt.Deadline != 0) SetDeadline(attempt, services.Timestamp());
            if (!complete && attempt.Received % (Window * ChunkBytes) != 0) return;
            if (Send(attempt, attempt.World.Host, attempt.Nonce, Kind.Progress, packet.Index, attempt.Received) && complete)
                RequestNext(attempt);
        }

        private bool Send(Attempt attempt, ulong recipient, ulong nonce, Kind kind, int index = -1,
            int offset = 0, byte[] body = null)
        {
            if (!Live(attempt)) return false;
            var world = attempt.World;
            var packet = new MultiplayerResyncDataPacket(kind, world.Lobby, world.Round, world.Epoch,
                attempt.Repair, nonce, index, offset, body ?? Array.Empty<byte>());
            var result = services.Send(recipient, packet);
            if (!result.Submitted)
                Fail(attempt, "packet-submit-failed", "send-" + kind,
                    $"Could not submit {kind} to an admitted peer: {result.Status}: {result.Reason}",
                    index: index, peerSlot: FindPeerSlot(attempt, recipient));
            return result.Submitted;
        }
    }
}
