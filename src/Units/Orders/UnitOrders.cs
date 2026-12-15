using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.GameModes;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units
{
    /// <summary>Observed disposition of a synchronous group order.</summary>
    public enum UnitOrderDisposition
    {
        /// <summary>The request or the shared publisher rejected the order.</summary>
        Rejected,
        /// <summary>The game executor acknowledged the order.</summary>
        NativeAccepted,
        /// <summary>A publisher participant handled the order with a nonzero result.</summary>
        Handled,
        /// <summary>The shared entry completed without an observed publisher result.</summary>
        Unconfirmed
    }

    /// <summary>Group formation and command results observed during a UnitOrders call.</summary>
    public readonly struct UnitOrderReceipt
    {
        internal UnitOrderReceipt(int groupId, int groupedUnits, long? nativeResult, int? ladderTargets, UnitOrderDisposition disposition)
        {
            GroupId = groupId;
            GroupedUnits = groupedUnits;
            NativeResult = nativeResult;
            LadderTargets = ladderTargets;
            Disposition = disposition;
        }

        /// <summary>Native group slot in the current world, or zero when no group was reserved.</summary>
        public int GroupId { get; }
        /// <summary>Requested units verified in the formed group before dispatch.</summary>
        public int GroupedUnits { get; }
        /// <summary>Captured original return, when the original was observed.</summary>
        public long? NativeResult { get; }
        /// <summary>Fresh ladder assignments observed on grouped members. Null means no assignment observation was available.</summary>
        public int? LadderTargets { get; }
        /// <summary>Dispatch disposition. Confirm eventual arrival or attack separately.</summary>
        public UnitOrderDisposition Disposition { get; }
    }

    /// <summary>Issues one immediate local simulation order for a fresh group of requested units.</summary>
    /// <remarks>Hold the engine monitor between simulation ticks. Supports single player and local skirmish.
    /// Group formation follows the native click selection sequence and may succeed even when dispatch is
    /// rejected. Consult the receipt before trying again.</remarks>
    public static unsafe class UnitOrders
    {
        private const int MaximumUnits = 10000;

        /// <summary>Whether the audited native executors were bound at startup.</summary>
        public static bool IsAvailable => UnitOrderNative.Current != null;

        [ThreadStatic] private static bool issuing;
        [ThreadStatic] private static Dispatch current;

        /// <summary>Whether this thread is dispatching an explicit local UnitOrders command for the group.</summary>
        public static bool IsProgrammaticOrder(int groupId) => current != null && current.GroupId == groupId;

        /// <summary>Issues an immediate move to the given tile.</summary>
        public static bool TryMove(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason) =>
            TryIssue(playerId, unitIds, true, default, x, y, out receipt, out reason);

        /// <summary>Orders the grouped laddermen to place ladders near the given tile.</summary>
        public static bool TryAttachLadders(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason) =>
            TryIssue(playerId, unitIds, false, TribeAICommand.AttachLadderToWall, x, y, out receipt, out reason);

        /// <summary>Orders an attack on the wall at the given tile.</summary>
        public static bool TryAttackWall(int playerId, IReadOnlyList<int> unitIds, int x, int y,
            out UnitOrderReceipt receipt, out string reason) =>
            TryIssue(playerId, unitIds, false, TribeAICommand.AttackWallTileId, x, y, out receipt, out reason);

        /// <summary>Orders an attack on a live unit at its current identity.</summary>
        public static bool TryAttackUnit(int playerId, IReadOnlyList<int> unitIds, int targetUnitId,
            out UnitOrderReceipt receipt, out string reason) =>
            TryIssue(playerId, unitIds, false, TribeAICommand.AttackUnit, targetUnitId, 0, out receipt, out reason);

        /// <summary>Orders an attack on a live building at its current identity.</summary>
        public static bool TryAttackBuilding(int playerId, IReadOnlyList<int> unitIds, int buildingId,
            out UnitOrderReceipt receipt, out string reason) =>
            TryIssue(playerId, unitIds, false, TribeAICommand.AttackBuilding, buildingId, 0, out receipt, out reason);

        internal sealed class Dispatch
        {
            internal readonly int GroupId;
            internal readonly bool Move;
            internal readonly TribeAICommand Command;
            internal List<LadderAssignment> Ladders;
            internal bool EntryClaimed, PublisherClaimed;
            internal int? MoveExecutorResult;
            internal long? NativeResult, PublisherResult;
            internal int? LadderTargets;

            internal Dispatch(int groupId, bool move, TribeAICommand command)
            { GroupId = groupId; Move = move; Command = command; }

            internal void ObserveNative(long result, TribeAICommand effectiveCommand)
            {
                NativeResult = result;
                if (Ladders == null || effectiveCommand != TribeAICommand.AttachLadderToWall) return;
                int count = 0;
                foreach (var ladder in Ladders)
                    if (ladder.HasNewWallAssignment(GroupId)) count++;
                LadderTargets = count;
            }
        }

        internal static Dispatch ClaimMoveEntry(int group)
        {
            var order = current;
            if (order == null || !order.Move || order.GroupId != group || order.EntryClaimed) return null;
            order.EntryClaimed = true;
            return order;
        }

        internal static Dispatch ClaimPublisher(int group, bool move)
        {
            var order = current;
            if (order == null || order.Move != move || order.GroupId != group || order.PublisherClaimed) return null;
            order.PublisherClaimed = true;
            return order;
        }

        internal readonly struct LadderAssignment
        {
            // The stock ladder dispatch writes the wall tile and the approach coordinates
            // after issuing the ladderman's move. AI state 0x67 selects the wall approach.
            private readonly int id, wall, approach;
            private readonly uint globalId;
            private readonly ushort state;

            internal LadderAssignment(int id, GameUnit* unit, byte* native)
            {
                this.id = id;
                globalId = unit->r_GlobalId;
                state = unit->r_AIState;
                wall = *(int*)(native + 0xA00);
                approach = *(int*)(native + 0x934);
            }

            internal bool HasNewWallAssignment(int group)
            {
                if (!UnitAccess.TryGetById(id, out GameUnit* unit, out _) ||
                    unit->r_GlobalId != globalId || unit->r_TribeId != group || unit->r_AIState != 0x67)
                    return false;
                byte* native = UnitOrderNative.Current.Units + id * UnitOrderNative.UnitStride;
                int assignedWall = *(int*)(native + 0xA00);
                return assignedWall > 0 && (state != 0x67 || wall != assignedWall || approach != *(int*)(native + 0x934));
            }
        }

        private sealed class Context
        {
            internal UnitOrderNative.Binding Native;
            internal int Player;
            internal List<int> Accepted;
            internal object World;
        }

        private static bool TryIssue(int playerId, IReadOnlyList<int> unitIds, bool move, TribeAICommand command,
            int first, int second, out UnitOrderReceipt receipt, out string reason)
        {
            receipt = default;
            if (issuing) { reason = "A programmatic group order is already being issued on this thread."; return false; }
            issuing = true;
            try
            {
                if (!TryBegin(playerId, unitIds, out var context, out reason)) return false;
                if (!ValidateTarget(move, command, first, second, out int arg1, out int arg2, out reason)) return false;
                bool ladders = command == TribeAICommand.AttachLadderToWall;
                if (ladders && !context.Accepted.Exists(id => IsLadderman(context.Native.Units, id)))
                { reason = "None of the eligible units is a ladderman."; return false; }

                SelectionState selection = CaptureSelection(context);
                try
                {
                    return FormAndDispatch(context, move, command, first, second, arg1, arg2, ladders, out receipt, out reason);
                }
                finally
                {
                    if (ReferenceEquals(context.World, MissionLifecycleService.NativeWorld))
                        selection.Restore(context);
                }
            }
            finally { issuing = false; }
        }

        private static bool FormAndDispatch(Context context, bool move, TribeAICommand command,
            int first, int second, int arg1, int arg2, bool ladders, out UnitOrderReceipt receipt, out string reason)
        {
            bool formed = TryForm(context, out int group, out int grouped, out reason);
            receipt = new UnitOrderReceipt(group, grouped, null, null, UnitOrderDisposition.Rejected);
            if (!formed) return false;
            if (!ReferenceEquals(context.World, MissionLifecycleService.NativeWorld))
            { reason = "The active world changed during group formation."; return false; }
            if (!ValidateTarget(move, command, first, second, out int effectiveFirst, out int effectiveSecond, out reason))
                return false;
            if (effectiveFirst != arg1 || effectiveSecond != arg2)
            { reason = "The target identity changed during group formation."; return false; }

            var dispatch = new Dispatch(group, move, command);
            if (ladders)
            {
                dispatch.Ladders = new List<LadderAssignment>();
                foreach (int id in context.Accepted)
                {
                    if (UnitAccess.TryGetById(id, out GameUnit* unit, out _) && unit->r_TribeId == group &&
                        unit->r_UnitChimp == eChimps.CHIMP_TYPE_LADDERMAN)
                        dispatch.Ladders.Add(new LadderAssignment(id, unit, context.Native.Units + id * UnitOrderNative.UnitStride));
                }
                if (dispatch.Ladders.Count == 0)
                { reason = "No ladderman joined the group."; return false; }
            }

            current = dispatch;
            long execution;
            try
            {
                execution = move
                    ? context.Native.Move((IntPtr)context.Native.Units, group, arg1, arg2, 0, 1)
                    : context.Native.Targeted((IntPtr)context.Native.Units, group, (int)command, arg1, arg2, 0);
            }
            finally { current = null; }

            var disposition = ResolveDisposition(dispatch, execution, out long? nativeResult);
            receipt = new UnitOrderReceipt(group, grouped, nativeResult, dispatch.LadderTargets, disposition);
            reason = disposition == UnitOrderDisposition.Rejected ? "The group order was refused." : string.Empty;
            return disposition != UnitOrderDisposition.Rejected;
        }

        internal static UnitOrderDisposition ResolveDisposition(Dispatch dispatch, long execution, out long? native)
        {
            native = dispatch.NativeResult;
            if (dispatch.PublisherClaimed)
            {
                if (dispatch.LadderTargets == 0) return UnitOrderDisposition.Rejected;
                if (native.GetValueOrDefault() > 0 && (dispatch.Ladders == null || dispatch.LadderTargets.HasValue))
                    return UnitOrderDisposition.NativeAccepted;
                if (dispatch.PublisherResult == 0) return UnitOrderDisposition.Rejected;
                if (native.GetValueOrDefault() == 0 && dispatch.PublisherResult.HasValue)
                    return UnitOrderDisposition.Handled;
                return UnitOrderDisposition.Unconfirmed;
            }

            if (dispatch.EntryClaimed && !dispatch.MoveExecutorResult.HasValue) return UnitOrderDisposition.Unconfirmed;
            if (execution == 0) return UnitOrderDisposition.Rejected;
            return UnitOrderDisposition.Unconfirmed;
        }

        private static bool ValidateTarget(bool move, TribeAICommand command, int first, int second,
            out int arg1, out int arg2, out string reason)
        {
            arg1 = first;
            arg2 = second;
            reason = string.Empty;
            if (move) return TryTile(first, second, out _, out reason);
            if (command == TribeAICommand.AttachLadderToWall || command == TribeAICommand.AttackWallTileId)
                return TryTile(first, second, out arg1, out reason);
            if (command == TribeAICommand.AttackUnit)
            {
                if (UnitAccess.TryGetById(first, out GameUnit* target, out _) && UnitAccess.IsReallyAlive(target) && target->r_GlobalId != 0)
                { arg2 = unchecked((int)target->r_GlobalId); return true; }
                reason = "The target unit does not exist or is not alive.";
                return false;
            }
            if (BuildingAccess.TryGetById(first, out GameBuilding* building, out _) &&
                building->r_AliveState == AliveState.IsAlive && building->r_GlobalId != 0)
            { arg2 = unchecked((int)building->r_GlobalId); return true; }
            reason = "The target building does not exist or is not alive.";
            return false;
        }

        private static bool IsLadderman(byte* units, int id) =>
            Read16(units, id, UnitOrderNative.UnitTypeOffset) == (short)eChimps.CHIMP_TYPE_LADDERMAN;

        private static bool TryBegin(int playerId, IReadOnlyList<int> unitIds, out Context context, out string reason)
        {
            context = null;
            var native = UnitOrderNative.Current;
            if (native == null || !TribeCommandRuntime.IsApplied)
            { reason = "The shared unit order executors are unavailable."; return false; }
            if (!Monitor.IsEntered(native.Engine)) { reason = "Unit orders require the game engine monitor."; return false; }
            var world = MissionLifecycleService.NativeWorld;
            if (world == null) { reason = "No confirmed native world is running."; return false; }
            GameModeSnapshot mode = GameModeHelper.Capture();
            int network = *(int*)((byte*)native.Module + UnitOrderNative.NetworkStateRva);
            if (mode.IsRealMultiplayer || mode.IsMapEditor || (network != 0 && network != 99))
            { reason = "Unit orders require single player or local skirmish."; return false; }
            if (!PlayerSlots.IsValidPlayerId(playerId)) { reason = "Player IDs are 1 to 8."; return false; }
            if (unitIds == null || unitIds.Count == 0) { reason = "No unit IDs were given."; return false; }
            var accepted = SelectUnits(native.Units, playerId, unitIds, IsReallyAlive);
            if (accepted.Count == 0)
            { reason = "No given unit exists, is alive, free and owned by the player."; return false; }
            context = new Context { Native = native, Player = playerId, Accepted = accepted, World = world };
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
        private readonly struct SelectionMark
        {
            internal SelectionMark(int id, int global, short mark)
            { Id = id; Global = global; Mark = mark; }
            internal readonly int Id, Global;
            internal readonly short Mark;
        }

        private sealed class SelectionState
        {
            internal readonly List<SelectionMark> Marks = new List<SelectionMark>();
            internal int Count;

            internal void Restore(Context context)
            {
                byte* units = context.Native.Units;
                foreach (var mark in Marks)
                {
                    byte* unit = units + mark.Id * UnitOrderNative.UnitStride;
                    if (*(int*)(unit + UnitOrderNative.UnitGlobalIdOffset) == mark.Global &&
                        *(short*)(unit + UnitOrderNative.UnitOwnerOffset) == context.Player)
                        *(short*)(unit + UnitOrderNative.UnitGroupPlayerOffset) = mark.Mark;
                }
                *(int*)(units + UnitOrderNative.GroupCountOffset + context.Player * sizeof(int)) = Count;
            }
        }

        private static SelectionState CaptureSelection(Context context)
        {
            byte* units = context.Native.Units;
            var state = new SelectionState {
                Count = *(int*)(units + UnitOrderNative.GroupCountOffset + context.Player * sizeof(int))
            };
            for (int id = 1, limit = Math.Min(*(int*)units, MaximumUnits); id < limit; id++)
            {
                byte* unit = units + id * UnitOrderNative.UnitStride;
                if (*(short*)(unit + UnitOrderNative.UnitOwnerOffset) != context.Player) continue;
                state.Marks.Add(new SelectionMark(id, *(int*)(unit + UnitOrderNative.UnitGlobalIdOffset),
                    *(short*)(unit + UnitOrderNative.UnitGroupPlayerOffset)));
            }
            return state;
        }

        private static bool TryForm(Context context, out int group, out int grouped, out string reason)
        {
            grouped = 0;
            var native = context.Native;
            group = native.ReserveGroup((IntPtr)native.Tribes, context.Player);
            if (group <= 0 || group >= UnitOrderNative.TribeCapacity)
            { reason = "The native tribe table has no free group."; group = 0; return false; }
            native.ClearGroup((IntPtr)native.Units, context.Player, 0, 0);
            var selection = new Span<byte>(native.Units + UnitOrderNative.SelectionBitfieldOffset, UnitOrderNative.SelectionBitfieldBytes);
            Span<byte> previous = stackalloc byte[UnitOrderNative.SelectionBitfieldBytes];
            selection.CopyTo(previous);
            try
            {
                WriteSelection(native.Units, context.Accepted);
                native.FormGroup((IntPtr)native.Units, context.Player, group);
            }
            finally { previous.CopyTo(selection); }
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
