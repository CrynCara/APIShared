using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using APIShared.Savegames;

namespace APIShared
{
    internal static partial class SavegameLoadCoordinator
    {
        private const int HostRecordRequest = 4, HostRecordChunk = 5;
        private const int HostRecordChunkBytes = 48 * 1024;
        internal const string AiHostRecordIdentifier = "APIShared_AiMilitary";
        internal const string AutoTradeHostRecordIdentifier = "APIShared_AutoTrade";
        internal const int MaximumAutoTradeHostBytes = 4096;
        private const int AiIndex = 0, AutoTradeIndex = 1;
        // Indices form part of the save readiness protocol. Maps use another channel.
        private static readonly HostRecordDescriptor[] HostRecords =
        {
            new HostRecordDescriptor(AiHostRecordIdentifier, 8 * 1024 * 1024, false,
                bytes => { VersionedSaveDataRuntime.ValidateAiHostSaveRecord(bytes); return null; }),
            new HostRecordDescriptor(AutoTradeHostRecordIdentifier, MaximumAutoTradeHostBytes, true,
                bytes => VersionedSaveDataRuntime.DecodeAutoTradeHostSaveRecord(bytes))
        };

        private static HostRecordDownload[] hostRecordDownloads;
        private static readonly byte[][] hostRecordSources = new byte[HostRecords.Length][];
        private static long nextHostRecordRequest;
        private static bool hostRecordPrepared;
        private static long autoTradeArchiveSession;

        internal static bool RequiresAiHostRecord => loading && hostRecordDownloads?[AiIndex] != null;
        internal static bool RequiresAutoTradeHostRecord => loading && hostRecordDownloads?[AutoTradeIndex] != null;
        internal static bool AiHostRecordPrepared => hostRecordPrepared;
        private static bool HostRecordsReady => hostRecordDownloads == null || hostRecordDownloads.All(record => record == null || record.Completed);

        private static SavegameRecordDigest FindHostRecord(IReadOnlyList<SavegameRecordDigest> records, HostRecordDescriptor descriptor) =>
            records?.FirstOrDefault(record => record?.Owner == APISharedPlugin.PluginGuid && record.Identifier == descriptor.Identifier);

        private static SavegameRecordDigest RequiredHostRecord(SavegameRecordDigest host, SavegameRecordDigest local,
            HostRecordDescriptor descriptor)
        {
            // A feature absent from both manifests has no host authority to supply.
            if (host == null && local == null) return null;
            if (host == null || local == null)
                throw new InvalidDataException("Peers did not declare the same saved record capability for " + descriptor.Identifier + ".");
            if (host.SameStoredData(local)) return null;
            if (host.State == SavegameRecordState.Unreadable || host.State == SavegameRecordState.Absent && !descriptor.AllowAbsentHost)
                throw new InvalidDataException("The host save has no readable authoritative record for " + descriptor.Identifier + ".");
            return host;
        }

        private static void ValidateOfferedAutoTradeRecord(IReadOnlyList<SavegameRecordDigest> records)
        {
            var descriptor = HostRecords[AutoTradeIndex];
            var record = FindHostRecord(records, descriptor);
            if (record == null || record.State == SavegameRecordState.Absent) return;
            if (record.State == SavegameRecordState.Unreadable)
                throw new InvalidDataException("The local AutoTrade save record is unreadable.");
            hostRecordSources[AutoTradeIndex] = ReadOfferedHostRecord(record, descriptor);
        }

        private static void PlanHostRecord(SavegameLoadPacket proposal, IReadOnlyList<SavegameRecordDigest> local)
        {
            var host = SavegameRecordDigest.WithComparisonHint(proposal.Records, proposal.Reason);
            var downloads = new HostRecordDownload[HostRecords.Length];
            for (int i = 0; i < HostRecords.Length; i++)
            {
                var descriptor = HostRecords[i];
                var selected = RequiredHostRecord(FindHostRecord(host, descriptor), FindHostRecord(local, descriptor), descriptor);
                if (selected != null) downloads[i] = new HostRecordDownload(selected, descriptor.MaximumBytes);
            }
            hostRecordDownloads = downloads;
        }

        private static IReadOnlyList<SavegameRecordDigest> ConfirmHostRecordAcknowledgement(SavegameLoadPacket acknowledgement)
        {
            if (!SavegameRecordComparison.IsValid(acknowledgement.Records)) return acknowledgement.Records;
            var reported = SavegameRecordDigest.WithComparisonHint(acknowledgement.Records, acknowledgement.Reason);
            var selected = new SavegameRecordDigest[HostRecords.Length];
            for (int i = 0; i < HostRecords.Length; i++)
            {
                var descriptor = HostRecords[i];
                selected[i] = RequiredHostRecord(FindHostRecord(pending.Records, descriptor), FindHostRecord(reported, descriptor), descriptor);
            }
            var digest = HostRecordAcknowledgementDigest(selected);
            if (digest == null ? acknowledgement.Metadata != null :
                acknowledgement.Metadata == null || !digest.SequenceEqual(acknowledgement.Metadata))
                throw new InvalidDataException("The peer did not confirm the authoritative host records for this save.");
            if (digest == null) return reported;
            foreach (var record in selected)
                if (record != null) NativeApiLog.Debug(log, "SAVE_HOST_RECORD_CONFIRMED attempt=" + attempt + " record=" + record.Identifier);
            return reported.Select(record => selected.FirstOrDefault(host => host?.Owner == record.Owner &&
                host.Identifier == record.Identifier) ?? record).ToArray();
        }

        private static byte[] CompletedHostRecordAcknowledgement() => hostRecordDownloads == null ? null :
            HostRecordAcknowledgementDigest(hostRecordDownloads.Select(record => record?.Expected).ToArray());

        internal static byte[] HostRecordAcknowledgementDigest(IReadOnlyList<SavegameRecordDigest> selected)
        {
            if (selected.All(record => record == null)) return null;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    var record = selected[i];
                    if (record == null) continue;
                    writer.Write((byte)i); writer.Write((byte)record.State); writer.Write(record.Hash);
                }
                writer.Flush();
                return HashHostRecord(stream.ToArray());
            }
        }

        private static bool AdvanceHostRecord()
        {
            if (HostRecordsReady) return true;
            int index = Array.FindIndex(hostRecordDownloads, record => record != null && !record.Completed);
            waitingReason = "Waiting for host save record " + HostRecords[index].Identifier + ".";
            long now = Stopwatch.GetTimestamp();
            if (now >= nextHostRecordRequest)
            {
                nextHostRecordRequest = now + Stopwatch.Frequency;
                var request = Reply(HostRecordRequest);
                request.Metadata = new byte[1 + sizeof(int)];
                request.Metadata[0] = (byte)index;
                Buffer.BlockCopy(BitConverter.GetBytes(hostRecordDownloads[index].Received), 0, request.Metadata, 1, sizeof(int));
                var result = channel.SendToSteamPeer(request, hostId);
                if (!result.Submitted) throw new InvalidOperationException("Could not request the host save record: " + result.Reason);
            }
            return false;
        }

        private static void ReceiveHostRecord(SavegameLoadPacket packet, ulong sender, Platform_Multiplayer.MPLobby lobby, ulong host)
        {
            if (pending == null || loading || (lobby.isHost && released) || host != hostId ||
                lobby.id.m_SteamID != pending.Lobby || Roster(lobby) != pending.Roster ||
                packet.Lobby != pending.Lobby || packet.Token != pending.Token || packet.Fingerprint != pending.Fingerprint ||
                packet.Roster != pending.Roster || packet.SaveName != pending.SaveName ||
                packet.Checksum != pending.Checksum || packet.Time != pending.Time || packet.Metadata == null ||
                packet.Metadata.Length == 0 || packet.Metadata[0] >= HostRecords.Length) return;
            int index = packet.Metadata[0];
            var descriptor = HostRecords[index];
            if (lobby.isHost && packet.Operation == HostRecordRequest &&
                agreement?.CanAccept(sender, packet.Token, packet.Fingerprint) == true)
            {
                if (packet.Metadata.Length != 1 + sizeof(int)) return;
                int offset = BitConverter.ToInt32(packet.Metadata, 1);
                if (offset < 0 || offset >= descriptor.MaximumBytes || offset % HostRecordChunkBytes != 0) return;
                var offered = FindHostRecord(pending.Records, descriptor);
                if (offered?.State != SavegameRecordState.Present) return;
                byte[] source = hostRecordSources[index] ?? (hostRecordSources[index] = ReadOfferedHostRecord(offered, descriptor));
                if (offset >= source.Length) return;
                var response = Reply(HostRecordChunk);
                int count = Math.Min(HostRecordChunkBytes, source.Length - offset);
                response.Metadata = new byte[1 + 2 * sizeof(int) + count];
                response.Metadata[0] = (byte)index;
                Buffer.BlockCopy(BitConverter.GetBytes(source.Length), 0, response.Metadata, 1, sizeof(int));
                Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, response.Metadata, 1 + sizeof(int), sizeof(int));
                Buffer.BlockCopy(source, offset, response.Metadata, 1 + 2 * sizeof(int), count);
                var result = channel.SendToSteamPeer(response, sender);
                if (!result.Submitted) throw new InvalidOperationException("Could not send the host save record: " + result.Reason);
            }
            else if (!lobby.isHost && sender == host && packet.Operation == HostRecordChunk)
            {
                var download = hostRecordDownloads?[index];
                if (download == null || !download.AddChunk(packet.Metadata)) return;
                if (download.CompletedBytes != null)
                {
                    download.Value = descriptor.Prepare(download.CompletedBytes);
                    string marker = index == AiIndex ? "SAVE_AI_HOST_RECORD_VERIFIED" : "SAVE_AUTOTRADE_HOST_RECORD_VERIFIED";
                    NativeApiLog.Info(log, marker + " attempt=" + attempt + " bytes=" + download.Received);
                }
                nextHostRecordRequest = 0;
                Tick();
            }
        }

        private static byte[] ReadOfferedHostRecord(SavegameRecordDigest offered, HostRecordDescriptor descriptor)
        {
            byte[] bytes = VersionedSaveDataRuntime.ReadHostSaveRecord(localSavePath, descriptor.Identifier, descriptor.MaximumBytes);
            if (bytes == null || !offered.Hash.SequenceEqual(HashHostRecord(bytes)))
                throw new InvalidDataException("Stored save record changed after the readiness digest for " + descriptor.Identifier + ".");
            descriptor.Prepare(bytes);
            return bytes;
        }

        internal static byte[] GetAiHostRecordForLoad(string path)
        {
            if (!RequiresAiHostRecord) return null;
            var download = hostRecordDownloads[AiIndex];
            if (!IsSelectedLocalSave(path) || download.CompletedBytes == null)
                throw new InvalidDataException("The staged host AI military record belongs to a different save load.");
            return download.CompletedBytes;
        }

        internal static void MarkAiHostRecordPrepared() => hostRecordPrepared = true;
        internal static void MarkAiHostRecordApplied() => NativeApiLog.Info(log,
            "SAVE_AI_HOST_RECORD_APPLIED attempt=" + attempt + " record=" + AiHostRecordIdentifier);

        internal static void BindAutoTradeHostRecordToArchive(string path, long missionSessionId)
        {
            if (!loading || hostRecordDownloads?[AutoTradeIndex] == null) return;
            if (!IsSelectedLocalSave(path) || missionSessionId <= 0 || !hostRecordDownloads[AutoTradeIndex].Completed)
                throw new InvalidDataException("The agreed host AutoTrade record did not reach this save archive.");
            autoTradeArchiveSession = missionSessionId;
        }

        internal static bool TryGetAutoTradeHostRecordForLoad(long missionSessionId, string path, out bool? permission)
        {
            permission = null;
            var download = loading ? hostRecordDownloads?[AutoTradeIndex] : null;
            if (download == null) return false;
            if (missionSessionId <= 0 || autoTradeArchiveSession != missionSessionId || !IsSelectedLocalSave(path) || !download.Completed)
                throw new InvalidDataException("The confirmed AutoTrade record does not belong to this completed save load.");
            permission = download.Value;
            return true; // An explicit absent host record takes the existing unconfirmed/default path.
        }

        private static bool IsSelectedLocalSave(string path) =>
            string.Equals(Path.GetFullPath(path), localSavePath, StringComparison.OrdinalIgnoreCase);

        internal static void RejectAutoTradeHostRecord(string reason)
        {
            try { RejectNativeAdmission(pending?.Token, reason); }
            catch (Exception error) { NativeApiLog.Error(log, "Could not cancel the rejected AutoTrade save admission: " + error.Message); }
        }

        private static void ClearHostRecord()
        {
            hostRecordDownloads = null;
            Array.Clear(hostRecordSources, 0, hostRecordSources.Length);
            nextHostRecordRequest = 0;
            hostRecordPrepared = false;
            autoTradeArchiveSession = 0;
        }

        private static void WarnUnknownSaveRecords()
        {
            try
            {
                foreach (string identifier in VersionedSaveDataRuntime.FindUnknownSaveRecords(localSavePath))
                    NativeApiLog.Warning(log, "SAVE_UNKNOWN_MOD_RECORD attempt=" + attempt + " record=" + identifier + "; using each player's local archive.");
            }
            catch (Exception error) { NativeApiLog.Warning(log, "Could not inspect unregistered save records: " + error.Message); }
        }

        private static byte[] HashHostRecord(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private sealed class HostRecordDescriptor
        {
            internal HostRecordDescriptor(string identifier, int maximumBytes, bool allowAbsentHost, Func<byte[], bool?> prepare)
            { Identifier = identifier; MaximumBytes = maximumBytes; AllowAbsentHost = allowAbsentHost; Prepare = prepare; }
            internal readonly string Identifier;
            internal readonly int MaximumBytes;
            internal readonly bool AllowAbsentHost;
            internal readonly Func<byte[], bool?> Prepare;
        }

        private sealed class HostRecordDownload
        {
            internal readonly SavegameRecordDigest Expected;
            private readonly int maximumBytes;
            private byte[] bytes;

            internal HostRecordDownload(SavegameRecordDigest expected, int maximumBytes)
            { Expected = expected; this.maximumBytes = maximumBytes; }
            internal int Received { get; private set; }
            internal byte[] CompletedBytes { get; private set; }
            internal bool Completed => Expected.State == SavegameRecordState.Absent || CompletedBytes != null;
            internal bool? Value { get; set; }

            internal bool AddChunk(byte[] chunk)
            {
                if (Completed || chunk.Length < 1 + 2 * sizeof(int)) return false;
                int total = BitConverter.ToInt32(chunk, 1), offset = BitConverter.ToInt32(chunk, 1 + sizeof(int));
                if (offset != Received) return false; // The requested offset will be retried if the response is missing.
                int count = chunk.Length - 1 - 2 * sizeof(int);
                if (total <= offset || total > maximumBytes || (bytes != null && bytes.Length != total) ||
                    count != Math.Min(HostRecordChunkBytes, total - offset))
                    throw new InvalidDataException("The host save record chunk has invalid bounds for " + Expected.Identifier + ".");
                if (bytes == null) bytes = new byte[total];
                Buffer.BlockCopy(chunk, 1 + 2 * sizeof(int), bytes, offset, count);
                Received += count;
                if (Received == total)
                {
                    if (!Expected.Hash.SequenceEqual(HashHostRecord(bytes)))
                        throw new InvalidDataException("The received record does not match the host save digest for " + Expected.Identifier + ".");
                    CompletedBytes = bytes;
                }
                return true;
            }
        }
    }
}
