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
        // Marker signature: counters 0, AGG 1, TYPE 0 and either the hidden form (MAX 1, RES 1:
        // native empty pad) or the visible form (RES 0, MAX = visual code 2..258: the native
        // 0x6E620 draws GM_GOODS frame sub + (code - 1) * 4, so 2 is the pad and higher codes
        // address vanilla pile frames).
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
                if (Aggregate != StockpileMarker.Aggregate || GoodType != StockpileMarker.GoodType) return StockpileSectorState.Foreign;
                if (MaxStack == StockpileMarker.MaxStack)
                {
                    if (Reserved == StockpileMarker.Reserved) return StockpileSectorState.Marked;
                    if (Reserved == 0) return StockpileSectorState.MarkedWithoutReservation;
                    return StockpileSectorState.Foreign;
                }
                return Reserved == 0 && StockpileMarker.IsVisualCode(MaxStack) ? StockpileSectorState.Marked : StockpileSectorState.Foreign;
            }
        }

        internal bool HasMarker
        {
            get { StockpileSectorState state = State; return state == StockpileSectorState.Marked || state == StockpileSectorState.MarkedWithoutReservation; }
        }

        // Visual code of a visible marker (MAX), or 0 for the hidden form and unmarked sectors.
        internal int VisualCode => Reserved == 0 && State == StockpileSectorState.Marked ? (int)MaxStack : 0;

        internal int NativeGood => State == StockpileSectorState.NativeGoods ? FirstGood : 0;
        internal long NativeQuantity => State == StockpileSectorState.NativeGoods ? CounterTotal : 0;
    }

    // The data marker (R2 6.1). AGG 1 with all counters 0 makes every native admission and space
    // query treat the sector as occupied without room for any good; MAX 1 keeps the native frame
    // valid if RES is cleared; TYPE 0 never matches a native good; RES 1 makes AGG-RES zero, so
    // the native tile shows the empty pad. Real native piles always have AGG == sum of counters.
    // The visible form (plan 16, LagerSpike 0.3.0) keeps AGG 1, TYPE 0 and counters 0 but sets
    // RES 0 and MAX to a visual code: 0x6E620 then draws frame sub + (code - 1) * 4 of the
    // 1032-frame GM_GOODS file, so code 2 is the empty pad and 258 the last addressable frame
    // group. The game rewrites the tile word from these fields itself (load, rotation, refresh).
    internal static class StockpileMarker
    {
        internal const int Aggregate = 1, MaxStack = 1, GoodType = 0, Reserved = 1;
        internal const int MinimumStackSize = 1, MaximumStackSize = 1000;
        internal const int PadVisualCode = 2, MaximumVisualCode = 258;
        internal static bool IsVisualCode(long code) => code >= PadVisualCode && code <= MaximumVisualCode;

        // Fill looks (private branch): FillLookBase + native good selects that good's vanilla pile at
        // the level the claimed quantity reaches (quantity / stack size, rounded up). Stored in the
        // catalog like a visual code; every marker write resolves it to a real code 2..258.
        internal const int FillLookBase = 0x10000;
        internal static bool IsFillLook(long code) =>
            code > FillLookBase && code < FillLookBase + 25 && PileLevels((int)(code - FillLookBase)) > 0;
        internal static bool IsLookCode(long code) => IsVisualCode(code) || IsFillLook(code);

        // Visual code a claim of `quantity` units (stack size `stackSize`) shows with `look`.
        internal static int ResolveLook(int look, int quantity, int stackSize)
        {
            if (!IsFillLook(look)) return IsVisualCode(look) ? look : PadVisualCode;
            int good = look - FillLookBase, levels = PileLevels(good), stack = Math.Max(1, stackSize);
            long q = Math.Max(1, Math.Min((long)quantity, stack));
            int level = (int)Math.Min(levels, Math.Max(1, (q * levels + stack - 1) / stack));
            return TryVanillaPileCode(good, level, out int code) ? code : PadVisualCode;
        }

        // Vanilla pile placeholders (research R1 3.1, build 24816905). 0x6E620 draws a native
        // pile of good g holding amount a of stack s as frame base[g] - 1 + sub + (s - a) * 4
        // (base table 0x2D36E0, stack table 0x2E5FA0). The marker draws frame
        // sub + (code - 1) * 4, so the same frame needs code = (base[g] - 1) / 4 + 1 + (s - a).
        // Only the eight goods with their own stockpile frame range are accepted; every other
        // good shares base 1 (the empty pad and planks frames) or is no stockpile good at all.
        private static readonly int[] PileBase = new int[25], PileStack = new int[25];
        static StockpileMarker()
        {
            // Planks, hops, stone, iron, pitch, wheat, ale, flour (eGoods indices).
            Pile(2, 9, 48); Pile(3, 585, 16); Pile(4, 265, 48); Pile(6, 713, 48);
            Pile(7, 201, 16); Pile(9, 457, 32); Pile(14, 649, 16); Pile(16, 905, 32);
        }
        private static void Pile(int good, int frameBase, int stack) { PileBase[good] = frameBase; PileStack[good] = stack; }

        // Levels a vanilla placeholder of this good offers (its native stack size); 0 when unsupported.
        internal static int PileLevels(int nativeGood) => nativeGood >= 0 && nativeGood < PileStack.Length ? PileStack[nativeGood] : 0;

        // Visual code of the vanilla pile of nativeGood at fill level 1..PileLevels; false when
        // the good has no stockpile art or the level is out of range.
        internal static bool TryVanillaPileCode(int nativeGood, int level, out int code)
        {
            code = 0;
            int levels = PileLevels(nativeGood);
            if (levels == 0 || level < 1 || level > levels) return false;
            code = (PileBase[nativeGood] - 1) / 4 + 1 + (levels - level);
            return IsVisualCode(code);
        }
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
        // Rewrite only MAX/RES of an existing marker (level change or hidden <-> visible form).
        Visual = 4,
    }

    // A native write planned by a pure preparation. The native writer revalidates identity
    // (slot, GlobalId, owner) and the expected signature before it stores anything.
    // VisualCode 0 selects the hidden form (MAX 1, RES 1); 2..258 the visible form (MAX code,
    // RES 0). Only Apply and Visual carry a code.
    internal readonly struct StockpileMarkerWrite
    {
        internal readonly int Slot, PlayerId, VisualCode;
        internal readonly uint GlobalId;
        internal readonly StockpileMarkerOperation Operation;
        internal StockpileMarkerWrite(int slot, uint globalId, int playerId, StockpileMarkerOperation operation, int visualCode = 0)
        {
            if (visualCode != 0 && (!StockpileMarker.IsVisualCode(visualCode) ||
                operation != StockpileMarkerOperation.Apply && operation != StockpileMarkerOperation.Visual))
                throw new ArgumentOutOfRangeException(nameof(visualCode), "Only apply and visual writes carry a visual code of 2..258.");
            Slot = slot; GlobalId = globalId; PlayerId = playerId; Operation = operation; VisualCode = visualCode;
        }

        // Field values after the write; TYPE is null when the operation leaves it untouched.
        internal int Aggregate => Operation == StockpileMarkerOperation.Release ? 0 : StockpileMarker.Aggregate;
        internal int MaxStack => Operation == StockpileMarkerOperation.Release ? 0 : VisualCode != 0 ? VisualCode : StockpileMarker.MaxStack;
        internal int? GoodType => Operation == StockpileMarkerOperation.Apply ? StockpileMarker.GoodType : (int?)null;
        internal int Reserved => Operation == StockpileMarkerOperation.Release || VisualCode != 0 ? 0 : StockpileMarker.Reserved;
        internal bool WritesAggregate => Operation == StockpileMarkerOperation.Apply || Operation == StockpileMarkerOperation.Release;
        internal bool WritesMax => Operation != StockpileMarkerOperation.Reservation;

        internal static StockpileMarkerWrite For(StockpileProbe sector, StockpileMarkerOperation operation, int visualCode = 0) =>
            new StockpileMarkerWrite(sector.Slot, sector.GlobalId, sector.PlayerId, operation, visualCode);
    }
}
