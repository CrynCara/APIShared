using System;
using System.Collections.Generic;

namespace APIShared.Presentation
{
    // One published snapshot of the GM tables. A name can select a position, while only the
    // actual sprite object can authorize replacing the current drawing.
    internal sealed class LordVariantSpriteIndex<TSprite> where TSprite : class
    {
        private readonly Dictionary<TSprite, Entry>[] sprites;
        private readonly Dictionary<(int File, string Frame), int> frames =
            new Dictionary<(int File, string Frame), int>();
        private readonly IEqualityComparer<TSprite> identity;

        internal enum SlotEvidence { Unqualified, Canonical, Alias }

        private readonly struct Entry
        {
            internal Entry(int slot, bool extenderOverride, int canonicalSlot)
            {
                Slot = slot;
                ExtenderOverride = extenderOverride;
                CanonicalSlot = canonicalSlot;
            }

            internal int Slot { get; }
            internal bool ExtenderOverride { get; }
            internal int CanonicalSlot { get; }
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
            bool canonical = evidence == SlotEvidence.Canonical;
            bool alias = evidence == SlotEvidence.Alias;
            if (!table.TryGetValue(sprite, out Entry previous))
                table.Add(sprite, new Entry(alias ? -1 : slot, extenderOverride, canonical ? slot : -1));
            else if (previous.Slot != slot || canonical)
                table[sprite] = new Entry(previous.Slot == slot ? slot : -1, extenderOverride,
                    canonical ? slot : previous.CanonicalSlot);

            if (frame == null || alias) return;
            var key = (file, frame);
            if (!frames.TryGetValue(key, out int knownSlot))
                frames.Add(key, slot);
            else if (knownSlot != slot)
                frames[key] = -1;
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

        // Only use when the caller can prove that its requested image is exactly the GM slot read by Vanilla.
        internal bool TryIdentifyAtSlot(TSprite sprite, int file, int slot, out bool extenderOverride)
        {
            extenderOverride = false;
            if (sprite == null || slot < 0 || (uint)file >= (uint)sprites.Length || sprites[file] == null ||
                !sprites[file].TryGetValue(sprite, out Entry entry) ||
                (entry.Slot != slot && entry.CanonicalSlot != slot))
                return false;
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
}
