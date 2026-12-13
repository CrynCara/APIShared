using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Units.AiMilitary.Native;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units.AiMilitary.Orders
{
    // Process lifetime, world-generation scoped. Observers publish effective arguments
    // and the raw original result, never SE's reconstructed Post arguments/return value.
    internal sealed unsafe class AiOrderLedger
    {
        private readonly AiMilitaryNativeBackend backend;
        private Dictionary<AiNativeGroup, AiCurrentOrder> orders = new Dictionary<AiNativeGroup, AiCurrentOrder>();
        private long generation;
        internal AiOrderLedger(AiMilitaryNativeBackend backend) { this.backend = backend ?? throw new ArgumentNullException(nameof(backend)); }
        internal void Clear(long worldGeneration) { generation = worldGeneration; orders.Clear(); }
        internal void Invalidate(AiNativeGroup group) { orders.Remove(group); }
        internal void ObserveMove(long worldGeneration, AiNativeGroup group, int x, int y,
            short patrol, bool newOrder, int moveType, long rawOriginalResult)
        {
            if (!CanObserve(worldGeneration, group)) return;
            if (rawOriginalResult == 0) return;
            orders[group] = new AiCurrentOrder(patrol != 0 ? AiOrderKind.Patrol : AiOrderKind.Move, x, y, moveType: moveType);
        }
        internal void ObserveTarget(long worldGeneration, AiNativeGroup group, int command,
            int arg1, int arg2, int arg3, long rawOriginalResult)
        {
            if (!CanObserve(worldGeneration, group) || rawOriginalResult == 0) return;
            // Root's target observer must resolve stable target identity from effective
            // arguments. Unknown commands supersede, rather than retaining an old move.
            if (command == 31) orders[group] = new AiCurrentOrder(AiOrderKind.Stop, command: command);
            else orders.Remove(group);
        }
        internal void ObserveAccepted(long worldGeneration, AiNativeGroup group, AiCurrentOrder order, long rawOriginalResult)
        {
            if (CanObserve(worldGeneration, group) && rawOriginalResult != 0)
            { if (order.Kind == AiOrderKind.Unknown) orders.Remove(group); else orders[group] = order; }
        }
        // APIShared's own initial order for the first member of an empty group. Valid while every
        // group command is observed: 11B520 move, 11E960 targeted (incl. 199C70) and 122B40 strategic
        // (audit FBCB9319: harassment 3E200 and siege dispatch only command through these), and
        // foreign single-unit routes (196280) invalidate the group. Never overwrites an observation.
        internal void RecordAdmissionOrder(long worldGeneration, AiNativeGroup group, AiCurrentOrder order)
        {
            if (CanObserve(worldGeneration, group) && order.Kind != AiOrderKind.Unknown && !orders.ContainsKey(group))
                orders[group] = order;
        }
        internal void ObserveStrategic(long worldGeneration, AiNativeGroup group, int action, long rawOriginalResult)
        {
            if (!CanObserve(worldGeneration, group) || rawOriginalResult == 0) return;
            if (backend.TryCaptureStrategicIntent(group, action, out var order)) orders[group] = order;
            else orders.Remove(group);
        }
        private bool CanObserve(long value, AiNativeGroup group) => value == generation && backend.IsCurrent(group);

        internal bool TryGetCurrent(long worldGeneration, AiNativeGroup group, out AiCurrentOrder order, out string reason)
        {
            order = default(AiCurrentOrder);
            if (!CanObserve(worldGeneration, group) || !orders.TryGetValue(group, out var accepted))
            { reason = "CurrentOrderUnknown: no current accepted order exists for this group identity and world."; return false; }
            if (!TryResolveCurrentGroup(group, accepted, out order))
            {
                orders.Remove(group);
                reason = "CurrentOrderUnknown: the accepted order's execution lifetime cannot be confirmed.";
                return false;
            }
            if (accepted.Kind == AiOrderKind.Move && order.Kind == AiOrderKind.Idle) orders[group] = order;
            reason = string.Empty;
            return true;
        }

        private bool TryResolveCurrentGroup(AiNativeGroup group, AiCurrentOrder accepted, out AiCurrentOrder order)
        {
            order = accepted;
            if (order.Kind == AiOrderKind.Patrol)
            {
                byte* raw = backend.Tribe(group);
                int count = *(short*)(raw + 0x5DE), index = *(short*)(raw + 0x5DC);
                if (*(short*)(raw + 0x582) == 0 || count < 1 || count > 10 || index < 0 || index >= count)
                    return Expired(out order);
                int x = *(short*)(raw + 0x5B4 + index * 4), y = *(short*)(raw + 0x5B6 + index * 4);
                if (!backend.IsMapPosition(x, y)) return Expired(out order);
                order = new AiCurrentOrder(AiOrderKind.Patrol, x, y, moveType: order.MoveType);
            }
            else if (order.Kind == AiOrderKind.Move && backend.IsGroupMovementCompleted(group))
                order = new AiCurrentOrder(AiOrderKind.Idle);
            else if (order.Kind == AiOrderKind.Strategic && !backend.IsStrategicIntentCurrent(group, order))
                return Expired(out order);
            else if (order.Kind == AiOrderKind.DigMoat && !backend.IsDigMoatIntentCurrent(group, order))
                return Expired(out order);
            return true;
        }
        private static bool Expired(out AiCurrentOrder order) { order = default; return false; }

        internal byte[] Capture() => Capture(forRepair: false);
        internal byte[] CaptureRepair() => Capture(forRepair: true);

        private byte[] Capture(bool forRepair)
        {
            var keys = new List<AiNativeGroup>(orders.Keys);
            keys.Sort((a, b) => { int value = a.Owner.CompareTo(b.Owner); if (value != 0) return value;
                value = a.Id.CompareTo(b.Id); return value != 0 ? value : a.GlobalId.CompareTo(b.GlobalId); });
            var current = new List<KeyValuePair<AiNativeGroup, AiCurrentOrder>>();
            // A save or digest may resolve a completed move to Idle without recording it as a live observation.
            foreach (var key in keys)
                if (backend.IsCurrent(key) && TryResolveCurrentGroup(key, orders[key], out var order))
                    current.Add(new KeyValuePair<AiNativeGroup, AiCurrentOrder>(key, order));
            if (current.Count > 4500) throw new InvalidDataException("Too many AI order records.");
            using (var memory = new MemoryStream())
            using (var writer = new BinaryWriter(memory))
            {
                writer.Write(forRepair ? 0x324F4941 : 0x314F4941); writer.Write(current.Count); // AIO2 adds target liveness.
                foreach (var pair in current)
                {
                    var group = pair.Key; var order = pair.Value;
                    writer.Write(group.Id); writer.Write(group.GlobalId); writer.Write(group.Owner);
                    writer.Write((int)order.Kind); writer.Write(order.X); writer.Write(order.Y); writer.Write(order.Command);
                    writer.Write(order.TargetId); writer.Write(order.TargetGlobalId); writer.Write(order.Action); writer.Write(order.Extra); writer.Write(order.MoveType);
                    if (forRepair) writer.Write(HasCurrentTarget(order));
                }
                return memory.ToArray();
            }
        }

        internal void Restore(byte[] payload, long worldGeneration)
        {
            // Keep the save loader's lifetime policy and rebind only after parsing all rows.
            orders = Decode(payload);
            generation = worldGeneration;
            foreach (var group in new List<AiNativeGroup>(orders.Keys))
                if (!TryGetCurrent(worldGeneration, group, out _, out _)) orders.Remove(group);
        }

        internal static void ValidateArchive(byte[] payload) => Decode(payload);

        internal void ValidateHostArchiveWorld(byte[] payload)
        {
            foreach (var row in Decode(payload))
                if (!backend.IsCurrent(row.Key) || !TryResolveCurrentGroup(row.Key, row.Value, out var current) ||
                    current.Kind != row.Value.Kind || current.X != row.Value.X || current.Y != row.Value.Y)
                    throw new InvalidDataException("The local native save cannot establish the host AI order for group " +
                        row.Key.Id + "/" + row.Key.GlobalId + ".");
            // AIO1 does not report whether an Attack target was live at save time. Its
            // recorded identity is retained without rebinding the slot to another lifetime.
        }

        internal AiOrderLedger PrepareRepair(byte[] payload, long worldGeneration)
        {
            var targets = new Dictionary<AiNativeGroup, bool>();
            var candidate = new AiOrderLedger(backend) { generation = worldGeneration, orders = Decode(payload, targets) };
            foreach (var row in candidate.orders)
            {
                // An accepted attack with an expired target still differs from unknown.
                // Both peers must agree on liveness without aliasing a reused target slot.
                if (!backend.IsCurrent(row.Key) || !TryResolveCurrentGroup(row.Key, row.Value, out var current) ||
                    HasCurrentTarget(current) != targets[row.Key] ||
                    current.Kind != row.Value.Kind || current.X != row.Value.X || current.Y != row.Value.Y)
                    throw new InvalidDataException("The repaired world does not confirm AI order for group " +
                        row.Key.Id + "/" + row.Key.GlobalId + ".");
            }
            return candidate;
        }

        private bool HasCurrentTarget(AiCurrentOrder order)
        {
            if (order.Kind == AiOrderKind.AttackUnit)
                return order.TargetGlobalId != 0 && backend.TryUnit(order.TargetId, order.TargetGlobalId, out _, out _);
            if (order.Kind == AiOrderKind.AttackBuilding)
                return order.TargetGlobalId != 0 && BuildingAccess.TryGetById(order.TargetId, out GameBuilding* target, out _) &&
                    target->r_GlobalId == order.TargetGlobalId && target->r_AliveState == AliveState.IsAlive;
            return true;
        }

        private static Dictionary<AiNativeGroup, AiCurrentOrder> Decode(byte[] payload,
            Dictionary<AiNativeGroup, bool> targets = null)
        {
            int rowBytes = targets == null ? 48 : 49;
            if (payload == null || payload.Length < 8 || payload.Length > 8 + 4500 * rowBytes)
                throw new InvalidDataException("AI order payload length is outside its bounded format.");
            var parsed = new Dictionary<AiNativeGroup, AiCurrentOrder>();
            using (var memory = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(memory))
            {
                if (reader.ReadInt32() != (targets == null ? 0x314F4941 : 0x324F4941))
                    throw new InvalidDataException("Unsupported AI order payload format.");
                int count = reader.ReadInt32();
                if (count < 0 || count > 4500 || payload.Length != 8 + count * rowBytes)
                    throw new InvalidDataException("AI order record count/length differs.");
                for (int i = 0; i < count; i++)
                {
                    int id = reader.ReadInt32(); uint global = reader.ReadUInt32(); int owner = reader.ReadInt32();
                    int kind = reader.ReadInt32(), x = reader.ReadInt32(), y = reader.ReadInt32(), command = reader.ReadInt32();
                    int target = reader.ReadInt32(); uint targetGlobal = reader.ReadUInt32();
                    int action = reader.ReadInt32(), extra = reader.ReadInt32(), moveType = reader.ReadInt32();
                    if (id <= 0 || id >= 4500 || global == 0 || owner < 1 || owner > 8 ||
                        kind <= (int)AiOrderKind.Unknown || kind > (int)AiOrderKind.AttackTile || (uint)x >= 800 || (uint)y >= 800 ||
                        command < 0 || command > ushort.MaxValue || target < 0 || target > ushort.MaxValue ||
                        action < 0 || action > ushort.MaxValue)
                        throw new InvalidDataException("Invalid AI order identity or domain value.");
                    // moveType is the caller's raw informational value and has no closed domain:
                    // ObserveMove stores it unvalidated, and the Extender's TribeMoveType.Fast is -255.
                    var group = new AiNativeGroup(id, global, owner);
                    if (parsed.ContainsKey(group)) throw new InvalidDataException("Duplicate AI order identity.");
                    parsed.Add(group, new AiCurrentOrder((AiOrderKind)kind, x, y, command, target, targetGlobal, action, extra, moveType));
                    if (targets != null)
                    {
                        byte targetCurrent = reader.ReadByte();
                        if (targetCurrent > 1) throw new InvalidDataException("Invalid AI order target lifetime.");
                        targets.Add(group, targetCurrent == 1);
                    }
                }
            }
            return parsed;
        }
    }
}
