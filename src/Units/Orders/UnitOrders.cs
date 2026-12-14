using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.GameModes;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Units
{
    /// <summary>What one accepted <see cref="UnitOrders"/> call did natively.</summary>
    public readonly struct UnitOrderReceipt
    {
        internal UnitOrderReceipt(int groupId, int groupedUnits, int nativeResult, int ladderTargets)
        {
            GroupId = groupId;
            GroupedUnits = groupedUnits;
            NativeResult = nativeResult;
            LadderTargets = ladderTargets;
        }

        /// <summary>The native tribe (command group) the units were formed into. It is the same kind of
        /// group a player click creates; it lives until the game dissolves it.</summary>
        public int GroupId { get; }
        /// <summary>How many of the requested units are members of <see cref="GroupId"/> after forming.</summary>
        public int GroupedUnits { get; }
        /// <summary>The native order executor's return value: for moves 1 = route accepted, 0 = refused;
        /// targeted orders return 1 except for a stale target identity.</summary>
        public int NativeResult { get; }
        /// <summary>Ladder orders only: how many laddermen received an enemy wall position; otherwise 0.</summary>
        public int LadderTargets { get; }

        /// <inheritdoc />
        public override string ToString() =>
            "group " + GroupId + ", units " + GroupedUnits + ", native " + NativeResult +
            (LadderTargets > 0 ? ", ladder walls " + LadderTargets : string.Empty);
    }

    /// <summary>
    /// Gives a player's units the same orders a human player gives with a mouse click: the units are
    /// formed into a new command group and the group receives one order, through the game's own Chore
    /// executors (clear group, form group, move / targeted order) called directly in that order.
    /// </summary>
    /// <remarks>
    /// <para><b>Thread and lock.</b> Call while your thread holds the game's engine monitor
    /// (<c>EngineInterface.threadLock</c>) between simulation ticks, for example inside
    /// <c>AutomationRun.InSimulation</c>. Without the monitor every method returns false. The calls
    /// change the simulation immediately; units act from the next tick on. Never call from UI code
    /// without the monitor and never retain the receipt's group ID across worlds.</para>
    /// <para><b>Modes.</b> Single player only (Skirmish, missions, Trails, loaded single-player saves).
    /// Real multiplayer and the map editor are refused: Vanilla sends player orders through Chores,
    /// and a direct call would desynchronize the peers.</para>
    /// <para><b>Group semantics.</b> Like a new click selection, a call first clears the player's native
    /// command-group marker on all of the player's units (Chore 15, mode 0), then forms a fresh group
    /// from the requested units (Chore 16). Earlier groups keep their current orders. The local
    /// player's on-screen selection is not changed; the next human selection forms its own group.
    /// Units are accepted only when they exist, are alive (not dying), belong to
    /// <c>playerId</c> and are free (native +0x8F8 is zero, as Vanilla requires); others are skipped and
    /// named in no error unless no unit remains. Any player 1..8 can be ordered; AI controllers may
    /// immediately give their own units new orders.</para>
    /// <para><b>Coordinates.</b> Map tile X/Y as used by Script Extender tile APIs. Tile IDs are derived
    /// with <c>GameTileManagerAPI.GetTileId</c>.</para>
    /// <para>The methods never throw for game-state reasons; they return false with a reason. Native
    /// exceptions are not caught.</para>
    /// </remarks>
    public static unsafe class UnitOrders
    {
        private const int MaximumUnits = 10000;

        /// <summary>Whether the audited native executors were bound at startup.</summary>
        public static bool IsAvailable => UnitOrderNative.Current != null;

        /// <summary>Orders the units to walk to a tile, like a left click (right click with SH1 RTS controls)
        /// on open ground.</summary>
        /// <remarks>The native group move (Chore 17 executor, flags 1 = keep formation pace) refuses a
        /// target without a route; then the method returns false with <see cref="UnitOrderReceipt.NativeResult"/>
        /// 0 and the units stay grouped without a new order. A wall top is reachable only over stairs,
        /// gatehouses or placed ladders.</remarks>
        public static bool TryMove(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
            if (!TryTile(x, y, out _, out reason)) return false;
            if (!TryForm(context, out int group, out int grouped, out reason)) return false;
            int result = context.Native.Move((IntPtr)context.Native.Units, group, x, y, 0, 1);
            receipt = new UnitOrderReceipt(group, grouped, result, 0);
            reason = result == 0 ? "The native group move refused the target (no route)." : string.Empty;
            return result != 0;
        }

        /// <summary>Orders laddermen in the units to place ladders on an enemy wall near a tile, like clicking
        /// an enemy wall or crenel with laddermen selected.</summary>
        /// <remarks>
        /// Issues Vanilla's AttachLadderToWall group order (24) with the tile ID of <paramref name="x"/>/
        /// <paramref name="y"/>. The native search starts at that tile, spreads up to ten steps over ground the
        /// group leader can reach and pairs each found ground tile with an adjacent wall tile not owned by the
        /// player. Each ladderman (type 29) is then sent to one pair and places the ladder there; other unit
        /// types in the group get no order. Pass the enemy wall tile itself or a ground tile in front of it.
        /// Returns false when the units contain no ladderman or no wall position was found
        /// (<see cref="UnitOrderReceipt.LadderTargets"/> 0); then the laddermen were grouped but not moved.
        /// </remarks>
        public static bool TryAttachLadders(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
            if (!TryTile(x, y, out int tile, out reason)) return false;
            int laddermen = 0;
            foreach (int id in context.Accepted)
                if (Read16(context.Native.Units, id, UnitOrderNative.UnitTypeOffset) == UnitOrderNative.LaddermanType) laddermen++;
            if (laddermen == 0) { reason = "None of the units is a ladderman."; return false; }
            if (!TryForm(context, out int group, out int grouped, out reason)) return false;
            int result = context.Native.Targeted((IntPtr)context.Native.Units, group, UnitOrderNative.CommandAttachLadder, tile, 0, 0);
            int targets = CountLadderWalls(context.Native, laddermen);
            receipt = new UnitOrderReceipt(group, grouped, result, targets);
            reason = targets == 0 ? "No enemy wall position was found near the tile for the laddermen." : string.Empty;
            return targets > 0;
        }

        /// <summary>Orders the units to attack a wall tile, like clicking an enemy wall with fighting units
        /// (Vanilla group order 23, AttackWallTileId). Units that cannot attack walls ignore it.</summary>
        public static bool TryAttackWall(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
            if (!TryTile(x, y, out int tile, out reason)) return false;
            if (!TryForm(context, out int group, out int grouped, out reason)) return false;
            int result = context.Native.Targeted((IntPtr)context.Native.Units, group, UnitOrderNative.CommandAttackWall, tile, 0, 0);
            receipt = new UnitOrderReceipt(group, grouped, result, 0);
            return true;
        }

        /// <summary>Orders the units to attack one unit, like clicking an enemy unit (Vanilla group order 4).</summary>
        /// <remarks>The target's native global ID is read now; the native order returns 0 and the method
        /// false if it no longer matches.</remarks>
        public static bool TryAttackUnit(int playerId, IReadOnlyList<int> unitIds, int targetUnitId,
            out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
            byte* units = context.Native.Units;
            if (targetUnitId <= 0 || targetUnitId >= *(int*)units ||
                Read16(units, targetUnitId, UnitOrderNative.UnitStateOffset) != 2 ||
                !UnitAccess.TryGetById(targetUnitId, out GameUnit* target, out _) || !UnitAccess.IsReallyAlive(target))
            { reason = "The target unit does not exist or is not alive."; return false; }
            int global = *(int*)(units + targetUnitId * UnitOrderNative.UnitStride + UnitOrderNative.UnitGlobalIdOffset);
            if (!TryForm(context, out int group, out int grouped, out reason)) return false;
            int result = context.Native.Targeted((IntPtr)units, group, UnitOrderNative.CommandAttackUnit, targetUnitId, global, 0);
            receipt = new UnitOrderReceipt(group, grouped, result, 0);
            reason = result == 0 ? "The native order rejected the target identity." : string.Empty;
            return result != 0;
        }

        /// <summary>Orders the units to attack a building, like clicking an enemy building (Vanilla group order 9).</summary>
        public static bool TryAttackBuilding(int playerId, IReadOnlyList<int> unitIds, int buildingId,
            out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
            if (!BuildingAccess.TryGetById(buildingId, out GameBuilding* building, out _) ||
                building->r_AliveState != SHCDESE.Interop.Enums.AliveState.IsAlive || building->r_GlobalId == 0)
            { reason = "The target building does not exist or is not alive."; return false; }
            int global = (int)building->r_GlobalId;
            if (!TryForm(context, out int group, out int grouped, out reason)) return false;
            int result = context.Native.Targeted((IntPtr)context.Native.Units, group, UnitOrderNative.CommandAttackBuilding, buildingId, global, 0);
            receipt = new UnitOrderReceipt(group, grouped, result, 0);
            return true;
        }

        private sealed class Context
        {
            internal UnitOrderNative.Binding Native;
            internal int Player;
            internal List<int> Accepted;
        }

        private static bool TryBegin(int playerId, IReadOnlyList<int> unitIds, out Context context, out string reason)
        {
            context = null;
            var native = UnitOrderNative.Current;
            if (native == null) { reason = "Unit orders are unavailable (native executors not bound)."; return false; }
            if (!Monitor.IsEntered(native.Engine)) { reason = "Unit orders require the game engine monitor."; return false; }
            if (!MissionLifecycleService.HasContext) { reason = "No mission is running."; return false; }
            GameModeSnapshot mode = GameModeHelper.Capture();
            if (mode.IsRealMultiplayer || mode.IsMapEditor)
            { reason = "Unit orders are refused in real multiplayer and in the map editor."; return false; }
            int network = *(int*)((byte*)native.Module + UnitOrderNative.NetworkStateRva);
            // 0 = single player, 99 = local skirmish (multiplayer-type native state without a real session); others refused
            if (network != 0 && network != 99) { reason = "The native Chore manager is in network state " + network + "."; return false; }
            if (!PlayerSlots.IsValidPlayerId(playerId)) { reason = "Player IDs are 1 to 8."; return false; }
            if (unitIds == null || unitIds.Count == 0) { reason = "No unit IDs were given."; return false; }
            var accepted = SelectUnits(native.Units, playerId, unitIds, IsReallyAlive);
            if (accepted.Count == 0)
            { reason = "No given unit exists, is alive, free and owned by player " + playerId + "."; return false; }
            context = new Context { Native = native, Player = playerId, Accepted = accepted };
            reason = string.Empty;
            return true;
        }

        private static bool IsReallyAlive(int unitId) =>
            UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) && UnitAccess.IsReallyAlive(unit);

        // Mirrors the Chore 16 executor's admission (alive state 2, free +0x8F8, owner) plus the combat
        // life predicate, so a refused unit is known before any native write. Duplicates are dropped.
        internal static List<int> SelectUnits(byte* units, int playerId, IReadOnlyList<int> unitIds, Func<int, bool> alive)
        {
            var accepted = new List<int>();
            int capacity = *(int*)units;
            var seen = new HashSet<int>();
            for (int index = 0; index < unitIds.Count && accepted.Count < MaximumUnits; index++)
            {
                int id = unitIds[index];
                if (id <= 0 || id >= capacity || id >= MaximumUnits || !seen.Add(id)) continue;
                if (Read16(units, id, UnitOrderNative.UnitStateOffset) != 2 ||
                    Read16(units, id, UnitOrderNative.UnitBusyOffset) != 0 ||
                    Read16(units, id, UnitOrderNative.UnitOwnerOffset) != playerId ||
                    (alive != null && !alive(id))) continue;
                accepted.Add(id);
            }
            return accepted;
        }

        // Reserve first so a failure leaves no trace; then clear the player's group (Chore 15, mode 0),
        // write the selection bitfield that Chore 16 unpacks and run the Chore 16 executor.
        private static bool TryForm(Context context, out int group, out int grouped, out string reason)
        {
            grouped = 0;
            var native = context.Native;
            group = native.ReserveGroup((IntPtr)native.Tribes, context.Player);
            if (group <= 0 || group >= UnitOrderNative.TribeCapacity)
            { reason = "The native tribe table has no free group."; group = 0; return false; }
            native.ClearGroup((IntPtr)native.Units, context.Player, 0, 0);
            WriteSelection(native.Units, context.Accepted);
            native.FormGroup((IntPtr)native.Units, context.Player, group);
            grouped = CountMembers(native.Units, context.Accepted, group);
            if (grouped == 0) { reason = "No unit joined the native group."; return false; }
            reason = string.Empty;
            return true;
        }

        internal static void WriteSelection(byte* units, List<int> accepted)
        {
            ushort* bits = (ushort*)(units + UnitOrderNative.SelectionBitfieldOffset);
            for (int word = 0; word < UnitOrderNative.SelectionBitfieldBytes / 2; word++) bits[word] = 0;
            foreach (int id in accepted) bits[id >> 4] |= (ushort)(1 << (id & 15));
        }

        internal static int CountMembers(byte* units, List<int> accepted, int group)
        {
            int count = 0;
            foreach (int id in accepted)
                if (Read16(units, id, UnitOrderNative.UnitTribeOffset) == group) count++;
            return count;
        }

        private static int CountLadderWalls(UnitOrderNative.Binding native, int laddermen)
        {
            byte* entries = (byte*)native.Module + UnitOrderNative.LadderTargetsRva;
            int count = 0;
            for (int index = 0; index < laddermen && index < 500; index++)
            {
                int* entry = (int*)(entries + index * UnitOrderNative.LadderTargetStride);
                if (entry[0] == 0 || entry[1] == 0) break;
                count++;
            }
            return count;
        }

        private static bool TryTile(int x, int y, out int tile, out string reason)
        {
            tile = 0;
            var tiles = GameTileManagerAPI.Instance;
            if (tiles == null || !tiles.IsTileInsideMapBounds(x, y) || !tiles.IsValidTileId(tile = tiles.GetTileId(x, y)))
            { reason = "Tile " + x + "/" + y + " is outside the map."; tile = 0; return false; }
            reason = string.Empty;
            return true;
        }

        private static short Read16(byte* units, int id, int offset) =>
            *(short*)(units + id * UnitOrderNative.UnitStride + offset);
    }
}
