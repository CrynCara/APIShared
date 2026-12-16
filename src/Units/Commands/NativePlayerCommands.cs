using System;
using System.Runtime.InteropServices;
using SHCDESE.API.LowLevel;

namespace APIShared.Units
{
    /// <summary>A native group movement request. Context is the staged target context at StageMove,
    /// and the forwarded patrol argument at ExecuteMove. Flags are the native action bits.</summary>
    public readonly struct NativeGroupMove
    {
        /// <summary>Creates an argument set for the selected native movement entry.</summary>
        public NativeGroupMove(IntPtr manager, int tribeId, int x, int y, int context, int flags)
        { Manager = manager; TribeId = tribeId; X = x; Y = y; Context = context; Flags = flags; }
        /// <summary>Borrowed native manager argument for this entry.</summary>
        public IntPtr Manager { get; }
        /// <summary>Native group slot.</summary>
        public int TribeId { get; }
        /// <summary>X tile coordinate.</summary>
        public int X { get; }
        /// <summary>Y tile coordinate.</summary>
        public int Y { get; }
        /// <summary>Native target or patrol context for the selected entry.</summary>
        public int Context { get; }
        /// <summary>Native movement and action flags.</summary>
        public int Flags { get; }
    }

    /// <summary>An indexed write to a group's native waypoint list.</summary>
    public readonly struct NativeWaypoint
    {
        /// <summary>Creates an indexed waypoint write for a live group.</summary>
        public NativeWaypoint(IntPtr manager, int tribeId, ushort x, ushort y, int index, short mode)
        { Manager = manager; TribeId = tribeId; X = x; Y = y; Index = index; Mode = mode; }
        /// <summary>Borrowed native manager argument for this entry.</summary>
        public IntPtr Manager { get; }
        /// <summary>Native group slot.</summary>
        public int TribeId { get; }
        /// <summary>X tile coordinate.</summary>
        public ushort X { get; }
        /// <summary>Y tile coordinate.</summary>
        public ushort Y { get; }
        /// <summary>Zero-based index in the native waypoint array.</summary>
        public int Index { get; }
        /// <summary>Native patrol or waypoint mode.</summary>
        public short Mode { get; }
    }

    /// <summary>The native target-order chore uses ambient transport state and has no explicit arguments.</summary>
    public readonly struct NativeTargetOrderChore { }

    /// <summary>Completion token for a native command with no return value.</summary>
    public enum NativeCommandResult
    {
        /// <summary>The command supplied its own completion or continued the game call.</summary>
        Completed
    }

    /// <summary>Shared native entry ownership for player movement, target chores and waypoint writes.</summary>
    public static class NativePlayerCommands
    {
        /// <summary>Local move preparation, including transmission and feedback.</summary>
        public static NativeCallEntry<NativeGroupMove, NativeCommandResult> StageMove => Stage.Entry;
        /// <summary>Synchronized movement before the group flag write and group order dispatch.</summary>
        public static NativeCallEntry<NativeGroupMove, NativeCommandResult> ExecuteMove => Move.Entry;
        /// <summary>The target chore boundary. It can run for serialization, deserialization or execution.
        /// Use TribeCommandEvents for accepted target orders after legacy Pre.</summary>
        public static NativeCallEntry<NativeTargetOrderChore, NativeCommandResult> ExecuteTargetChore => Target.Entry;
        /// <summary>Native indexed waypoint append before any point, count or mode write.</summary>
        public static NativeCallEntry<NativeWaypoint, NativeCommandResult> AppendWaypoint => Waypoint.Entry;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void MoveCall(IntPtr manager, int tribe, int x, int y, int context, int flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ExecuteMoveCall(IntPtr manager, int tribe, int x, int y, int context, int flags);

        [ThreadStatic] private static int? moveReturn;
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void TargetCall();
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void WaypointCall(IntPtr manager, int tribe, ushort x, ushort y, int index, short mode);

        private static readonly SharedNativeEndpoint<MoveCall, NativeGroupMove, NativeCommandResult> Stage =
            new SharedNativeEndpoint<MoveCall, NativeGroupMove, NativeCommandResult>("Commands.StageMove", 0x195E30, 10,
                "48895C241048896C2418488974242048894C2408", StageNative, CallMove);
        private static readonly SharedNativeEndpoint<ExecuteMoveCall, NativeGroupMove, NativeCommandResult> Move =
            new SharedNativeEndpoint<ExecuteMoveCall, NativeGroupMove, NativeCommandResult>("Commands.ExecuteMove", 0x196100, 7,
                "4883EC484863C24C8D1D1206B307", MoveNative, CallExecuteMove);
        private static readonly SharedNativeEndpoint<TargetCall, NativeTargetOrderChore, NativeCommandResult> Target =
            new SharedNativeEndpoint<TargetCall, NativeTargetOrderChore, NativeCommandResult>("Commands.TargetChore", 0x12BF0, 6,
                "40534883EC308B05F0635E08C705EE635E080F000000", TargetNative, CallTarget);
        private static readonly SharedNativeEndpoint<WaypointCall, NativeWaypoint, NativeCommandResult> Waypoint =
            new SharedNativeEndpoint<WaypointCall, NativeWaypoint, NativeCommandResult>("Commands.AppendWaypoint", 0x11C3A0, 8,
                "4C635C24284C63D24969C2880600004969D2A2010000", WaypointNative, CallWaypoint);

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        { Stage.Initialize(context, hash); Move.Initialize(context, hash); Target.Initialize(context, hash); Waypoint.Initialize(context, hash); }

        private static void StageNative(IntPtr manager, int tribe, int x, int y, int context, int flags) =>
            Stage.Entry.Dispatch(new NativeGroupMove(manager, tribe, x, y, context, flags));
        private static int MoveNative(IntPtr manager, int tribe, int x, int y, int context, int flags)
        {
            int? parent = moveReturn;
            moveReturn = null;
            var order = UnitOrders.ClaimMoveEntry(tribe);
            try
            {
                Move.Entry.Dispatch(new NativeGroupMove(manager, tribe, x, y, context, flags));
                if (order != null) order.MoveExecutorResult = moveReturn;
                return moveReturn.GetValueOrDefault();
            }
            finally { moveReturn = parent; }
        }

        private static NativeCommandResult CallExecuteMove(ExecuteMoveCall call, NativeGroupMove value)
        {
            int result = call(value.Manager, value.TribeId, value.X, value.Y, value.Context, value.Flags);
            if (Move.Entry.IsDispatching) moveReturn = result;
            return default;
        }
        private static void TargetNative() => Target.Entry.Dispatch(default);
        private static void WaypointNative(IntPtr manager, int tribe, ushort x, ushort y, int index, short mode) =>
            Waypoint.Entry.Dispatch(new NativeWaypoint(manager, tribe, x, y, index, mode));

        private static NativeCommandResult CallMove(MoveCall call, NativeGroupMove value)
        { call(value.Manager, value.TribeId, value.X, value.Y, value.Context, value.Flags); return default; }
        private static NativeCommandResult CallTarget(TargetCall call, NativeTargetOrderChore value)
        { call(); return default; }
        private static NativeCommandResult CallWaypoint(WaypointCall call, NativeWaypoint value)
        { call(value.Manager, value.TribeId, value.X, value.Y, value.Index, value.Mode); return default; }
    }
}
