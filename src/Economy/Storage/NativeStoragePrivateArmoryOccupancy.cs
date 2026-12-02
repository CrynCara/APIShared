using System;

namespace APIShared.Economy
{
    /// <summary>Value copy of a private virtual stock claim for one exact Armory.</summary>
    /// <remarks>Archive preparation takes positive claims for all detached rack stock.
    /// For live replacement, supply the final total for each changed slot. A zero removes
    /// only the exact prior identity. Callers must keep the supplied values stable for the call.</remarks>
    public readonly struct NativeStorageArmoryClaim
    {
        /// <summary>Creates a claim; the preparation or replacement call validates its values.</summary>
        public NativeStorageArmoryClaim(int buildingId, uint globalId, int playerId, int quantity)
        { BuildingId = buildingId; GlobalId = globalId; PlayerId = playerId; Quantity = quantity; }

        /// <summary>One-based building slot.</summary>
        public int BuildingId { get; }
        /// <summary>Unsigned instance identity for this building slot.</summary>
        public uint GlobalId { get; }
        /// <summary>One-based player identity from 1 to 8.</summary>
        public int PlayerId { get; }
        /// <summary>Private virtual stock quantity for this Armory.</summary>
        public int Quantity { get; }
    }

    // A detached, read-only index of capacity claims. The caller's source lease and
    // world validation determine when it may be used; the index grants no authority.
    internal sealed class NativeStoragePrivateArmoryOccupancy
    {
        // Each immutable page covers 64 slots. A live replacement copies only the
        // page directory and changed pages; unrelated claims are shared by value.
        private const int PageShift = 6, PageSize = 1 << PageShift, PageMask = PageSize - 1;
        private const int PageCount = (NativeStorageState.BuildingSlots + PageMask) >> PageShift;
        internal const int MaximumLiveChanges = NativeStorageState.BuildingSlots - 1;
        private readonly NativeStorageState.BuildingIndex[][] pages;

        private NativeStoragePrivateArmoryOccupancy(NativeStorageState.BuildingIndex[][] pages) => this.pages = pages;

        private NativeStorageState.BuildingIndex GetSlot(int slot)
        {
            var page = pages[slot >> PageShift];
            return page == null ? default : page[slot & PageMask];
        }

        internal int GetQuantity(NativeStorageArmoryClaim claim)
        {
            var earlier = GetSlot(claim.BuildingId);
            return earlier.GlobalId == claim.GlobalId && earlier.Player == claim.PlayerId ? earlier.Quantity : 0;
        }

        private static bool HasValidIdentity(NativeStorageArmoryClaim claim) =>
            claim.BuildingId > 0 && claim.BuildingId < NativeStorageState.BuildingSlots && claim.GlobalId != 0 &&
            claim.PlayerId >= 1 && claim.PlayerId <= 8;

        private static NativeStorageState.BuildingIndex CreateEntry(NativeStorageArmoryClaim claim, int quantity) =>
            new NativeStorageState.BuildingIndex(claim.GlobalId, claim.PlayerId, StoragePool.Armory, quantity);

        // Take a value snapshot, not a reference to the input. Several claims for
        // one exact Armory sum, but a reused slot cannot bind two identities. An
        // empty input needs no index; readiness belongs to the publication owner.
        internal static bool TryBuild(ReadOnlySpan<NativeStorageArmoryClaim> claims,
            out NativeStoragePrivateArmoryOccupancy index, out string reason)
        {
            index = null; reason = string.Empty;
            if (claims.Length == 0) return true;
            if (claims.Length > NativeStorageState.MaximumRows)
            { reason = "The detached Armory capacity claim count exceeds its bound."; return false; }

            var next = new NativeStorageState.BuildingIndex[PageCount][];
            int limit = NativeStorageState.PoolCapacity(StoragePool.Armory);
            foreach (var claim in claims)
            {
                if (!HasValidIdentity(claim) || claim.Quantity <= 0)
                { reason = "The detached Armory capacity claim has an invalid identity or quantity."; return false; }

                int pageIndex = claim.BuildingId >> PageShift, offset = claim.BuildingId & PageMask;
                var page = next[pageIndex] ?? (next[pageIndex] = new NativeStorageState.BuildingIndex[PageSize]);
                var existing = page[offset];
                if (existing.Quantity != 0 && (existing.GlobalId != claim.GlobalId || existing.Player != claim.PlayerId))
                { reason = "The detached Armory capacity claims disagree about a building slot's identity."; return false; }
                if (claim.Quantity > limit - existing.Quantity)
                { reason = "The detached Armory capacity claims exceed the fixed pool limit."; return false; }

                page[offset] = CreateEntry(claim, existing.Quantity + claim.Quantity);
            }
            index = new NativeStoragePrivateArmoryOccupancy(next);
            return true;
        }

        // Every live change carries the final quantity for exactly one slot. A zero
        // clears only its existing identity, including a deleted/reused building.
        // Archive claims retain their separate aggregation semantics.
        internal static bool TryApplyLiveChanges(NativeStoragePrivateArmoryOccupancy previous, ReadOnlySpan<NativeStorageArmoryClaim> changes,
            out NativeStoragePrivateArmoryOccupancy index, out string reason)
        {
            index = null; reason = string.Empty;
            if (changes.Length == 0) { index = previous; return true; }
            if (changes.Length > MaximumLiveChanges)
            { reason = "The live Armory replacement exceeds the number of supported slots."; return false; }

            var original = previous?.pages;
            var next = original;
            Span<ulong> touched = stackalloc ulong[PageCount];
            touched.Clear();
            int limit = NativeStorageState.PoolCapacity(StoragePool.Armory);
            foreach (var claim in changes)
            {
                if (!HasValidIdentity(claim) || claim.Quantity < 0 || claim.Quantity > limit)
                { reason = "The live Armory change has an invalid identity or quantity."; return false; }
                int pageIndex = claim.BuildingId >> PageShift, offset = claim.BuildingId & PageMask;
                ulong bit = 1UL << offset;
                if ((touched[pageIndex] & bit) != 0)
                { reason = "The live Armory change contains a duplicate slot."; return false; }
                touched[pageIndex] |= bit;

                int earlier = previous?.GetQuantity(claim) ?? 0;
                if (claim.Quantity == 0 && earlier == 0)
                { reason = "The zero Armory claim does not match a selected rack."; return false; }
                if (claim.Quantity == earlier) continue;

                if (ReferenceEquals(next, original))
                    next = original == null ? new NativeStorageState.BuildingIndex[PageCount][]
                        : (NativeStorageState.BuildingIndex[][])original.Clone();
                var oldPage = original?[pageIndex];
                var page = next[pageIndex];
                if (ReferenceEquals(page, oldPage))
                {
                    page = oldPage == null ? new NativeStorageState.BuildingIndex[PageSize]
                        : (NativeStorageState.BuildingIndex[])oldPage.Clone();
                    next[pageIndex] = page;
                }
                page[offset] = claim.Quantity == 0 ? default : CreateEntry(claim, claim.Quantity);
            }
            index = ReferenceEquals(next, original) ? previous : new NativeStoragePrivateArmoryOccupancy(next);
            return true;
        }

        // Called only for a positive requested increase under the owned preparation boundary.
        // The null path keeps the exact ordinary shared-only calculation.
        internal static bool AllowsIncrease(NativeStorageProbe probe, int sharedOccupied,
            long increase, NativeStoragePrivateArmoryOccupancy privateOccupancy)
        {
            if (privateOccupancy == null)
                return (long)probe.NativeUsed + sharedOccupied + increase <= probe.Capacity;
            return TryQuote(probe, sharedOccupied, privateOccupancy, out var quote) && increase <= quote.Available;
        }

        // Shared occupancy must come from the checked current NativeStorage owner.
        // It includes valid dormant rows. Missing overlay data contributes nothing
        // here; an elected unpublished source must fail closed before this pure read.
        internal static bool TryQuote(NativeStorageProbe building, int sharedOccupied,
            NativeStoragePrivateArmoryOccupancy index, out NativeStorageCapacityQuote quote)
        {
            quote = default;
            if (!building.IsLive || sharedOccupied < 0 || sharedOccupied > building.Capacity) return false;

            int privateOccupied = 0;
            if (index != null && building.Kind == StoragePool.Armory)
            {
                var entry = index.GetSlot(building.Slot);
                if (entry.Matches(building)) privateOccupied = entry.Quantity;
            }

            quote = new NativeStorageCapacityQuote(building, sharedOccupied + privateOccupied);
            return true;
        }
    }

    // Both sources are independently bounded. A combined overfill still reports
    // all occupancy and zero available space. It never clips claims or credits stock.
    internal readonly struct NativeStorageCapacityQuote
    {
        private readonly NativeStorageProbe building;
        internal readonly int VirtualQuantity;

        internal NativeStorageCapacityQuote(NativeStorageProbe building, int virtualQuantity)
        { this.building = building; VirtualQuantity = virtualQuantity; }

        internal int Available => (int)Math.Max(0L, (long)building.Capacity - building.NativeUsed - VirtualQuantity);

        // Native admission already ran. Keep its exact result on refusal or when
        // no virtual stock applies, including values with no managed interpretation.
        internal int AdjustAdmission(int nativeResult, int amount) =>
            nativeResult == 0 || VirtualQuantity == 0 ||
            (long)building.NativeUsed + VirtualQuantity + amount <= building.Capacity ? nativeResult : 0;

        internal int AdjustFree(int nativeFree) =>
            VirtualQuantity == 0 ? nativeFree : (int)Math.Max(0L, (long)nativeFree - VirtualQuantity);
    }
}
