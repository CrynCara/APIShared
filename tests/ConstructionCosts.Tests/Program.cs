using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using APIShared.Buildings;
using RedBird.Core.Memory;
using SHCDESE.API;
using SHCDESE.Interop;
using CostCell = APIShared.Buildings.ConstructionCostModifierTable.Cell;

internal static class Program
{
    private static int checks;
    private static void Check(bool condition, string why) { checks++; if (!condition) throw new Exception(why); }
    private static void Alias(eStructs alias, eStructs canonical)
    {
        var target = ConstructionCostTarget.FromStructure(alias);
        Check(target.IsValid && target.SupportsVanillaCosts, alias + " supported");
        Check(target == ConstructionCostTarget.FromStructure(canonical), alias + " canonical equality");
        Check(ConstructionCostTarget.TryParseKey(target.Key, out var restored) && restored == target, alias + " symbolic persistence");
    }
    private static void Main()
    {
        Alias(eStructs.STRUCT_MANGONEL, eStructs.STRUCT_TOWER1_DESTROYED);
        Alias(eStructs.STRUCT_BALLISTA, eStructs.STRUCT_TOWER2_DESTROYED);
        foreach (eStructs value in new[] { eStructs.STRUCT_GATE_WOOD1A, eStructs.STRUCT_GATE_WOOD1B, eStructs.STRUCT_GATE_WOOD1C, eStructs.STRUCT_GATE_WOOD1D }) Alias(value, eStructs.STRUCT_GATE_WOOD);
        foreach (eStructs value in new[] { eStructs.STRUCT_GATE_STONE1A, eStructs.STRUCT_GATE_STONE1B }) Alias(value, eStructs.STRUCT_GATE_INNER);
        foreach (eStructs value in new[] { eStructs.STRUCT_GATE_STONE2A, eStructs.STRUCT_GATE_STONE2B }) Alias(value, eStructs.STRUCT_GATE_MAIN);
        foreach (eStructs value in new[] { eStructs.STRUCT_GARDEN_SMALL, eStructs.STRUCT_GARDEN_MED, eStructs.STRUCT_GARDEN_LARGE }) Alias(value, eStructs.STRUCT_GARDEN);
        foreach (eStructs value in new[] { eStructs.STRUCT_POND_SMALL, eStructs.STRUCT_POND_LARGE, eStructs.STRUCT_POND5, eStructs.STRUCT_POND6, eStructs.STRUCT_POND7, eStructs.STRUCT_POND8 }) Alias(value, eStructs.STRUCT_POND);
        Check(ConstructionCostTarget.FromMapper(eMappers.MAPPER_BALLISTA) == ConstructionCostTarget.FromStructure(eStructs.STRUCT_BALLISTA), "ballista mapper coalesces");
        Check(ConstructionCostTarget.FromMapper(eMappers.MAPPER_GATE_WOOD) == ConstructionCostTarget.FromMapper(eMappers.MAPPER_GATE_WOOD1A), "abstract wooden gate mapper supported");
        var brazier = ConstructionCostTarget.FromMapper(eMappers.MAPPER_BRAZIER);
        Check(brazier.SupportsHumanExtraCosts && !brazier.SupportsVanillaCosts, "brazier never addresses a cost table");
        Check(brazier == ConstructionCostTarget.FromStructure(eStructs.STRUCT_BRAZIER), "brazier domains coalesce");
        Check(!ConstructionCostTarget.FromStructure(eStructs.STRUCT_NULL).IsValid, "null rejected");
        Check(!ConstructionCostTarget.FromStructure(eStructs.STRUCT_MAX).IsValid, "native sentinel/wall rejected");
        Check(!ConstructionCostTarget.FromStructure((eStructs)ushort.MaxValue).IsValid, "undefined structure rejected");
        Check(!ConstructionCostTarget.FromMapper(unchecked((eMappers)int.MaxValue)).IsValid, "undefined mapper rejected");
        Check(!ConstructionCostTarget.TryParseKey("Structure:116", out _), "numeric key rejected");
        Check(!ConstructionCostTarget.TryParseKey("Structure:STRUCT_HOVEL, STRUCT_OUTPOST_BEDOUIN", out _), "composed enum names are not a symbolic identity");
        var mapperDomain = ConstructionCostTarget.FromMapper(eMappers.MAPPER_WOODSMAN);
        var wrongDomain = ConstructionCostTarget.FromStructure((eStructs)(int)eMappers.MAPPER_WOODSMAN);
        Check(mapperDomain != wrongDomain, "same numeric input in different enum domains is not guessed");

        const int rows = ConstructionCosts.NativeRowCount;
        IntPtr defaults = Marshal.AllocHGlobal((rows * 5 + 2) * 4), current = Marshal.AllocHGlobal((rows * 5 + 2) * 4);
        try
        {
            for (int index = 0; index < rows * 5 + 2; index++) { Marshal.WriteInt32(defaults, index * 4, 7000 + index); Marshal.WriteInt32(current, index * 4, 9000 + index); }
            int[] visual = new int[(rows - 1) * 5];
            var tables = new ConstructionCostTables(IntPtr.Add(defaults, 4), IntPtr.Add(current, 4), rows, visual);
            Check(tables.TryRead(87, true, out var cost, out _) && cost.Gold == 7000 + 1 + 87 * 5 + 4, "default row read actual buffer");
            Check(tables.TryWrite(87, 4, 73, out _), "ballista canonical row writes");
            Check(Marshal.ReadInt32(current, (1 + 87 * 5 + 4) * 4) == 73 && visual[87 * 5 + 4] == 73, "native and visual update together");
            int beforeNative = Marshal.ReadInt32(current, (1 + (rows - 1) * 5) * 4);
            Check(tables.TryRead(rows - 1, false, out _, out _), "last native row readable");
            Check(!tables.TryWrite(rows - 1, 0, 10, out _), "missing visual row rejects before native write");
            Check(Marshal.ReadInt32(current, (1 + (rows - 1) * 5) * 4) == beforeNative, "rejected native row remains unchanged");
            foreach (int row in new[] { -1, rows, 115, 116, int.MaxValue })
            {
                Check(!tables.TryRead(row, false, out _, out _), "bad read row rejected");
                Check(!tables.TryWrite(row, 0, 10, out _), "bad write row rejected");
            }
            Check(!tables.TryWrite(1, 5, 10, out _) && !tables.TryWrite(1, 0, -1, out _), "bad material and setting sentinel rejected");
            Check(Marshal.ReadInt32(current) == 9000 && Marshal.ReadInt32(current, (rows * 5 + 1) * 4) == 9000 + rows * 5 + 1, "native guard sentinels unchanged");
            Check(!ConstructionCosts.TrySetCurrent(brazier, eGoods.STORED_GOLD, 20, out _), "public API rejects unsupported target before initialization");
            CheckModifierOwnership(tables, IntPtr.Add(current, 4), visual);
        }
        finally { Marshal.FreeHGlobal(defaults); Marshal.FreeHGlobal(current); }
        CheckPlayerMaterialStock();
        Console.WriteLine("Construction costs: " + checks + " checks passed (real SE enum/mapping and isolated game resource buffers).");
    }

    private static void CheckModifierOwnership(ConstructionCostTables tables, IntPtr current, int[] visual)
    {
        var gate = ConstructionCostTarget.FromMapper(eMappers.MAPPER_GATE_WOOD);
        var alias = ConstructionCostTarget.FromStructure(eStructs.STRUCT_GATE_WOOD1A);
        var wood = new CostCell(gate, eGoods.STORED_WOOD_PLANKS);
        var aliasWood = new CostCell(alias, eGoods.STORED_WOOD_PLANKS);
        var stone = new CostCell(gate, eGoods.STORED_STONE_BLOCKS);
        var iron = new CostCell(gate, eGoods.STORED_IRON_INGOTS);
        Check(wood.Equals(aliasWood), "the mapper and oriented structure share the same modifier cell");

        int Material(CostCell cell) => ConstructionCostValues.MaterialIndex(cell.Good);
        int Index(CostCell cell) => cell.Target.Row * 5 + Material(cell);

        (int Native, int Visual) Read(CostCell cell)
        {
            if (!tables.TryReadCurrentCell(cell.Target.Row, Material(cell), out var values, out string reason))
                throw new InvalidOperationException(reason);
            return values;
        }

        void Write(CostCell cell, int value)
        {
            if (!tables.TryWrite(cell.Target.Row, Material(cell), value, out string reason))
                throw new InvalidOperationException(reason);
        }

        void CheckPair(CostCell cell, int native, int display, string why) =>
            Check(Marshal.ReadInt32(current, Index(cell) * 4) == native && visual[Index(cell)] == display, why);

        void CheckValue(CostCell cell, int expected, string why) => CheckPair(cell, expected, expected, why);

        Write(wood, 7);
        Write(stone, 11);
        Write(iron, 13);
        bool failRestore = false;
        int writes = 0;
        var errors = new List<Exception>();
        var table = new ConstructionCostModifierTable(Read, (cell, native, display) =>
        {
            writes++;
            if (failRestore && cell.Equals(wood)) throw new InvalidOperationException("Fixture backend refused a write.");
            if (!tables.TryWriteCurrentCell(cell.Target.Row, Material(cell), native, display, out string reason))
                throw new InvalidOperationException(reason);
        });
        var earlier = new Dictionary<CostCell, int> { [wood] = 20, [iron] = 13 };
        var later = new Dictionary<CostCell, int> { [aliasWood] = 0, [stone] = 25 };
        var empty = new Dictionary<CostCell, int>();

        table.Reconcile(earlier, errors.Add);
        Check(writes == 1, "equal live values do not acquire a write claim");
        table.Reconcile(later, errors.Add);
        CheckValue(wood, 0, "a later winning zero is written to both tables");
        CheckValue(stone, 25, "an independent material can be overridden concurrently");
        table.Reconcile(earlier, errors.Add);
        CheckValue(wood, 20, "removing the later winner reapplies the earlier contribution");
        CheckValue(stone, 11, "omitting a material restores only that material");
        table.Reconcile(empty, errors.Add);
        CheckValue(wood, 7, "removing the last contribution restores the original live cost");
        CheckValue(iron, 13, "a cost equal to the requested value is left alone");

        table.Reconcile(later, errors.Add);
        Write(wood, 37);
        table.Reconcile(later, errors.Add);
        CheckValue(wood, 0, "a registered value wins when a direct write is followed by reconciliation");
        table.Reconcile(empty, errors.Add);
        CheckValue(wood, 37, "the distinct direct value becomes the restoration baseline");
        table.Reconcile(earlier, errors.Add);
        Write(wood, 41);
        table.Reconcile(empty, errors.Add);
        CheckValue(wood, 41, "releasing the last claim leaves an intervening direct write intact");

        Marshal.WriteInt32(current, Index(wood) * 4, 20);
        table.Reconcile(earlier, errors.Add);
        CheckValue(wood, 20, "matching native cost still reconciles a different visual cost");
        table.Reconcile(empty, errors.Add);
        CheckPair(wood, 20, 41, "the native cost set before the contribution was never claimed");

        Write(wood, 41);
        visual[Index(wood)] = 20;
        table.Reconcile(earlier, errors.Add);
        CheckValue(wood, 20, "matching visual cost still reconciles a different native cost");
        table.Reconcile(empty, errors.Add);
        CheckPair(wood, 41, 20, "the visual cost set before the contribution was never claimed");

        Write(wood, 41);
        table.Reconcile(earlier, errors.Add);
        Marshal.WriteInt32(current, Index(wood) * 4, 35);
        table.Reconcile(empty, errors.Add);
        CheckPair(wood, 35, 41, "releasing an owned visual cell preserves an intervening native-only write");

        Write(wood, 41);
        table.Reconcile(earlier, errors.Add);
        visual[Index(wood)] = 35;
        table.Reconcile(earlier, errors.Add);
        CheckValue(wood, 20, "an enabled contribution takes precedence over a visual-only write on reconciliation");
        table.Reconcile(empty, errors.Add);
        CheckPair(wood, 41, 35, "independent native and visual baselines can be restored together");
        Write(wood, 41);

        table.Reconcile(later, errors.Add);
        failRestore = true;
        table.Reconcile(empty, errors.Add);
        Check(errors.Count == 1, "a failed restore is reported");
        CheckValue(wood, 0, "failed restore leaves the current output available for retry");
        CheckValue(stone, 11, "a failed restore does not stop independent restorations");
        failRestore = false;
        table.Reconcile(empty, errors.Add);
        CheckValue(wood, 41, "a same-mission retry restores the previously retained value");

        table.Reconcile(later, errors.Add);
        failRestore = true;
        table.End(errors.Add);
        Check(errors.Count == 2, "mission-end restore failure is reported");
        failRestore = false;
        table.Reconcile(empty, errors.Add);
        CheckValue(wood, 0, "old claims cannot rewrite a cell in the next mission");
        CheckValue(stone, 11, "mission end restores other owned cells");
        CheckValue(iron, 13, "unrelated costs remain intact through a restore failure");
    }

    private static unsafe void CheckPlayerMaterialStock()
    {
        Check(!ConstructionCosts.TryGetPlayerMaterialStock(0, out _, out _), "public stock API rejects player zero before startup");
        Check(!ConstructionCosts.TryGetPlayerMaterialStock(1, out _, out _), "public stock API rejects access before native binding");

        int playerCount = GamePlayerManagerAPI.MAX_PLAYERS;
        var players = (GamePlayerManagerAPI)RuntimeHelpers.GetUninitializedObject(typeof(GamePlayerManagerAPI));
        Check(!ConstructionCosts.TryReadPlayerMaterialStock(players, 1, out var unavailable, out _) &&
            unavailable.Wood == 0 && unavailable.Gold == 0, "missing buffer returns a default snapshot");
        var slots = stackalloc GamePlayerResources[playerCount];
        slots[0] = default;
        slots[playerCount - 1] = default;
        slots[0].r_TotalGoodsWoodPlanks = 13;
        ref var last = ref slots[playerCount - 1];
        last.r_TotalGoodsWoodPlanks = uint.MaxValue;
        last.r_TotalGoodsStoneBlocks = 117;
        last.r_TotalGoodsIronIngots = 53;
        last.r_TotalGoodsPitchRaw = 91;
        last.r_TotalGoodsGold = -32;
        typeof(GamePlayerManagerAPI).GetField("_playerResources", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(players, new SimpleNativeArray<GamePlayerResources>((byte*)slots, playerCount));

        Check(ConstructionCosts.TryReadPlayerMaterialStock(players, 1, out var first, out _) && first.Wood == 13,
            "explicit first player reads the first native slot");
        Check(ConstructionCosts.TryReadPlayerMaterialStock(players, playerCount, out var final, out _),
            "explicit final player reads the final native slot");
        Check(final.GetAmount(eGoods.STORED_WOOD_PLANKS) == uint.MaxValue &&
            final.GetAmount(eGoods.STORED_STONE_BLOCKS) == 117 && final.GetAmount(eGoods.STORED_IRON_INGOTS) == 53 &&
            final.GetAmount(eGoods.STORED_PITCH_RAW) == 91 && final.GetAmount(eGoods.STORED_GOLD) == -32,
            "five stock fields preserve the installed SE ranges and units");
        Check(final.GetAmount(eGoods.STORED_NULL) == 0, "non-construction goods have no stock in the snapshot");
        last.r_TotalGoodsGold = 0;
        Check(final.Gold == -32 && ConstructionCosts.TryReadPlayerMaterialStock(players, playerCount, out var newer, out _) &&
            newer.Gold == 0, "snapshot is independent of later writes and fresh reads observe the new state");
        Check(!ConstructionCosts.TryReadPlayerMaterialStock(players, playerCount + 1, out _, out _),
            "past the final slot is rejected");
    }
}
