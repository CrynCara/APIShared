using System;
using System.Runtime.InteropServices;
using APIShared.Units;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    /// <summary>A synchronous native climb tick. The manager is borrowed for the current callback.</summary>
    public readonly struct LadderClimbTick
    {
        internal LadderClimbTick(IntPtr manager, int unitId)
        { Manager = manager; UnitId = unitId; }
        /// <summary>Original native unit manager argument. Use only during this callback.</summary>
        public IntPtr Manager { get; }
        /// <summary>One-based slot of the actor being updated.</summary>
        public int UnitId { get; }
    }

    /// <summary>Shared native ownership of ladder placement and actor climb progression.</summary>
    public static class NativeLadderLifecycle
    {
        /// <summary>The native ladder placement call, with the one-based ladder unit slot.</summary>
        public static NativeCallEntry<int, NativeCommandResult> Placement => Place.Entry;
        /// <summary>The native climb tick. Return without continuing only when the replacement handled the tick.</summary>
        public static NativeCallEntry<LadderClimbTick, NativeCommandResult> ClimbTick => Tick.Entry;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void PlaceCall(int unitId);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void TickCall(IntPtr manager, int unitId);

        private static readonly SharedNativeEndpoint<PlaceCall, int, NativeCommandResult> Place =
            new SharedNativeEndpoint<PlaceCall, int, NativeCommandResult>("Pathfinding.LadderPlacement",
                0x1950B0, 6, "48895C2408574883EC30", PlaceNative,
                (call, unitId) => { call(unitId); return default; });
        private static readonly SharedNativeEndpoint<TickCall, LadderClimbTick, NativeCommandResult> Tick =
            new SharedNativeEndpoint<TickCall, LadderClimbTick, NativeCommandResult>("Pathfinding.LadderClimbTick",
                0x19AB10, 10, "48895C240848896C24104889742418", TickNative,
                (call, request) => { call(request.Manager, request.UnitId); return default; });

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        { Place.Initialize(context, hash); Tick.Initialize(context, hash); }

        private static void PlaceNative(int unitId) => Place.Entry.Dispatch(unitId);
        private static void TickNative(IntPtr manager, int unitId) => Tick.Entry.Dispatch(new LadderClimbTick(manager, unitId));
    }
}
