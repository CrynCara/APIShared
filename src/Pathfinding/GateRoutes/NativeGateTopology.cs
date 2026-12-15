using System;
using System.Runtime.InteropServices;
using APIShared.Units;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    /// <summary>A temporary native gate transition around a topology reader.</summary>
    public enum GateSearchTransition
    {
        /// <summary>Restores the gate states saved when the search started.</summary>
        Restore,
        /// <summary>Temporarily closes gates for this search.</summary>
        Close,
        /// <summary>Temporarily opens gates for this search.</summary>
        Open
    }

    /// <summary>The native request for a gate search transition. Continue with the same request.</summary>
    public readonly struct GateSearchRequest
    {
        internal GateSearchRequest(IntPtr manager, GateSearchTransition transition, bool world)
        { Manager = manager; Transition = transition; IsWorldManager = world; }
        internal IntPtr Manager { get; }
        /// <summary>The transition being executed by the game.</summary>
        public GateSearchTransition Transition { get; }
        /// <summary>Whether this is the live world's building manager.</summary>
        public bool IsWorldManager { get; }
    }

    /// <summary>The native request to refresh connection records. Continue with the same request.</summary>
    public readonly struct PortalRefreshRequest
    {
        internal PortalRefreshRequest(IntPtr manager, bool world)
        { Manager = manager; IsWorldManager = world; }
        internal IntPtr Manager { get; }
        /// <summary>Whether this is the live world's path manager.</summary>
        public bool IsWorldManager { get; }
    }

    /// <summary>Shared native ownership of the temporary gate-search window and connection refresh.</summary>
    public static class NativeGateTopology
    {
        /// <summary>Runs around the native gate transition. Restore any temporary changes before continuing
        /// a subsequent transition. The caller owns its edit journal and must serialize topology changes.</summary>
        public static NativeCallEntry<GateSearchRequest, NativeCommandResult> GateTransition => Gates.Entry;
        /// <summary>Runs around the native connection refresh. Continue before evaluating the refreshed records.</summary>
        public static NativeCallEntry<PortalRefreshRequest, NativeCommandResult> PortalRefresh => Portals.Entry;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void GateCall(IntPtr manager, int mode);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void PortalCall(IntPtr manager);
        private static IntPtr buildings, pathing;

        private static readonly SharedNativeEndpoint<GateCall, GateSearchRequest, NativeCommandResult> Gates =
            new SharedNativeEndpoint<GateCall, GateSearchRequest, NativeCommandResult>("Pathfinding.GateSearchTransition",
                0xC4BF0, 10, "48896C2418488974242057", GateNative,
                (call, request) => { call(request.Manager, (int)request.Transition); return default; });
        private static readonly SharedNativeEndpoint<PortalCall, PortalRefreshRequest, NativeCommandResult> Portals =
            new SharedNativeEndpoint<PortalCall, PortalRefreshRequest, NativeCommandResult>("Pathfinding.PortalRefresh",
                0xF4540, 6, "48895C2408574883EC20", PortalNative,
                (call, request) => { call(request.Manager); return default; });

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            if (context == null || !string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase)) return;
            buildings = context.ModuleHandle + 0x64CCBB0;
            pathing = context.ModuleHandle + 0x60AD660;
            Gates.Initialize(context, hash);
            Portals.Initialize(context, hash);
        }

        private static void GateNative(IntPtr manager, int mode) =>
            Gates.Entry.Dispatch(new GateSearchRequest(manager, (GateSearchTransition)mode, manager == buildings));
        private static void PortalNative(IntPtr manager) =>
            Portals.Entry.Dispatch(new PortalRefreshRequest(manager, manager == pathing));
    }
}
