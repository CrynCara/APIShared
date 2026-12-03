using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace APIShared.Presentation
{
    // Unity equality can treat destroyed and uninitialized objects as equal.
    internal sealed class LordVariantReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        internal static readonly LordVariantReferenceComparer<T> Instance = new LordVariantReferenceComparer<T>();
        public bool Equals(T x, T y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    // Admission copies the reporter's map. Only exact source resource identities qualify at index time.
    internal sealed class LordVariantRepackedSprites<TSprite> where TSprite : class
    {
        // The current tables own their replacements. Provenance must not keep obsolete clones alive.
        private readonly ConditionalWeakTable<TSprite, TSprite> sources = new ConditionalWeakTable<TSprite, TSprite>();

        private LordVariantRepackedSprites() { }

        internal static bool TryCreate(LordVariantRepackedSprites<TSprite> previous,
            IReadOnlyDictionary<TSprite, TSprite> replacements, out LordVariantRepackedSprites<TSprite> result)
        {
            result = null;
            var origins = previous ?? new LordVariantRepackedSprites<TSprite>();
            var map = new Dictionary<TSprite, TSprite>(replacements.Count, LordVariantReferenceComparer<TSprite>.Instance);
            foreach (var pair in replacements)
            {
                if (ReferenceEquals(pair.Key, null) || ReferenceEquals(pair.Value, null) ||
                    ReferenceEquals(pair.Key, pair.Value) ||
                    (origins.sources.TryGetValue(pair.Value, out TSprite existing) && !ReferenceEquals(existing, pair.Key)) ||
                    (map.TryGetValue(pair.Value, out TSprite original) && !ReferenceEquals(original, pair.Key))) return false;
                map[pair.Value] = pair.Key;
            }
            foreach (var pair in map)
                if (!origins.sources.TryGetValue(pair.Key, out _)) origins.sources.Add(pair.Key, pair.Value);
            result = origins;
            return true;
        }

        internal TSprite FindOriginal(TSprite replacement, HashSet<TSprite> resources) =>
            sources.TryGetValue(replacement, out TSprite source) && resources.Contains(source) ? source : null;
    }

    // One published snapshot of the GM tables. A name can select a position, while only the
    // actual sprite object can authorize replacing the current drawing.
    internal sealed class LordVariantSpriteIndex<TSprite> where TSprite : class
    {
        private readonly Dictionary<TSprite, Entry>[] sprites;
        private readonly Dictionary<(int File, string Frame), int> frames =
            new Dictionary<(int File, string Frame), int>();
        private readonly IEqualityComparer<TSprite> identity;

        internal enum SlotEvidence { Unqualified, Canonical, Alias }

        private const int Unknown = -1, Conflicting = -2;

        private readonly struct Entry
        {
            internal Entry(int slot, int canonical, bool extenderOverride)
            {
                Slot = slot;
                Canonical = canonical;
                ExtenderOverride = extenderOverride;
            }

            internal int Slot { get; }
            internal int Canonical { get; }
            internal bool ExtenderOverride { get; }
        }

        internal LordVariantSpriteIndex(int fileCount, IEqualityComparer<TSprite> identity)
        {
            sprites = new Dictionary<TSprite, Entry>[fileCount];
            this.identity = identity;
        }

        internal void Add(int file, int slot, TSprite sprite, bool extenderOverride, string frame,
            SlotEvidence evidence = SlotEvidence.Unqualified)
        {
            var table = sprites[file];
            if (table == null)
                sprites[file] = table = new Dictionary<TSprite, Entry>(identity);
            int observed = evidence == SlotEvidence.Alias ? Conflicting : slot;
            int canonical = evidence == SlotEvidence.Canonical ? slot : Unknown;
            if (!table.TryGetValue(sprite, out Entry previous))
                table.Add(sprite, new Entry(observed, canonical, extenderOverride));
            else if (previous.ExtenderOverride != extenderOverride)
                table[sprite] = new Entry(Conflicting, Conflicting, previous.ExtenderOverride);
            else
                table[sprite] = new Entry(Merge(previous.Slot, observed), Merge(previous.Canonical, canonical), extenderOverride);

            // An alias is reported only after the caller proves that the exact object also occupies
            // the canonical slot. It blocks slot-free paint inference without poisoning that frame name.
            if (frame == null || evidence == SlotEvidence.Alias) return;
            var key = (file, frame);
            if (!frames.TryGetValue(key, out int knownSlot))
                frames.Add(key, slot);
            else if (knownSlot != slot)
                frames[key] = -1;
        }

        private static int Merge(int first, int second)
        {
            if (first == Unknown) return second;
            return second == Unknown || first == second ? first : Conflicting;
        }

        internal bool TryIdentify(TSprite sprite, int file, out int slot, out bool extenderOverride)
        {
            slot = -1;
            extenderOverride = false;
            if (sprite == null || (uint)file >= (uint)sprites.Length || sprites[file] == null ||
                !sprites[file].TryGetValue(sprite, out Entry entry) || entry.Slot < 0)
                return false;
            slot = entry.Slot;
            extenderOverride = entry.ExtenderOverride;
            return true;
        }

        // The caller must independently establish the requested GM slot and check the live table entry.
        internal bool TryIdentifyAtSlot(TSprite sprite, int file, int slot, out bool extenderOverride)
        {
            extenderOverride = false;
            if (sprite == null || slot < 0 || (uint)file >= (uint)sprites.Length || sprites[file] == null ||
                !sprites[file].TryGetValue(sprite, out Entry entry) ||
                (entry.Canonical != slot && entry.Slot != slot)) return false;
            extenderOverride = entry.ExtenderOverride;
            return true;
        }

        internal bool TryResolve(int file, string frame, out int slot)
        {
            if (frame != null && frames.TryGetValue((file, frame), out slot) && slot >= 0) return true;
            slot = -1;
            return false;
        }
    }

    // Shapes are compared only at an existing readiness refresh. A paint checks the two indexed
    // rows for its own file and, for an audited draw, the live object at the requested slot.
    internal sealed class LordVariantSpriteTables<TSprite> where TSprite : class
    {
        internal readonly TSprite[][] Main, Alternate;
        private readonly TSprite[][] mainRows, alternateRows;

        internal LordVariantSpriteTables(TSprite[][] main, TSprite[][] alternate)
        {
            Main = main;
            Alternate = alternate;
            mainRows = (TSprite[][])main.Clone();
            alternateRows = (TSprite[][])alternate.Clone();
        }

        internal bool IsCurrent(TSprite[][] main, TSprite[][] alternate) =>
            ReferenceEquals(Main, main) && ReferenceEquals(Alternate, alternate);

        internal bool Matches(TSprite[][] main, TSprite[][] alternate)
        {
            if (!IsCurrent(main, alternate)) return false;
            for (int file = 0; file < Math.Max(main.Length, alternate.Length); file++)
                if (!IsIndexedFile(file)) return false;
            return true;
        }

        internal bool IsIndexedFile(int file) =>
            ReferenceEquals(Row(Main, file), Row(mainRows, file)) &&
            ReferenceEquals(Row(Alternate, file), Row(alternateRows, file));

        internal LordVariantSpriteIndex<TSprite>.SlotEvidence Classify(int file, int slot, int canonical, TSprite sprite)
        {
            if (slot == canonical) return LordVariantSpriteIndex<TSprite>.SlotEvidence.Canonical;
            return Contains(file, canonical, sprite) ? LordVariantSpriteIndex<TSprite>.SlotEvidence.Alias :
                LordVariantSpriteIndex<TSprite>.SlotEvidence.Unqualified;
        }

        internal bool Contains(int file, int slot, TSprite sprite) =>
            Contains(Row(Main, file), slot, sprite) || Contains(Row(Alternate, file), slot, sprite);

        private static TSprite[] Row(TSprite[][] table, int file) => (uint)file < (uint)table.Length ? table[file] : null;

        private static bool Contains(TSprite[] row, int slot, TSprite sprite) =>
            row != null && (uint)slot < (uint)row.Length && ReferenceEquals(row[slot], sprite);
    }
}
