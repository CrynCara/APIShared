using System;

namespace APIShared.Economy
{
    // Pure values for whole-sector stockpile claims. A goods-yard sector (building type 10) is
    // one 2x2 GameBuilding record. A claimed sector keeps all 25 native counters at zero and
    // carries a native data marker; its custom quantity lives only in the private ledger and in
    // NativeStorageState's claim table. No native pointer, game enum or callback appears here.
    internal enum StockpileSectorState
    {
        // Not a live, owned goods-yard record (dead, other type, invalid slot/owner/identity).
        Unavailable = 0,
        // All counters, the aggregate and the reservation are zero: native code may fill it.
        NativeEmpty = 1,
        // Native goods are stored (first nonzero counter 1..24).
        NativeGoods = 2,
        // Exact marker signature: counters 0, AGG 1, MAX 1, TYPE 0, RES 1.
        Marked = 3,
        // The marker without its reservation (DLL_StartMapAction(0) clears RES); still refused
        // by every native admission path, but the native tile shows pile frames 1..4.
        MarkedWithoutReservation = 4,
        // Any other combination, including counter 0 (the "none" good) or another mod's data.
        Foreign = 5,
    }

    // One momentary read of a goods-yard record. Counters are summarized so the native reader
    // can fill this without allocation: CounterTotal is the sum of all 25 counters, FirstGood is
    // the first nonzero counter index (0..24) or -1, FirstGoodQuantity that counter's value.
    internal readonly struct StockpileProbe
    {
        internal const int GoodsYardType = 0xA, AliveValue = 2;
        internal readonly bool Alive;
        internal readonly int BuildingType, Slot, PlayerId, GroupId, TileX, TileY;
        internal readonly uint GlobalId;
        internal readonly long CounterTotal, Aggregate, MaxStack;
        internal readonly int FirstGood, FirstGoodQuantity, GoodType, Reserved;

        internal StockpileProbe(bool alive, int buildingType, int slot, uint globalId, int playerId, int groupId,
            int tileX, int tileY, long counterTotal, int firstGood, int firstGoodQuantity,
            long aggregate, long maxStack, int goodType, int reserved)
        {
            Alive = alive; BuildingType = buildingType; Slot = slot; GlobalId = globalId; PlayerId = playerId;
            GroupId = groupId; TileX = tileX; TileY = tileY; CounterTotal = counterTotal; FirstGood = firstGood;
            FirstGoodQuantity = firstGoodQuantity; Aggregate = aggregate; MaxStack = maxStack; GoodType = goodType;
            Reserved = reserved;
        }

        // Cold factory for tests and diagnostics; the native reader computes the same summary in place.
        internal static StockpileProbe FromCounters(int slot, uint globalId, int playerId, int[] counters,
            long aggregate, long maxStack, int goodType, int reserved, int groupId = 0, int tileX = 0, int tileY = 0,
            bool alive = true, int buildingType = GoodsYardType)
        {
            if (counters == null || counters.Length != 25) throw new ArgumentException("25 native counters are required.", nameof(counters));
            long total = 0; int first = -1, firstQuantity = 0;
            for (int good = 0; good < counters.Length; good++)
            {
                total += counters[good];
                if (first < 0 && counters[good] != 0) { first = good; firstQuantity = counters[good]; }
            }
            return new StockpileProbe(alive, buildingType, slot, globalId, playerId, groupId, tileX, tileY,
                total, first, firstQuantity, aggregate, maxStack, goodType, reserved);
        }

        internal bool IsLive => Alive && BuildingType == GoodsYardType && Slot > 0 && Slot < NativeStorageState.BuildingSlots &&
            GlobalId != 0 && PlayerId >= 1 && PlayerId <= 8;

        // Same live record: slot, GlobalId and owner. A changed owner with the same GlobalId is a
        // capture (or a foreign write), not the claimed identity.
        internal bool SameIdentity(int slot, uint globalId, int playerId) =>
            IsLive && Slot == slot && GlobalId == globalId && PlayerId == playerId;

        internal StockpileSectorState State
        {
            get
            {
                if (!IsLive) return StockpileSectorState.Unavailable;
                if (CounterTotal != 0)
                    return FirstGood >= 1 && FirstGood <= 24 && FirstGoodQuantity > 0 && CounterTotal > 0
                        ? StockpileSectorState.NativeGoods : StockpileSectorState.Foreign;
                if (Aggregate == 0 && Reserved == 0) return StockpileSectorState.NativeEmpty;
                if (Aggregate == StockpileMarker.Aggregate && MaxStack == StockpileMarker.MaxStack && GoodType == StockpileMarker.GoodType)
                {
                    if (Reserved == StockpileMarker.Reserved) return StockpileSectorState.Marked;
                    if (Reserved == 0) return StockpileSectorState.MarkedWithoutReservation;
                }
                return StockpileSectorState.Foreign;
            }
        }

        internal bool HasMarker
        {
            get { StockpileSectorState state = State; return state == StockpileSectorState.Marked || state == StockpileSectorState.MarkedWithoutReservation; }
        }

        internal int NativeGood => State == StockpileSectorState.NativeGoods ? FirstGood : 0;
        internal long NativeQuantity => State == StockpileSectorState.NativeGoods ? CounterTotal : 0;
    }

    // The data marker (R2 6.1). AGG 1 with all counters 0 makes every native admission and space
    // query treat the sector as occupied without room for any good; MAX 1 keeps the native frame
    // valid if RES is cleared; TYPE 0 never matches a native good; RES 1 makes AGG-RES zero, so
    // the native tile shows the empty pad. Real native piles always have AGG == sum of counters.
    internal static class StockpileMarker
    {
        internal const int Aggregate = 1, MaxStack = 1, GoodType = 0, Reserved = 1;
        internal const int MinimumStackSize = 1, MaximumStackSize = 1000;
    }

    internal enum StockpileMarkerOperation : byte
    {
        // No native write (quantity change inside an existing claim).
        None = 0,
        // Write AGG=1, MAX=1, TYPE=0, RES=1 on a NativeEmpty (or erased, counter-free) sector.
        Apply = 1,
        // Write AGG=0, MAX=0, RES=0 (TYPE untouched) only while the marker signature still matches.
        Release = 2,
        // Rewrite only RES=1 on a marker whose reservation was cleared.
        Reservation = 3,
    }

    // A native write planned by a pure preparation. The native writer revalidates identity
    // (slot, GlobalId, owner) and the expected signature before it stores anything.
    internal readonly struct StockpileMarkerWrite
    {
        internal readonly int Slot, PlayerId;
        internal readonly uint GlobalId;
        internal readonly StockpileMarkerOperation Operation;
        internal StockpileMarkerWrite(int slot, uint globalId, int playerId, StockpileMarkerOperation operation)
        { Slot = slot; GlobalId = globalId; PlayerId = playerId; Operation = operation; }

        // Field values after the write; TYPE is null when the operation leaves it untouched.
        internal int Aggregate => Operation == StockpileMarkerOperation.Release ? 0 : StockpileMarker.Aggregate;
        internal int MaxStack => Operation == StockpileMarkerOperation.Release ? 0 : StockpileMarker.MaxStack;
        internal int? GoodType => Operation == StockpileMarkerOperation.Apply ? StockpileMarker.GoodType : (int?)null;
        internal int Reserved => Operation == StockpileMarkerOperation.Release ? 0 : StockpileMarker.Reserved;
        internal bool WritesAggregateAndMax => Operation != StockpileMarkerOperation.Reservation;

        internal static StockpileMarkerWrite For(StockpileProbe sector, StockpileMarkerOperation operation) =>
            new StockpileMarkerWrite(sector.Slot, sector.GlobalId, sector.PlayerId, operation);
    }
}
