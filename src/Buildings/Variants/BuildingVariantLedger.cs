using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace APIShared.Buildings.Variants
{
    // Owner GUID plus owner-local ID: the only identity that is saved and sent.
    internal readonly struct BuildingVariantKey : IEquatable<BuildingVariantKey>, IComparable<BuildingVariantKey>
    {
        internal const int MaximumLength = 128;
        internal BuildingVariantKey(string owner, string id) { Owner = owner; Id = id; }
        internal string Owner { get; }
        internal string Id { get; }
        internal bool IsValid => IsName(Owner) && IsName(Id);
        private static bool IsName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumLength;
        public bool Equals(BuildingVariantKey other) => string.Equals(Owner, other.Owner, StringComparison.Ordinal) &&
            string.Equals(Id, other.Id, StringComparison.Ordinal);
        public override bool Equals(object value) => value is BuildingVariantKey other && Equals(other);
        public override int GetHashCode() => unchecked((StringComparer.Ordinal.GetHashCode(Owner ?? "") * 397) ^
            StringComparer.Ordinal.GetHashCode(Id ?? ""));
        public int CompareTo(BuildingVariantKey other)
        {
            int order = string.CompareOrdinal(Owner, other.Owner);
            return order != 0 ? order : string.CompareOrdinal(Id, other.Id);
        }
        public override string ToString() => Owner + "/" + Id;
    }

    // A living building as the game holds it now.
    internal readonly struct BuildingVariantLive
    {
        internal BuildingVariantLive(uint globalId, int type, int owner, int x = 0, int y = 0)
        { GlobalId = globalId; Type = type; Owner = owner; X = x; Y = y; }
        internal readonly uint GlobalId;
        internal readonly int Type, Owner, X, Y;
    }

    // A step of an AI player's castle plan which is intended to create a variant.
    internal readonly struct BuildingVariantPlanEntry
    {
        internal BuildingVariantPlanEntry(int player, int step, BuildingVariantKey key, int type, bool anywhere = false)
        { Player = player; Step = step; Key = key; Type = type; Anywhere = anywhere; }
        internal readonly int Player, Step, Type;
        internal readonly bool Anywhere;   // not necessarily on the step's own tile
        internal readonly BuildingVariantKey Key;
    }

    // All marks and resolved plan entries of one mission, one mark per building ID. A mark whose owner is not installed is
    // dormant: it has no registered variant, is not in the view, but still holds its building and is saved again. The game
    // is read only through readLive, so the same code runs in tests. Callers serialize access; consumer code runs only
    // from a checked TryMark.
    internal sealed class BuildingVariantLedger
    {
        internal const int MaximumBuildingId = 0xFFFF, MaximumEntries = 0x2000, MaximumStep = 1000;

        private sealed class Entry
        {
            internal BuildingVariantKey Key;
            internal int Type;
            internal uint GlobalId, Value;
        }

        // A completely decoded record, prepared before it replaces the state.
        internal sealed class Record
        {
            internal readonly List<(int Id, uint GlobalId, int Type, uint Value, BuildingVariantKey Key)> Marks =
                new List<(int, uint, int, uint, BuildingVariantKey)>();
            internal readonly List<BuildingVariantPlanEntry> Plans = new List<BuildingVariantPlanEntry>();
        }

        private readonly Func<int, BuildingVariantLive?> readLive;
        private readonly Dictionary<BuildingVariantKey, BuildingVariant> variants = new Dictionary<BuildingVariantKey, BuildingVariant>();
        private readonly SortedDictionary<int, Entry> marks = new SortedDictionary<int, Entry>();
        private readonly Dictionary<long, List<BuildingVariantPlanEntry>> plans = new Dictionary<long, List<BuildingVariantPlanEntry>>();

        internal BuildingVariantLedger(Func<int, BuildingVariantLive?> readLive)
        { this.readLive = readLive ?? throw new ArgumentNullException(nameof(readLive)); }

        // An empty ledger with the same registered variants; a multiplayer repair prepares it aside and then swaps it in.
        internal BuildingVariantLedger CreateSuccessor()
        {
            var next = new BuildingVariantLedger(readLive);
            foreach (BuildingVariant variant in variants.Values) next.variants.Add(variant.Identity, variant);
            return next;
        }
        internal BuildingVariantView PreparedView { get; set; }

        internal int MarkCount => marks.Count;
        internal int PlanStepCount => plans.Count;

        internal bool TryAddVariant(BuildingVariant variant)
        {
            if (variants.ContainsKey(variant.Identity)) return false;
            variants.Add(variant.Identity, variant);
            return true;
        }
        internal BuildingVariant Find(BuildingVariantKey key) => variants.TryGetValue(key, out BuildingVariant variant) ? variant : null;

        private static bool IsCurrent(Entry entry, BuildingVariantLive? live) =>
            live.HasValue && live.Value.GlobalId == entry.GlobalId && live.Value.Type == entry.Type;

        // Marks one building. Any other outcome changes nothing, except that the mark of an earlier building on this ID ends.
        internal BuildingVariantMarkResult TryMark(BuildingVariant variant, int id, uint globalId, BuildingVariantOrigin origin,
            out BuildingVariantMark? ended)
        {
            ended = null;
            BuildingVariantLive? live = id > 0 && id <= MaximumBuildingId && globalId != 0 ? readLive(id) : null;
            if (!live.HasValue || live.Value.GlobalId != globalId) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.NotFound);
            BuildingVariantLive building = live.Value;
            if (building.Type != (int)variant.BuildingType) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.WrongType);
            if (marks.TryGetValue(id, out Entry held))
            {
                if (IsCurrent(held, live))
                    return held.Key.Equals(variant.Identity)
                        ? new BuildingVariantMarkResult(BuildingVariantMarkStatus.AlreadyMarked)
                        : new BuildingVariantMarkResult(BuildingVariantMarkStatus.Conflict, held.Key.ToString());
                ended = Remove(id, held);
            }
            if (!variant.IsEnabled()) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Disabled);
            var candidate = new BuildingVariantCandidate(id, globalId, variant.BuildingType, building.Owner, building.X, building.Y, origin);
            if (!variant.Accepts(candidate, out string reason)) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Refused, reason);
            if (marks.Count >= MaximumEntries)
                return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Refused, "Too many marked buildings.");
            marks[id] = new Entry { Key = variant.Identity, Type = building.Type, GlobalId = globalId };
            return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Marked);
        }

        // The ended mark, or null for a dormant one: no consumer knows it.
        private BuildingVariantMark? Remove(int id, Entry entry)
        {
            marks.Remove(id);
            BuildingVariant variant = Find(entry.Key);
            return variant == null ? (BuildingVariantMark?)null : new BuildingVariantMark(variant, id, entry.GlobalId, entry.Value);
        }

        // Another building lives on this ID now.
        internal bool EndIfReplaced(int id, uint currentGlobalId, out BuildingVariantMark? ended)
        {
            ended = null;
            if (!marks.TryGetValue(id, out Entry entry) || entry.GlobalId == currentGlobalId) return false;
            ended = Remove(id, entry);
            return true;
        }

        internal bool EndRemoved(int id, uint globalId, out BuildingVariantMark? ended)
        {
            ended = null;
            if (!marks.TryGetValue(id, out Entry entry) || entry.GlobalId != globalId) return false;
            ended = Remove(id, entry);
            return true;
        }

        internal bool TryUnmark(BuildingVariant variant, int id, uint globalId, out BuildingVariantMark? ended)
        {
            ended = null;
            if (!marks.TryGetValue(id, out Entry entry) || entry.GlobalId != globalId || !entry.Key.Equals(variant.Identity)) return false;
            ended = Remove(id, entry);
            return true;
        }

        internal bool TrySetValue(BuildingVariant variant, int id, uint globalId, uint value, out bool changed)
        {
            changed = false;
            if (!marks.TryGetValue(id, out Entry entry) || entry.GlobalId != globalId || !entry.Key.Equals(variant.Identity)) return false;
            changed = entry.Value != value;
            entry.Value = value;
            return true;
        }

        internal BuildingVariantView CreateView()
        {
            var list = new List<BuildingVariantMark>(marks.Count);
            foreach (KeyValuePair<int, Entry> pair in marks)
            {
                BuildingVariant variant = Find(pair.Value.Key);
                if (variant != null) list.Add(new BuildingVariantMark(variant, pair.Key, pair.Value.GlobalId, pair.Value.Value));
            }
            return list.Count == 0 ? BuildingVariantView.Empty : new BuildingVariantView(list);
        }

        internal void Clear() { marks.Clear(); plans.Clear(); }

        // ---- AI castle plans

        private static long PlanKey(int player, int step) => ((long)player << 32) | (uint)step;

        internal void ClearPlans(int player)
        {
            var keys = new List<long>();
            foreach (long key in plans.Keys) if ((int)(key >> 32) == player) keys.Add(key);
            foreach (long key in keys) plans.Remove(key);
        }

        internal void AddPlan(BuildingVariantPlanEntry entry)
        {
            long key = PlanKey(entry.Player, entry.Step);
            if (!plans.TryGetValue(key, out List<BuildingVariantPlanEntry> list)) plans.Add(key, list = new List<BuildingVariantPlanEntry>());
            list.Add(entry);
        }

        // No allocation: asked for every native AIV build step.
        internal bool TryGetPlan(int player, int step, out List<BuildingVariantPlanEntry> entries) =>
            plans.TryGetValue(PlanKey(player, step), out entries);

        // ---- Record

        // Equal state gives equal bytes. A mark whose building is gone is left out, whether its owner is installed or not.
        internal byte[] EncodeMarks()
        {
            var current = new List<KeyValuePair<int, Entry>>();
            foreach (KeyValuePair<int, Entry> pair in marks) if (IsCurrent(pair.Value, readLive(pair.Key))) current.Add(pair);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false));
            writer.Write(current.Count);
            foreach (KeyValuePair<int, Entry> pair in current)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value.GlobalId);
                writer.Write(pair.Value.Type);
                writer.Write(pair.Value.Value);
                writer.Write(pair.Value.Key.Owner);
                writer.Write(pair.Value.Key.Id);
            }
            writer.Flush();
            return stream.ToArray();
        }

        internal byte[] EncodePlans()
        {
            var all = new List<BuildingVariantPlanEntry>();
            foreach (List<BuildingVariantPlanEntry> list in plans.Values) all.AddRange(list);
            all.Sort((a, b) =>
            {
                int order = a.Player.CompareTo(b.Player);
                if (order == 0) order = a.Step.CompareTo(b.Step);
                return order != 0 ? order : a.Key.CompareTo(b.Key);
            });
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false));
            writer.Write(all.Count);
            foreach (BuildingVariantPlanEntry entry in all)
            {
                writer.Write(entry.Player);
                writer.Write(entry.Step);
                writer.Write(entry.Type);
                writer.Write(entry.Anywhere);
                writer.Write(entry.Key.Owner);
                writer.Write(entry.Key.Id);
            }
            writer.Flush();
            return stream.ToArray();
        }

        // False for damaged data; nothing of it may be used then. A missing entry is an empty one.
        internal static bool TryDecode(byte[] markData, byte[] planData, out Record record)
        {
            record = new Record();
            try
            {
                if ((markData == null || DecodeMarks(markData, record)) && (planData == null || DecodePlans(planData, record))) return true;
            }
            catch (Exception error) when (error is IOException || error is ArgumentException || error is FormatException) { }
            record = null;
            return false;
        }

        private static bool DecodeMarks(byte[] data, Record record)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
            int count = reader.ReadInt32(), previous = 0;
            if (count < 0 || count > MaximumEntries) return false;
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadInt32();
                uint globalId = reader.ReadUInt32();
                int type = reader.ReadInt32();
                uint value = reader.ReadUInt32();
                var key = new BuildingVariantKey(reader.ReadString(), reader.ReadString());
                if (id <= previous || id > MaximumBuildingId || globalId == 0 || !key.IsValid) return false;
                previous = id;
                record.Marks.Add((id, globalId, type, value, key));
            }
            return stream.Position == stream.Length;
        }

        private static bool DecodePlans(byte[] data, Record record)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
            int count = reader.ReadInt32();
            if (count < 0 || count > MaximumEntries) return false;
            for (int i = 0; i < count; i++)
            {
                int player = reader.ReadInt32(), step = reader.ReadInt32(), type = reader.ReadInt32();
                bool anywhere = reader.ReadBoolean();
                var key = new BuildingVariantKey(reader.ReadString(), reader.ReadString());
                if (player < 1 || player > 8 || step < 1 || step >= MaximumStep || !key.IsValid) return false;
                record.Plans.Add(new BuildingVariantPlanEntry(player, step, key, type, anywhere));
            }
            return stream.Position == stream.Length;
        }

        // Replaces the state. Keeps each mark whose building still has its identity and type and, for an installed variant,
        // the variant's type. Returns how many saved marks no longer fit.
        internal int Restore(Record record)
        {
            Clear();
            int dropped = 0;
            foreach (var saved in record.Marks)
            {
                var entry = new Entry { Key = saved.Key, Type = saved.Type, GlobalId = saved.GlobalId, Value = saved.Value };
                BuildingVariant variant = Find(saved.Key);
                if (IsCurrent(entry, readLive(saved.Id)) && (variant == null || (int)variant.BuildingType == saved.Type)) marks[saved.Id] = entry;
                else dropped++;
            }
            foreach (BuildingVariantPlanEntry plan in record.Plans) AddPlan(plan);
            return dropped;
        }
    }
}
