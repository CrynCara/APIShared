using APIShared.NativeSites;

namespace APIShared.Economy
{
    // Native contract of the ration service (static audit and gameplay acceptance, hash FBCB9319;
    // see UpdateToNewDLL.md "Registered ration foods").
    //
    // The scheduled simulation step 0xCDE60 handles food in this order:
    //   0xCC7D0  clears each player's food stocks 0x208C..0x209C
    //   0xCE1AD  LEA RCX,[M]; CALL 0xC60F0: the building loop sums every Granary into those fields
    //   0xCEBF0  rations: calls 0xCB9D0 (types in store), accumulates demand, and for each 15000
    //            accumulated units runs the eat block 0xCEE38..0xCEECC: stores the variety, advances
    //            the rotation cursor to the next food in stock and removes one unit through 0xB7D80
    //   0xCDB20  ends with 0xCB9D0 again
    // Three spans are replaced by inline stubs, all or nothing:
    //   Totals 0xCE1AD/19   LEA RCX,[M]; CALL 0xC60F0; LEA RCX,[next manager]. The stub calls the building
    //                       loop, adds registered edible units to 0x209C, loads the next manager and
    //                       returns to the unchanged CALL 0x7D280 at 0xCE1C0
    //   Types  0xCB9D0/763  the whole "food types in store" function; the hook displaces its first 16
    //                       bytes and the stub never returns into the rest
    //   Eat    0xCEE38/148  the eat block; the hook displaces its first 18 bytes, the stub runs the
    //                       rotation over four native and eight registered slots and jumps to 0xCEECC
    // 0xCEE32 (the JLE that skips the eat block), 0xCEECC (the loop continuation) and 0xCE1C0 are
    // observed; 0xC60F0 and 0xB7D80 are only called, through their live entry.
    internal static class FoodRationsNativeDefinition
    {
        internal const string SiteGroup = "Economy.FoodRations";
        internal const string NativeHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";

        internal const int GameStateRva = 0x366C210;
        internal const int BuildingManagerRva = 0x64CCBB0;
        internal const int BuildingLoopRva = 0xC60F0;
        internal const int SubtractRva = 0xB7D80;
        internal const int NextManagerRva = 0x405EDB0;   // target of the second LEA in the totals span
        internal const int TotalsRva = 0xCE1AD, TotalsLength = 19;
        internal const int TotalsNextRva = 0xCE1C0, TotalsNextLength = 5;
        internal const int TypesRva = 0xCB9D0, TypesLength = 763, TypesHookLength = 16;
        internal const int EatRva = 0xCEE38, EatLength = 148, EatHookLength = 18;
        internal const int GuardRva = 0xCEE32, GuardLength = 6;
        internal const int ContinuationRva = 0xCEECC, ContinuationLength = 22;

        // SHA-256 of the original bytes; none of the spans contains a relocation.
        internal const string TotalsSha = "DD7061F1756000F7307E8CB32B7C88C8EEE34AF0F4BE830BD0681AB9EBF71842";
        internal const string TotalsNextSha = "EF721C2D3E27C0FEE08EFA8378B1E02BEDEB0F05A4681030A6FC8DB027B59DB8";
        internal const string TypesSha = "80E3E0D60A33024785C58422D65A0E3802CDD4D3A6F4FBAFA1FDCD1AFD80A96F";
        internal const string EatSha = "B132D92ABC37985B656AF2DF2A6A19236612E187DCE287A9E815AE3C79FF8FF4";
        internal const string GuardSha = "41EE10E94E5F1EE7BD865797F66A18BF3CB10252470F78DC8FEF2B87CBA48273";
        internal const string ContinuationSha = "E10B8B594CD021922EAE6EBFB904E52E131420AA14BD66F7641A490EFF9CC246";

        // Player record P(p) = G + RecordsFromG + p * Stride, p = 1..8.
        internal const int RecordsFromG = 0x12EBC0;
        internal const int Stride = 0x583C;
        internal const int ActiveA = 0x94, ActiveB = 0x1D4;   // both > 0: active player (as 0xCB9D0 tests)
        internal const int StockBread = 0x208C;               // bread, cheese, meat, apples (+4 each), allowed foods only
        internal const int StockTotal = 0x209C;
        internal const int TypesField = 0x20A0;               // food types in store
        internal const int VarietyField = 0x20A8;             // food types at the last eat event
        internal const int CursorField = 0x20AC;              // rotation cursor
        internal const int AccumulatorField = 0x20B4;
        internal const int RationsPopularityField = 0x2160;
        internal const int RbxBias = 0x1D4;                   // inside 0xCEBF0: RBX = P(p) + 0x1D4
        internal const int FirstNativeFood = 10;              // eGoods bread = 10 .. apples = 13

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(TotalsRva, TotalsLength, NativeSiteMode.Exclusive, TotalsSha),
            new NativeSiteSpan(TotalsNextRva, TotalsNextLength, NativeSiteMode.Observe, TotalsNextSha),
            new NativeSiteSpan(TypesRva, TypesLength, NativeSiteMode.Exclusive, TypesSha),
            new NativeSiteSpan(EatRva, EatLength, NativeSiteMode.Exclusive, EatSha),
            new NativeSiteSpan(GuardRva, GuardLength, NativeSiteMode.Observe, GuardSha),
            new NativeSiteSpan(ContinuationRva, ContinuationLength, NativeSiteMode.Observe, ContinuationSha),
            new NativeSiteSpan(BuildingLoopRva, 1, NativeSiteMode.CallOnly),
            new NativeSiteSpan(SubtractRva, 1, NativeSiteMode.CallOnly)
        };
    }
}
