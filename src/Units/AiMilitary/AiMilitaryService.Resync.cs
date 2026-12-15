using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using APIShared.Multiplayer;
using APIShared.Savegames;
using APIShared.Units.AiMilitary.Native;
using APIShared.Units.AiMilitary.Orders;
using APIShared.Units.AiMilitary.Quota;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Units.AiMilitary
{
    internal sealed unsafe partial class AiMilitaryService
    {
        private const int RepairSchema = 1;
        private const int MaximumRepairBytes = VersionedSaveRecordCodec.HeaderSize +
            4 * (VersionedSaveRecordCodec.MaximumEntryBytes + sizeof(ushort) + sizeof(int)) +
            (5 + 10 + 5 + 6) + sizeof(ushort) + sizeof(int) + 7 + sizeof(int) + (UnitIdLimit - 1) * PendingRowBytes;
        private const int PendingRowBytes = sizeof(int) + sizeof(byte) + sizeof(int);

        private bool repairing;

        internal void RegisterResync()
        {
            if (!MultiplayerResyncData.TryRegisterWithCheckpoint<RepairState>(APISharedPlugin.PluginGuid,
                AiMilitarySaveComparison.RecordId, RepairSchema, MaximumRepairBytes,
                CaptureRepair, PrepareRepair, CommitRepair, CaptureCheckpoint, out string reason))
                throw new InvalidOperationException("AI military resync data unavailable: " + reason);
            if (!MultiplayerResyncEvents.TryRegister(APISharedPlugin.PluginGuid, AiMilitarySaveComparison.RecordId,
                BeginRepair, CompleteRepair, out reason))
                throw new InvalidOperationException("AI military resync lifecycle unavailable: " + reason);
        }

        private void BeginRepair() => repairing = true;

        private void CompleteRepair()
        {
            repairing = false;
            if ((pendingWork.Count != 0 || retired.Count != 0) && !Wake())
                throw new InvalidOperationException("AI military work cannot resume after repair.");
        }

        private byte[] CaptureRepair()
        {
            if (!ready) return Array.Empty<byte>();
            if (!repairing || !Monitor.IsEntered(engine))
                throw new InvalidOperationException("AI military capture requires the active repair boundary.");
            return CaptureCheckpoint();
        }

        private byte[] CaptureCheckpoint()
        {
            if (!ready) return Array.Empty<byte>();
            var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                { "units", CaptureUnits() },
                { "additional", CaptureAdditional() },
                { "quota", AiMilitaryQuotaRuntime.Capture(includeFold: false) },
                { "orders", orders.CaptureRepair() },
                { "pending", CapturePendingRepair() }
            };
            return VersionedSaveRecordCodec.Encode(RepairSchema, RepairSchema, entries) ??
                throw new InvalidDataException("AI military state exceeds its repair record bounds.");
        }

        private RepairState PrepareRepair(ReadOnlyMemory<byte> bytes)
        {
            if (!ready && bytes.IsEmpty) return null;
            if (!ready || bytes.IsEmpty)
                throw new InvalidDataException("Peers disagree on AI military repair availability.");
            if (!repairing || !Monitor.IsEntered(engine))
                throw new InvalidOperationException("AI military preparation requires the active repair boundary.");
            var record = VersionedSaveRecordCodec.Decode(bytes.ToArray(), RepairSchema);
            if (record.Status != VersionedSaveRecordCodec.DecodeStatus.Valid || record.RecordVersion != RepairSchema ||
                !record.Entries.TryGet("units", out byte[] unitBytes) ||
                !record.Entries.TryGet("additional", out byte[] additionalBytes) ||
                !record.Entries.TryGet("quota", out byte[] quotaBytes) ||
                !record.Entries.TryGet("orders", out byte[] orderBytes) ||
                !record.Entries.TryGet("pending", out byte[] pendingBytes))
                throw new InvalidDataException("Invalid AI military repair record.");

            var next = new RepairState();
            foreach (var saved in DecodeUnits(unitBytes))
            {
                GameUnit* unit = RequireRepairUnit(saved);
                var entry = new Tracked(saved.Owner, saved.Identity, saved.Player, saved.Type, saved.Assignment,
                    false, saved.Declaration, null) { Pending = saved.Pending, Protected = saved.Protected, Private = saved.Private };
                if (entry.Protected && entry.Private.Id != 0 && UnitAccess.IsReallyAlive(unit) &&
                    GamePlayerManagerAPI.Instance.IsAIPlayer(entry.Player) &&
                    (!backend.IsCurrent(entry.Private) || !backend.HasMember(entry.Private, entry.Unit.UnitId) ||
                     unit->r_TribeId != entry.Private.Id || unit->r_AITribeRole != AiMilitaryNativeBackend.UnmanagedRole))
                    throw new InvalidDataException("Repaired world cannot establish AI military protection for " + entry.Unit + ".");
                AiGroupRef group = default;
                if (!entry.Pending && saved.Status == AiMilitaryAssignmentStatus.Applied &&
                    TryGroup(unit->r_TribeId, out var current) && backend.HasMember(current, entry.Unit.UnitId))
                    group = new AiGroupRef(current.Id, current.GlobalId, current.Owner);
                entry.Last = Result(entry, saved.Status, saved.Reason, string.Empty, group);
                next.Tracked.Add(entry.Unit.UnitId, entry);
            }
            PreparePendingRepair(pendingBytes, next);
            foreach (var saved in DecodeAdditional(additionalBytes))
            {
                RequireRepairUnit(saved);
                next.Additional[saved.Identity.UnitId] = saved.Identity.GlobalId;
            }
            next.Quota = AiMilitaryQuotaRuntime.PrepareRepair(quotaBytes, next.Additional);
            next.Orders = orders.PrepareRepair(orderBytes, generation);
            return next;
        }

        private byte[] CapturePendingRepair()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0);
                int count = 0;
                foreach (var entry in pendingWork)
                {
                    if (!entry.Pending || !IsTracked(entry) || !TryUnit(entry.Unit, out GameUnit* unit) ||
                        !AiMilitarySaveLifetime.CanCapture(in *unit)) continue;
                    int? firstTick = entry.InitializationWait.FirstObservedTick;
                    writer.Write(entry.Unit.UnitId);
                    writer.Write(firstTick.HasValue);
                    writer.Write(firstTick.GetValueOrDefault());
                    count++;
                }
                stream.Position = 0;
                writer.Write(count);
                return stream.ToArray();
            }
        }

        private static void PreparePendingRepair(byte[] bytes, RepairState next)
        {
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                if (bytes.Length < sizeof(int)) throw new InvalidDataException("Missing AI military pending work count.");
                int count = reader.ReadInt32();
                if (count < 0 || count > next.Tracked.Count || bytes.Length != sizeof(int) + count * PendingRowBytes)
                    throw new InvalidDataException("Invalid AI military pending work length.");
                for (int i = 0; i < count; i++)
                {
                    int id = reader.ReadInt32();
                    byte started = reader.ReadByte();
                    int firstTick = reader.ReadInt32();
                    if (started > 1 || !next.Tracked.TryGetValue(id, out var entry) || !entry.Pending || entry.InWork)
                        throw new InvalidDataException("Invalid AI military pending work for unit " + id + ".");
                    entry.InitializationWait = new AiInitializationWaitBudget(started == 1 ? firstTick : (int?)null);
                    entry.InWork = true;
                    next.Pending.Add(entry);
                }
            }
            foreach (var entry in next.Tracked.Values)
                if (entry.Pending && !entry.InWork)
                    throw new InvalidDataException("Missing AI military pending work for " + entry.Unit + ".");
        }

        private static GameUnit* RequireRepairUnit(SaveUnit saved)
        {
            if (!TryUnit(saved.Identity, out GameUnit* unit) || !AiMilitarySaveLifetime.CanCapture(in *unit) ||
                unit->r_UnitChimp != saved.Type || unit->r_ControllableForPlayerId != saved.Player)
                throw new InvalidDataException("AI military repair identity does not match the repaired unit " + saved.Identity + ".");
            return unit;
        }

        private void CommitRepair(RepairState state)
        {
            if (state == null) return;
            AiMilitaryQuotaRuntime.CommitRepair(state.Quota);
            tracked = state.Tracked;
            pendingWork = state.Pending;
            orders = state.Orders;
            Volatile.Write(ref additional, state.Additional);
        }

        private sealed class RepairState
        {
            internal readonly Dictionary<int, Tracked> Tracked = new Dictionary<int, Tracked>();
            internal readonly List<Tracked> Pending = new List<Tracked>();
            internal readonly uint[] Additional = new uint[UnitIdLimit];
            internal AiMilitaryQuotaRuntime.PreparedRepair Quota;
            internal AiOrderLedger Orders;
        }
    }
}
