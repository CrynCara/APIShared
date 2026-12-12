using System;
using System.Collections.Generic;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Buildings.Variants
{
    // One imported castle plan as the game stores it, an array of 16-bit values (reader: 0x55320 of the audited build):
    // pause delay, pause count, the pauses, step count, then per step the mapper, or the negated mapper followed by a cell
    // count, and that many cells. A step's one-based position in this list is its AIV frame index.
    internal sealed unsafe class BuildingVariantPlanData
    {
        internal const int MaximumPauses = 50, MaximumCells = 10000;
        private readonly short* data;
        private readonly int[] offsets;
        private readonly int length;
        private string fingerprint;

        private BuildingVariantPlanData(short* data, int[] offsets, int length) { this.data = data; this.offsets = offsets; this.length = length; }
        internal int StepCount => offsets.Length;

        // SHA-256 of the plan's values as the game imported them, little-endian, from the pause delay to the last cell:
        // equal on every peer and in every session for the same castle file. Read before any assignment is applied.
        internal string Fingerprint
        {
            get
            {
                if (fingerprint != null) return fingerprint;
                var bytes = new byte[length * sizeof(short)];
                for (int i = 0; i < length; i++) { bytes[2 * i] = (byte)data[i]; bytes[2 * i + 1] = (byte)(data[i] >> 8); }
                using (var sha = System.Security.Cryptography.SHA256.Create()) fingerprint = Hex(sha.ComputeHash(bytes));
                return fingerprint;
            }
        }

        internal string CachedFingerprint => fingerprint ?? "";

        private static string Hex(byte[] hash)
        {
            var text = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte value in hash) text.Append(value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return text.ToString();
        }

        internal static bool TryRead(short* data, out BuildingVariantPlanData plan)
        {
            plan = null;
            if (data == null || data[1] < 0 || data[1] > MaximumPauses) return false;
            int at = 2 + data[1];
            int count = data[at++];
            if (count <= 0 || count >= BuildingVariantLedger.MaximumStep) return false;
            var offsets = new int[count];
            for (int step = 0; step < count; step++)
            {
                offsets[step] = at;
                int cells = 1;
                if (data[at++] < 0) cells = data[at++];
                if (cells > MaximumCells) return false;
                if (cells > 0) at += cells;
            }
            plan = new BuildingVariantPlanData(data, offsets, at);
            return true;
        }

        internal int GetMapper(int step) => step >= 1 && step <= offsets.Length ? Math.Abs((int)data[offsets[step - 1]]) : 0;

        internal void SetMapper(int step, int mapper)
        {
            short* value = data + offsets[step - 1];
            *value = checked((short)(*value < 0 ? -mapper : mapper));
        }
    }

    // The assignments made for one plan, checked against each other.
    internal sealed class BuildingVariantPlanAssignments
    {
        internal readonly struct Item
        {
            internal Item(int step, BuildingVariant variant, int mapper, BuildingVariantPlanAnchor anchor)
            { Step = step; Variant = variant; Mapper = mapper; Anchor = anchor; }
            internal readonly int Step, Mapper;
            internal readonly BuildingVariantPlanAnchor Anchor;
            internal readonly BuildingVariant Variant;
        }
        internal readonly List<Item> Items = new List<Item>();

        // Drops what a failed planner added.
        internal void Truncate(int count) { if (count < Items.Count) Items.RemoveRange(count, Items.Count - count); }

        internal bool TryAdd(BuildingVariantPlanData data, int step, BuildingVariant variant, int mapper, BuildingVariantPlanAnchor anchor, out string reason)
        {
            if (variant == null || step < 1 || step > data.StepCount || mapper <= 0 || mapper > short.MaxValue)
            { reason = "A registered variant, an existing step and a native mapper are required."; return false; }
            if (GameAIVManagerAPI.UsesOrderedMapTileBuffer((eMappers)mapper) ||
                GameAIVManagerAPI.UsesOrderedMapTileBuffer((eMappers)data.GetMapper(step)))
            { reason = "Wall, moat and pitch steps place no building."; return false; }
            foreach (Item item in Items)
            {
                if (item.Step != step) continue;
                if (item.Mapper != mapper)
                { reason = "Step " + step + " is already assigned with native mapper " + item.Mapper + " to " + item.Variant + "."; return false; }
                if (item.Variant.BuildingType != variant.BuildingType) continue;
                if (ReferenceEquals(item.Variant, variant) && item.Anchor.Equals(anchor)) { reason = ""; return true; }
                if (!item.Anchor.IsAnywhere && !anchor.IsAnywhere && !item.Anchor.Equals(anchor)) continue;
                reason = "Step " + step + " already assigns " + item.Variant + " (" + item.Anchor + ") to this building type.";
                if (!ReferenceEquals(item.Variant, variant))
                    Internal.ConflictReport.Record("Building variants", "AI castle plan step", item.Variant.ToString(),
                        variant.ToString(), "the first assignment is kept");
                return false;
            }
            Items.Add(new Item(step, variant, mapper, anchor));
            reason = "";
            return true;
        }
    }

    // Offers every imported plan to the planners and, for the duration of the native mission start, lets the game read the
    // native mapper of each assigned step. The native plan loader (0x53D00) then holds ordinary buildings only, so cost,
    // size, placement, the "already built" check and rebuilding stay Vanilla. Afterwards the plan data is put back.
    internal sealed unsafe class BuildingVariantPlanTranslation
    {
        internal const int Banks = 8, PlansPerBank = 1000;
        private readonly struct Written
        {
            internal Written(int slot, ulong address, BuildingVariantPlanData data, int step, int original, int mapper)
            { Slot = slot; Address = address; Data = data; Step = step; Original = original; Mapper = mapper; }
            internal readonly int Slot, Step, Original, Mapper;
            internal readonly ulong Address;
            internal readonly BuildingVariantPlanData Data;
        }
        private readonly List<Written> written = new List<Written>();
        private readonly Dictionary<int, BuildingVariantPlanAssignments> assigned = new Dictionary<int, BuildingVariantPlanAssignments>();

        internal bool IsOpen { get; private set; }
        internal int AssignmentCount { get; private set; }

        internal void Open(Span<ulong> pointers, IReadOnlyList<BuildingVariantPlanner> planners, Action<string, Exception> report)
        {
            IsOpen = true;
            for (int bank = 0; bank < Banks; bank++)
                for (int layout = 0; layout < PlansPerBank; layout++)
                {
                    int slot = bank * PlansPerBank + layout;
                    if (slot >= pointers.Length || pointers[slot] == 0) break;   // a dense prefix per bank
                    if (!BuildingVariantPlanData.TryRead((short*)pointers[slot], out BuildingVariantPlanData data)) continue;
                    var result = new BuildingVariantPlanAssignments();
                    foreach (BuildingVariantPlanner planner in planners)
                    {
                        var plan = new BuildingVariantPlan(bank + 1, layout, data, result);
                        int kept = result.Items.Count;
                        try { planner(plan); }
                        catch (Exception error)
                        {
                            result.Truncate(kept);   // a planner that throws leaves no assignment behind
                            report("castle planner failed", error);
                        }
                        finally { plan.Close(); }
                    }
                    if (result.Items.Count == 0) continue;
                    assigned.Add(slot, result);
                    AssignmentCount += result.Items.Count;
                    foreach (var item in result.Items)
                    {
                        int original = data.GetMapper(item.Step);
                        if (original == item.Mapper) continue;   // native already, or translated for an earlier assignment
                        data.SetMapper(item.Step, item.Mapper);
                        written.Add(new Written(slot, pointers[slot], data, item.Step, original, item.Mapper));
                    }
                }
        }

        internal bool TryGet(int player, int layout, out BuildingVariantPlanAssignments result)
        {
            result = null;
            return player >= 1 && player <= Banks && layout >= 0 && layout < PlansPerBank &&
                assigned.TryGetValue((player - 1) * PlansPerBank + layout, out result);
        }

        // Puts back only data which the game still holds and which still carries our value.
        internal void Close(Span<ulong> pointers)
        {
            foreach (Written item in written)
                if (item.Slot < pointers.Length && pointers[item.Slot] == item.Address && item.Data.GetMapper(item.Step) == item.Mapper)
                    item.Data.SetMapper(item.Step, item.Original);
            written.Clear();
            assigned.Clear();
            IsOpen = false;
            AssignmentCount = 0;
        }
    }

    // Connects an intention with the native build that carried it out.
    internal static class BuildingVariantPlanMatch
    {
        internal readonly struct Built
        {
            internal Built(int id, BuildingVariantLive building) { Id = id; Building = building; }
            internal readonly int Id;
            internal readonly BuildingVariantLive Building;
        }

        // A click names the tile under the mouse, the native build the first tile of the building around it.
        internal static bool Covers(int x, int y, int size, int tileX, int tileY)
        {
            int width = Math.Max(1, size);
            return tileX >= x && tileX < x + width && tileY >= y && tileY < y + width;
        }

        // Index into built, or -1 when no building fits or more than one does.
        internal static int Find(BuildingVariantPlanEntry entry, int stepX, int stepY, IReadOnlyList<Built> built)
        {
            int found = -1;
            for (int i = 0; i < built.Count; i++)
            {
                BuildingVariantLive building = built[i].Building;
                if (building.Type != entry.Type || building.Owner != entry.Player ||
                    !entry.Anchor.Selects(stepX, stepY, building.X, building.Y)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }
    }
}
