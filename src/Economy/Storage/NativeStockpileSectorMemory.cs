using System;

namespace APIShared.Economy
{
    // Raw access to one goods-yard (type 10) sector record in the native building manager.
    // Offsets are relative to the record (manager + ArrayOffset + slot * Stride); they are the
    // fields 0x6E620 and the stockpile primitives read (R2 1.1). RES and TYPE are 16-bit native
    // fields: the writer touches only their low two bytes, never the adjacent words.
    //
    // Callers own all authority: the engine monitor, a confirmed world and the commit order.
    // The split between TryValidate and Store follows the NativeStorage commit aperture: every
    // check runs first, then Store performs only raw field stores (no allocation, no native call,
    // no exception for a validated batch). The visual refresh (0x6E620) is the caller's
    // post-commit step.
    internal static unsafe class StockpileSectorMemory
    {
        internal const int ArrayOffset = 0x5C, Stride = 0x32C, Slots = 4000;
        internal const int ManagerExtent = ArrayOffset + Slots * Stride;
        internal const int ReservedOffset = 0x9C, AliveOffset = 0xD0, TypeOffset = 0xD2, OwnerOffset = 0xD6, GlobalIdOffset = 0xD8;
        internal const int TileXOffset = 0xEE, TileYOffset = 0xF0, CountersOffset = 0x120, AggregateOffset = 0x184;
        internal const int MaxStackOffset = 0x188, GoodTypeOffset = 0x18C, GroupIdOffset = 0x2A8, Counters = 25;

        internal static byte* Record(byte* manager, int slot) => manager + ArrayOffset + (long)slot * Stride;

        // One momentary read. False only for a null manager or a slot outside 1..3999; a dead or
        // foreign record reads successfully and classifies as Unavailable.
        internal static bool TryRead(byte* manager, int slot, out StockpileProbe probe)
        {
            probe = default;
            if (manager == null || slot < 1 || slot >= Slots) return false;
            byte* record = Record(manager, slot);
            uint* counters = (uint*)(record + CountersOffset);
            long total = 0; int first = -1, firstQuantity = 0;
            for (int good = 0; good < Counters; good++)
            {
                uint value = counters[good];
                total += value;
                if (first < 0 && value != 0) { first = good; firstQuantity = value > int.MaxValue ? -1 : (int)value; }
            }
            probe = new StockpileProbe(*(short*)(record + AliveOffset) == StockpileProbe.AliveValue,
                *(ushort*)(record + TypeOffset), slot, *(uint*)(record + GlobalIdOffset), *(ushort*)(record + OwnerOffset),
                *(int*)(record + GroupIdOffset), *(ushort*)(record + TileXOffset), *(ushort*)(record + TileYOffset),
                total, first, firstQuantity, *(uint*)(record + AggregateOffset), *(uint*)(record + MaxStackOffset),
                *(short*)(record + GoodTypeOffset), *(short*)(record + ReservedOffset));
            return true;
        }

        // All-or-none precondition check of a write batch against the current records:
        // same live identity (slot, GlobalId, owner), at most one write per slot, and
        //   Apply       -> counter-free sector (native empty, an erased or own marker)
        //   Release     -> marker signature (either form) still present
        //   Reservation -> hidden marker whose RES was cleared
        //   Visual      -> marker signature still present
        internal static bool TryValidate(byte* manager, StockpileMarkerWrite[] writes, out string reason)
        {
            reason = string.Empty;
            if (manager == null || writes == null) { reason = "A native building manager and a write batch are required."; return false; }
            for (int i = 0; i < writes.Length; i++)
            {
                StockpileMarkerWrite write = writes[i];
                for (int j = 0; j < i; j++)
                    if (writes[j].Slot == write.Slot) { reason = "Stockpile slot " + write.Slot + " has more than one write."; return false; }
                if (!TryRead(manager, write.Slot, out StockpileProbe sector) ||
                    !sector.SameIdentity(write.Slot, write.GlobalId, write.PlayerId))
                { reason = "Stockpile slot " + write.Slot + " is no longer the planned sector."; return false; }
                bool admitted;
                switch (write.Operation)
                {
                    case StockpileMarkerOperation.Apply:
                        admitted = sector.CounterTotal == 0 && sector.FirstGood < 0; break;
                    case StockpileMarkerOperation.Release:
                    case StockpileMarkerOperation.Visual:
                        admitted = sector.HasMarker; break;
                    case StockpileMarkerOperation.Reservation:
                        admitted = sector.State == StockpileSectorState.MarkedWithoutReservation; break;
                    default:
                        admitted = false; break;
                }
                if (!admitted)
                { reason = "Stockpile slot " + write.Slot + " no longer matches the " + write.Operation + " precondition."; return false; }
            }
            return true;
        }

        // Raw stores of a batch TryValidate accepted under the same monitor scope. TYPE is written
        // only by Apply; Release leaves it as the game last set it (0x6E620 ignores TYPE at AGG 0).
        internal static void Store(byte* manager, StockpileMarkerWrite[] writes)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                StockpileMarkerWrite write = writes[i];
                byte* record = Record(manager, write.Slot);
                int? type = write.GoodType;
                if (type.HasValue) *(short*)(record + GoodTypeOffset) = (short)type.Value;
                if (write.WritesMax) *(uint*)(record + MaxStackOffset) = (uint)write.MaxStack;
                *(short*)(record + ReservedOffset) = (short)write.Reserved;
                if (write.WritesAggregate) *(uint*)(record + AggregateOffset) = (uint)write.Aggregate;
            }
        }
    }
}
