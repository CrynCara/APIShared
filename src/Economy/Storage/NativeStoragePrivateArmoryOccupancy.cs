using System;

namespace APIShared.Economy
{
    // A detached, read-only index of capacity claims. The caller's source lease and
    // world validation determine when it may be used; the index grants no authority.
    internal sealed class NativeStoragePrivateArmoryOccupancy
    {
        internal readonly struct Claim
        {
            internal readonly int Slot, Player, Quantity;
            internal readonly uint GlobalId;

            internal Claim(int slot, uint globalId, int player, int quantity)
            { Slot = slot; GlobalId = globalId; Player = player; Quantity = quantity; }
        }

        private readonly NativeStorageState.BuildingIndex[] slots;
        private NativeStoragePrivateArmoryOccupancy(NativeStorageState.BuildingIndex[] slots) => this.slots = slots;

        // Take a value snapshot, not a reference to the input. Several claims for
        // one exact Armory sum, but a reused slot cannot bind two identities. An
        // empty input needs no index; readiness belongs to the publication owner.
        internal static bool TryBuild(ReadOnlySpan<Claim> claims,
            out NativeStoragePrivateArmoryOccupancy index, out string reason)
        {
            index = null; reason = string.Empty;
            if (claims.Length == 0) return true;
            if (claims.Length > NativeStorageState.MaximumRows)
            { reason = "The detached Armory capacity claim count exceeds its bound."; return false; }

            var next = new NativeStorageState.BuildingIndex[NativeStorageState.BuildingSlots];
            int limit = NativeStorageState.PoolCapacity(StoragePool.Armory);
            foreach (var claim in claims)
            {
                if (claim.Slot <= 0 || claim.Slot >= next.Length || claim.GlobalId == 0 ||
                    claim.Player < 1 || claim.Player > 8 || claim.Quantity <= 0)
                { reason = "The detached Armory capacity claim has an invalid identity or quantity."; return false; }

                var existing = next[claim.Slot];
                if (existing.Quantity != 0 && (existing.GlobalId != claim.GlobalId || existing.Player != claim.Player))
                { reason = "The detached Armory capacity claims disagree about a building slot's identity."; return false; }
                if (claim.Quantity > limit - existing.Quantity)
                { reason = "The detached Armory capacity claims exceed the fixed pool limit."; return false; }

                next[claim.Slot] = new NativeStorageState.BuildingIndex(claim.GlobalId,
                    claim.Player, StoragePool.Armory, existing.Quantity + claim.Quantity);
            }
            index = new NativeStoragePrivateArmoryOccupancy(next);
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
                var entry = index.slots[building.Slot];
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
