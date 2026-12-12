using System;
using System.Collections.Generic;

namespace APIShared.Buildings.Variants
{
    // Placement clicks whose build order the game accepted. A click becomes an entry only when the native click handler
    // queued exactly one build order (Chore 28) for its player; the entry then belongs to that order's command ID and is
    // taken only by the build which that order executes. A click the game refused, for example for missing goods, leaves
    // nothing behind. Callers serialize access.
    internal sealed class BuildingVariantClicks
    {
        internal const int Maximum = 32;
        // Only housekeeping: an entry is taken by its own order and by nothing else, however old it is.
        internal const int LifetimeMilliseconds = 120000;

        internal readonly struct Click
        {
            internal Click(BuildingVariant variant, int player, int x, int y, int commandId, int time)
            { Variant = variant; Player = player; X = x; Y = y; CommandId = commandId; Time = time; }
            internal readonly BuildingVariant Variant;
            internal readonly int Player, X, Y, CommandId, Time;
        }

        private readonly List<Click> clicks = new List<Click>();
        internal int Count => clicks.Count;

        internal void Add(Click click, int now)
        {
            Prune(now);
            if (clicks.Count == Maximum) clicks.RemoveAt(0);
            clicks.Add(click);
        }

        // The click of the build order which is executing now.
        internal bool TryTake(int commandId, int player, int x, int y, int size, int now, out Click click)
        {
            Prune(now);
            for (int i = 0; i < clicks.Count; i++)
            {
                click = clicks[i];
                if (click.CommandId != commandId || click.Player != player) continue;
                clicks.RemoveAt(i);   // the order is used up even if its build does not cover the click
                return BuildingVariantPlanMatch.Covers(x, y, size, click.X, click.Y);
            }
            click = default;
            return false;
        }

        internal void Clear() => clicks.Clear();

        private void Prune(int now) => clicks.RemoveAll(click => unchecked(now - click.Time) > LifetimeMilliseconds);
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

        // The command ID of the one pending build order of the player queued while the counter went from before to after;
        // zero when there is none or more than one. A bounded scan at click time only.
        internal static int FindQueuedBuild(long manager, int player, int before, int after, Func<IntPtr, int> readInt, Func<IntPtr, byte> readByte)
        {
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
                if (found != 0) return 0;   // ambiguous
                found = commandId;
            }
            return found;
        }
    }
}
