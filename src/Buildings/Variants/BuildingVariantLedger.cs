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
        private static bool IsName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumLength) return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) i++;
                else if (char.IsSurrogate(value[i])) return false;   // would not survive UTF-8
            }
            return true;
        }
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
        internal BuildingVariantPlanEntry(int player, int step, BuildingVariantKey key, int type, BuildingVariantPlanAnchor anchor = default)
        { Player = player; Step = step; Key = key; Type = type; Anchor = anchor; }
        internal readonly int Player, Step, Type;
        internal readonly BuildingVariantPlanAnchor Anchor;
        internal readonly BuildingVariantKey Key;
    }

    // All marks and resolved plan entries of one mission, one mark per building ID. A mark whose owner is not installed is
    // dormant: it has no registered variant, is not in the view, but still holds its building and is saved again. The game
    // is read only through readLive, so the same code runs in tests. Callers serialize access; consumer code runs only
    // in Admit, which the registry calls outside its lock.
    //
    // Saved entries name each variant key once and refer to it by index. The limits on entries and distinct keys keep every
    // state the ledger accepts within one save entry: see WorstCaseMarkBytes and WorstCasePlanBytes.
    internal sealed class BuildingVariantLedger
    {
        internal const int MaximumBuildingId = 0xFFFF, MaximumEntries = 0x2000, MaximumStep = 1000, MaximumKeys = 1024;
        // A key name of 128 UTF-16 units is at most 384 UTF-8 bytes (3 per unit; a surrogate pair is 4 for 2 units), plus a
        // two-byte length prefix.
        private const int MaximumNameBytes = 2 + 3 * BuildingVariantKey.MaximumLength;
        internal const int WorstCaseKeyTableBytes = 4 + MaximumKeys * 2 * MaximumNameBytes;
        internal const int MarkRowBytes = 4 + 4 + 4 + 4 + 2, PlanRowBytes = 1 + 2 + 4 + 1 + 2 + 2 + 2;
        internal const int WorstCaseMarkBytes = WorstCaseKeyTableBytes + 4 + MaximumEntries * MarkRowBytes;
        internal const int WorstCasePlanBytes = WorstCaseKeyTableBytes + 4 + MaximumEntries * PlanRowBytes;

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
        private readonly Dictionary<BuildingVariantKey, int> markKeys = new Dictionary<BuildingVariantKey, int>(), planKeys = new Dictionary<BuildingVariantKey, int>();
        private int planCount;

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
        internal int PlanCount => planCount;
        internal int MarkKeyCount => markKeys.Count;

        private static void Count(Dictionary<BuildingVariantKey, int> keys, BuildingVariantKey key, int change)
        {
            keys.TryGetValue(key, out int count);
            count += change;
            if (count == 0) keys.Remove(key);
            else keys[key] = count;
        }
        private void Put(int id, Entry entry) { marks[id] = entry; Count(markKeys, entry.Key, 1); }

        internal bool TryAddVariant(BuildingVariant variant)
        {
            if (variants.ContainsKey(variant.Identity)) return false;
            variants.Add(variant.Identity, variant);
            return true;
        }
        internal BuildingVariant Find(BuildingVariantKey key) => variants.TryGetValue(key, out BuildingVariant variant) ? variant : null;

        private static bool IsCurrent(Entry entry, BuildingVariantLive? live) =>
            live.HasValue && live.Value.GlobalId == entry.GlobalId && live.Value.Type == entry.Type;

        // Marks one building in three steps, so that no consumer code runs while the caller's lock is held: BeginMark and
        // CompleteMark under the lock, Admit between them without it. Any outcome other than Marked changes nothing, except
        // that the mark of an earlier building on this ID ends. This composition is for callers without a lock.
        internal BuildingVariantMarkResult TryMark(BuildingVariant variant, int id, uint globalId, BuildingVariantOrigin origin,
            out BuildingVariantMark? ended)
        {
            if (!BeginMark(variant, id, globalId, origin, out BuildingVariantMarkResult result, out BuildingVariantCandidate candidate, out ended)) return result;
            result = Admit(variant, candidate);
            if (result.Status != BuildingVariantMarkStatus.Marked) return result;
            result = CompleteMark(variant, candidate, out BuildingVariantMark? alsoEnded);
            ended = ended ?? alsoEnded;
            return result;
        }

        // True when the building may become the variant if the consumer agrees; otherwise result holds the outcome.
        internal bool BeginMark(BuildingVariant variant, int id, uint globalId, BuildingVariantOrigin origin,
            out BuildingVariantMarkResult result, out BuildingVariantCandidate candidate, out BuildingVariantMark? ended)
        {
            candidate = default;
            result = Check(variant, id, globalId, out BuildingVariantLive building, out ended);
            if (result.Status != BuildingVariantMarkStatus.Marked) return false;
            candidate = new BuildingVariantCandidate(id, globalId, variant.BuildingType, building.Owner, building.X, building.Y, origin);
            return true;
        }

        // The consumer's predicates. Called without any lock of the registry.
        internal static BuildingVariantMarkResult Admit(BuildingVariant variant, BuildingVariantCandidate candidate)
        {
            if (!variant.IsEnabled()) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Disabled);
            if (!variant.Accepts(candidate, out string reason)) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Refused, reason);
            return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Marked);
        }

        // Commits an admitted candidate after checking again that the same building still lives on the ID and that no
        // valid mark has appeared on it meanwhile.
        internal BuildingVariantMarkResult CompleteMark(BuildingVariant variant, BuildingVariantCandidate candidate, out BuildingVariantMark? ended)
        {
            BuildingVariantMarkResult result = Check(variant, candidate.BuildingId, candidate.GlobalId, out BuildingVariantLive building, out ended);
            if (result.Status != BuildingVariantMarkStatus.Marked) return result;
            if (marks.Count >= MaximumEntries)
                return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Refused, "Too many marked buildings.");
            if (markKeys.Count >= MaximumKeys && !markKeys.ContainsKey(variant.Identity))
                return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Refused, "Too many different variants are marked.");
            Put(candidate.BuildingId, new Entry { Key = variant.Identity, Type = building.Type, GlobalId = candidate.GlobalId });
            return result;
        }

        // Marked means: nothing in the ledger stands against a new mark of this living building.
        private BuildingVariantMarkResult Check(BuildingVariant variant, int id, uint globalId, out BuildingVariantLive building, out BuildingVariantMark? ended)
        {
            ended = null;
            building = default;
            BuildingVariantLive? live = id > 0 && id <= MaximumBuildingId && globalId != 0 ? readLive(id) : null;
            if (!live.HasValue || live.Value.GlobalId != globalId) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.NotFound);
            building = live.Value;
            if (building.Type != (int)variant.BuildingType) return new BuildingVariantMarkResult(BuildingVariantMarkStatus.WrongType);
            if (marks.TryGetValue(id, out Entry held))
            {
                if (IsCurrent(held, live))
                    return held.Key.Equals(variant.Identity)
                        ? new BuildingVariantMarkResult(BuildingVariantMarkStatus.AlreadyMarked)
                        : new BuildingVariantMarkResult(BuildingVariantMarkStatus.Conflict, held.Key.ToString());
                ended = Remove(id, held);
            }
            return new BuildingVariantMarkResult(BuildingVariantMarkStatus.Marked);
        }

        // The ended mark, or null for a dormant one: no consumer knows it.
        private BuildingVariantMark? Remove(int id, Entry entry)
        {
            marks.Remove(id);
            Count(markKeys, entry.Key, -1);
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

        internal void Clear() { marks.Clear(); markKeys.Clear(); ClearAllPlans(); }

        private void ClearAllPlans() { plans.Clear(); planKeys.Clear(); planCount = 0; }

        // ---- AI castle plans

        private static long PlanKey(int player, int step) => ((long)player << 32) | (uint)step;

        internal void ClearPlans(int player)
        {
            var keys = new List<long>();
            foreach (long key in plans.Keys) if ((int)(key >> 32) == player) keys.Add(key);
            foreach (long key in keys)
            {
                foreach (BuildingVariantPlanEntry entry in plans[key]) { Count(planKeys, entry.Key, -1); planCount--; }
                plans.Remove(key);
            }
        }

        // False when the entry would exceed what a save can hold; it is then not used.
        internal bool AddPlan(BuildingVariantPlanEntry entry)
        {
            if (entry.Player < 1 || entry.Player > 8 || entry.Step < 1 || entry.Step >= MaximumStep || !entry.Key.IsValid ||
                planCount >= MaximumEntries || planKeys.Count >= MaximumKeys && !planKeys.ContainsKey(entry.Key)) return false;
            long key = PlanKey(entry.Player, entry.Step);
            if (!plans.TryGetValue(key, out List<BuildingVariantPlanEntry> list)) plans.Add(key, list = new List<BuildingVariantPlanEntry>());
            list.Add(entry);
            Count(planKeys, entry.Key, 1);
            planCount++;
            return true;
        }

        // No allocation: asked for every native AIV build step.
        internal bool TryGetPlan(int player, int step, out List<BuildingVariantPlanEntry> entries) =>
            plans.TryGetValue(PlanKey(player, step), out entries);

        // ---- Record
        //
        // Each entry: the distinct keys in ordinal order (count, then owner and ID of each), then the rows (count, then each
        // row with the index of its key). Integers are little-endian, strings UTF-8 with a 7-bit length prefix.

        private static List<BuildingVariantKey> KeyTable(IEnumerable<BuildingVariantKey> used, out Dictionary<BuildingVariantKey, int> index)
        {
            var keys = new List<BuildingVariantKey>(new HashSet<BuildingVariantKey>(used));
            keys.Sort();
            index = new Dictionary<BuildingVariantKey, int>(keys.Count);
            for (int i = 0; i < keys.Count; i++) index.Add(keys[i], i);
            return keys;
        }

        private static void WriteKeys(BinaryWriter writer, List<BuildingVariantKey> keys)
        {
            writer.Write(keys.Count);
            foreach (BuildingVariantKey key in keys) { writer.Write(key.Owner); writer.Write(key.Id); }
        }

        private static List<BuildingVariantKey> ReadKeys(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > MaximumKeys) throw new InvalidDataException("Too many keys.");
            var keys = new List<BuildingVariantKey>(count);
            for (int i = 0; i < count; i++)
            {
                var key = new BuildingVariantKey(reader.ReadString(), reader.ReadString());
                if (!key.IsValid || i > 0 && keys[i - 1].CompareTo(key) >= 0) throw new InvalidDataException("Invalid key table.");
                keys.Add(key);
            }
            return keys;
        }

        private static BuildingVariantKey ReadKey(BinaryReader reader, List<BuildingVariantKey> keys)
        {
            int index = reader.ReadUInt16();
            if (index >= keys.Count) throw new InvalidDataException("Invalid key index.");
            return keys[index];
        }

        // Equal state gives equal bytes. A mark whose building is gone is left out, whether its owner is installed or not.
        internal byte[] EncodeMarks()
        {
            var current = new List<KeyValuePair<int, Entry>>();
            foreach (KeyValuePair<int, Entry> pair in marks) if (IsCurrent(pair.Value, readLive(pair.Key))) current.Add(pair);
            List<BuildingVariantKey> keys = KeyTable(current.ConvertAll(pair => pair.Value.Key), out Dictionary<BuildingVariantKey, int> index);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
            WriteKeys(writer, keys);
            writer.Write(current.Count);
            foreach (KeyValuePair<int, Entry> pair in current)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value.GlobalId);
                writer.Write(pair.Value.Type);
                writer.Write(pair.Value.Value);
                writer.Write((ushort)index[pair.Value.Key]);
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
                if (order == 0) order = a.Key.CompareTo(b.Key);
                return order != 0 ? order : a.Anchor.CompareTo(b.Anchor);
            });
            List<BuildingVariantKey> keys = KeyTable(all.ConvertAll(entry => entry.Key), out Dictionary<BuildingVariantKey, int> index);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
            WriteKeys(writer, keys);
            writer.Write(all.Count);
            foreach (BuildingVariantPlanEntry entry in all)
            {
                writer.Write((byte)entry.Player);
                writer.Write((ushort)entry.Step);
                writer.Write(entry.Type);
                writer.Write(entry.Anchor.IsAnywhere);
                writer.Write((short)entry.Anchor.OffsetX);
                writer.Write((short)entry.Anchor.OffsetY);
                writer.Write((ushort)index[entry.Key]);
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
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is ArgumentException || error is FormatException) { }
            record = null;
            return false;
        }

        private static bool DecodeMarks(byte[] data, Record record)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
            List<BuildingVariantKey> keys = ReadKeys(reader);
            int count = reader.ReadInt32(), previous = 0;
            if (count < 0 || count > MaximumEntries) return false;
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadInt32();
                uint globalId = reader.ReadUInt32();
                int type = reader.ReadInt32();
                uint value = reader.ReadUInt32();
                BuildingVariantKey key = ReadKey(reader, keys);
                if (id <= previous || id > MaximumBuildingId || globalId == 0) return false;
                previous = id;
                record.Marks.Add((id, globalId, type, value, key));
            }
            return stream.Position == stream.Length;
        }

        private static bool DecodePlans(byte[] data, Record record)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
            List<BuildingVariantKey> keys = ReadKeys(reader);
            int count = reader.ReadInt32();
            if (count < 0 || count > MaximumEntries) return false;
            for (int i = 0; i < count; i++)
            {
                int player = reader.ReadByte(), step = reader.ReadUInt16(), type = reader.ReadInt32();
                bool anywhere = reader.ReadBoolean();
                int x = reader.ReadInt16(), y = reader.ReadInt16();
                BuildingVariantKey key = ReadKey(reader, keys);
                if (player < 1 || player > 8 || step < 1 || step >= MaximumStep ||
                    !BuildingVariantPlanAnchor.TryCreate(anywhere, x, y, out BuildingVariantPlanAnchor anchor)) return false;
                record.Plans.Add(new BuildingVariantPlanEntry(player, step, key, type, anchor));
            }
            return stream.Position == stream.Length;
        }

        // Replaces the state. Keeps each mark whose building still has its identity and type and, for an installed variant,
        // the variant's type. Returns how many saved marks no longer fit.
        internal int Restore(Record record)
        {
            Clear();
            int dropped = AddMarks(record);
            foreach (BuildingVariantPlanEntry plan in record.Plans) AddPlan(plan);
            return dropped;
        }

        // A map's record joins the state of a mission that has just started: marks and plans made by its start stay, a
        // saved mark on an already marked building is dropped, and the map's plans are not used.
        internal int Merge(Record record) => AddMarks(record);

        private int AddMarks(Record record)
        {
            int dropped = 0;
            foreach (var saved in record.Marks)
            {
                var entry = new Entry { Key = saved.Key, Type = saved.Type, GlobalId = saved.GlobalId, Value = saved.Value };
                BuildingVariant variant = Find(saved.Key);
                if (!marks.ContainsKey(saved.Id) && IsCurrent(entry, readLive(saved.Id)) && (variant == null || (int)variant.BuildingType == saved.Type) &&
                    marks.Count < MaximumEntries && (markKeys.Count < MaximumKeys || markKeys.ContainsKey(saved.Key))) Put(saved.Id, entry);
                else dropped++;
            }
            return dropped;
        }
    }
}
