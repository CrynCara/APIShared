using System;
using System.Collections.Generic;

namespace APIShared.Buildings.Variants
{
    // Placement clicks whose build order the game accepted. A click becomes an entry only when the native click handler
    // queued exactly one build order (Chore 28) for its player; the entry then belongs to that order, by its Chore slot,
    // sender and command ID, and is taken only by the build which that order executes. A click the game refused, for
    // example for missing goods, leaves nothing behind. An entry lives exactly as long as its order is pending: neither
    // wall time nor the number of waiting orders ends it. Entries whose order is no longer pending, or whose slot holds
    // another order, are reclaimed on the next click or execution, so there is at most one entry per slot. Callers
    // serialize access.
    internal sealed class BuildingVariantClicks
    {
        internal readonly struct Click
        {
            internal Click(BuildingVariant variant, int player, int x, int y, int commandId, int slot)
            { Variant = variant; Player = player; X = x; Y = y; CommandId = commandId; Slot = slot; }
            internal readonly BuildingVariant Variant;
            internal readonly int Player, X, Y, CommandId, Slot;
        }

        private readonly List<Click> clicks = new List<Click>();
        internal int Count => clicks.Count;

        // pending tells whether an entry's order still waits in its slot; null when the queue cannot be read, which keeps
        // every entry.
        internal void Add(Click click, Func<Click, bool> pending)
        {
            if (click.Slot < 0 || click.Slot >= BuildingVariantChoreQueue.Slots) throw new ArgumentOutOfRangeException(nameof(click));
            Reclaim(pending);
            clicks.RemoveAll(other => other.Slot == click.Slot);   // the slot now holds the new order
            clicks.Add(click);
        }

        // The click of the build order which is executing now.
        internal bool TryTake(int commandId, int player, int x, int y, int size, Func<Click, bool> pending, out Click click)
        {
            int index = clicks.FindIndex(entry => entry.CommandId == commandId && entry.Player == player);
            click = index >= 0 ? clicks[index] : default;
            if (index >= 0) clicks.RemoveAt(index);   // the order is used up even if its build does not cover the click
            Reclaim(pending);
            return index >= 0 && BuildingVariantPlanMatch.Covers(x, y, size, click.X, click.Y);
        }

        internal void Clear() => clicks.Clear();

        private void Reclaim(Func<Click, bool> pending)
        {
            if (pending != null) clicks.RemoveAll(entry => !pending(entry));
        }
    }

    // The native Chore queue as the placement click handler fills it (audited image: the click handler queues opcode 28
    // through 0x23990 at 0x9215E). An entry is 0x500 bytes at manager + 0xB0BF8: +4 the issuing player, +8 the opcode,
    // +9 the state (1..9 pending), +12 the command ID, which is the issuer times 100,000,000 plus the counter at
    // manager + 0xDA0 that 0x23990 increments once per queued command.
    internal static class BuildingVariantChoreQueue
    {
        internal const byte BuildOpcode = 28;
        internal const int Slots = 500, CounterOffset = 0xDA0, EntriesOffset = 0xB0BF8, EntryBytes = 0x500;

        internal static int ReadCounter(long manager, Func<IntPtr, int> readInt) => readInt(new IntPtr(manager + CounterOffset));

        // The command ID and slot of the one pending build order of the player queued while the counter went from before to
        // after; zero when there is none or more than one. A bounded scan at click time only.
        internal static int FindQueuedBuild(long manager, int player, int before, int after, Func<IntPtr, int> readInt, Func<IntPtr, byte> readByte,
            out int slotFound)
        {
            slotFound = -1;
            if (manager <= 0 || player < 1 || player > 8 || unchecked(after - before) <= 0 || unchecked(after - before) > Slots) return 0;
            int found = 0;
            for (int slot = 0; slot < Slots; slot++)
            {
                long entry = manager + EntriesOffset + slot * (long)EntryBytes;
                if (readByte(new IntPtr(entry + 8)) != BuildOpcode) continue;
                sbyte state = unchecked((sbyte)readByte(new IntPtr(entry + 9)));
                if (state <= 0 || state >= 10 || readInt(new IntPtr(entry + 4)) != player) continue;
                int commandId = readInt(new IntPtr(entry + 12));
                int counter = unchecked(commandId - player * 100000000);
                if (unchecked(counter - before) < 0 || unchecked(after - counter) <= 0) continue;
                if (found != 0) { slotFound = -1; return 0; }   // ambiguous
                found = commandId;
                slotFound = slot;
            }
            return found;
        }

        // Whether the slot still holds the click's own build order, not yet carried out: opcode 28, a pending state, the
        // same sender and the same command ID. A completed order or a slot reused by another order answers false.
        internal static bool IsPending(long manager, BuildingVariantClicks.Click click, Func<IntPtr, int> readInt, Func<IntPtr, byte> readByte)
        {
            if (manager <= 0 || click.Slot < 0 || click.Slot >= Slots) return false;
            long entry = manager + EntriesOffset + click.Slot * (long)EntryBytes;
            if (readByte(new IntPtr(entry + 8)) != BuildOpcode) return false;
            sbyte state = unchecked((sbyte)readByte(new IntPtr(entry + 9)));
            return state > 0 && state < 10 && readInt(new IntPtr(entry + 4)) == click.Player && readInt(new IntPtr(entry + 12)) == click.CommandId;
        }
    }
}
