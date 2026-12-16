using System;
using System.Collections.Generic;
using System.Threading;

namespace APIShared.Units
{
    // Per-slot variant overrides read by native stubs: attack range (UnitVariantRangeNative, value = range) and
    // pathfinding type (UnitVariantPathNative, value = UnitVariantPathNative.Encode). One 8-byte entry per one-based
    // unit slot: low dword = value (0 = no override), high dword = the unit's GlobalId. Each entry is written as one
    // aligned 64-bit store, so a reader never pairs a value with another unit's GlobalId. Rebuilds rewrite only changed
    // entries and zero entries of slots that left the set; the memory is caller-owned (unmanaged, zeroed).
    internal sealed unsafe class UnitVariantSlotTable
    {
        internal const int EntrySize = 8;
        private readonly long* entries;
        private readonly int[] stamps;
        private readonly List<int> active = new List<int>();
        private int generation = 1;

        internal UnitVariantSlotTable(IntPtr memory, int slots)
        {
            if (memory == IntPtr.Zero) throw new ArgumentNullException(nameof(memory));
            if (slots < 2) throw new ArgumentOutOfRangeException(nameof(slots));
            entries = (long*)memory; Slots = slots; stamps = new int[slots];
        }

        internal int Slots { get; }
        internal int ActiveCount => active.Count;

        internal static long Pack(int value, uint globalId) => unchecked((long)(((ulong)globalId << 32) | (uint)value));

        // Begin, Set for every current member, End: entries not set since Begin are cleared.
        internal void Begin()
        {
            if (generation == int.MaxValue) { Clear(); generation = 1; }
            generation++;
        }

        internal bool Set(int slot, uint globalId, int value)
        {
            if (slot <= 0 || slot >= Slots || globalId == 0 || value <= 0) return false;
            long packed = Pack(value, globalId);
            if (Volatile.Read(ref entries[slot]) != packed) Volatile.Write(ref entries[slot], packed);
            if (stamps[slot] == 0) active.Add(slot);
            stamps[slot] = generation;
            return true;
        }

        internal void Remove(int slot, uint globalId)
        {
            if (TryRead(slot, globalId, out _)) Volatile.Write(ref entries[slot], 0L);
        }

        internal void End()
        {
            int kept = 0;
            for (int i = 0; i < active.Count; i++)
            {
                int slot = active[i];
                if (stamps[slot] == generation) { active[kept++] = slot; continue; }
                Volatile.Write(ref entries[slot], 0L);
                stamps[slot] = 0;
            }
            active.RemoveRange(kept, active.Count - kept);
        }

        internal void Clear()
        {
            foreach (int slot in active) { Volatile.Write(ref entries[slot], 0L); stamps[slot] = 0; }
            active.Clear();
        }

        // The native stubs' decision: in-range slot, matching GlobalId, nonzero value.
        internal bool TryRead(int slot, uint globalId, out int value)
        {
            value = 0;
            if (slot < 0 || slot >= Slots) return false;
            long packed = Volatile.Read(ref entries[slot]);
            if ((uint)((ulong)packed >> 32) != globalId) return false;
            value = (int)(uint)packed;
            return value != 0;
        }
    }
}
