using System;
using System.Runtime.InteropServices;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;

namespace APIShared.Pathfinding
{
    /// <summary>Borrowed native route-building request. The manager is valid during the synchronous callback.
    /// The movement arguments are zero for a reconstruction, which only receives the manager.</summary>
    public readonly struct NativeRouteBuild
    {
        /// <summary>Creates an argument set for a native route operation.</summary>
        public NativeRouteBuild(IntPtr manager, int movementClass, int movementProfile)
        { Manager = manager; MovementClass = movementClass; MovementProfile = movementProfile; }
        /// <summary>Borrowed native path manager.</summary>
        public IntPtr Manager { get; }
        /// <summary>Movement class passed to the native builder.</summary>
        public int MovementClass { get; }
        /// <summary>Search profile passed to the native builder.</summary>
        public int MovementProfile { get; }
    }

    /// <summary>Shared native route builder and reconstruction. The returned integer is the game's direction count.</summary>
    public static class NativeRouteBuilds
    {
        /// <summary>Builds a route from the native path manager's request.</summary>
        public static NativeCallEntry<NativeRouteBuild, int> Build => Builder.Entry;
        /// <summary>Reconstructs a path using an existing native distance field.</summary>
        public static NativeCallEntry<NativeRouteBuild, int> Reconstruct => Reconstruction.Entry;

        private const int PathManagerRva = 0x60AD660, UnitManagerRva = 0x67E8400, UnitBufferOffset = 0xB4FE78;
        private static IntPtr pathManager, unitBuffers;
        [ThreadStatic] private static IntPtr activeManager;

        /// <summary>Publishes a complete packed route for the exact live unit that owns the current
        /// native output buffer. Call synchronously from a registered builder or reconstruction callback.
        /// Validates storage identity and direction encoding. The provider owns movement legality,
        /// destination and topology checks. Return the same direction count on success.</summary>
        public static unsafe bool TryPublishUnitPath(NativeRouteBuild request, int unitId, uint globalId,
            ReadOnlySpan<byte> packed, int directionCount)
        {
            if (activeManager == IntPtr.Zero || request.Manager != activeManager || request.Manager != pathManager ||
                unitId <= 0 || unitId > 10000 || globalId == 0 || directionCount <= 0 ||
                directionCount > 2 * NativeRouteOutput.BufferCapacity || packed.Length != (directionCount + 1) / 2)
                return false;
            IntPtr buffer = unitBuffers + unitId * NativeRouteOutput.BufferCapacity;
            if (*(IntPtr*)((byte*)request.Manager + NativeRouteOutput.BufferOffset) != buffer ||
                !UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) || unit->r_GlobalId != globalId ||
                !UnitAccess.IsReallyAlive(unit)) return false;
            for (int i = 0; i < directionCount; i++)
                if (((packed[i >> 1] >> ((i & 1) * 4)) & 15) > 7) return false;
            NativeRouteOutput.WriteVerified(request.Manager, buffer, packed, directionCount, NativeRouteOutput.BufferCapacity);
            return true;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int BuildCall(IntPtr manager, int movementClass, int movementProfile);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ReconstructCall(IntPtr manager);

        private static readonly SharedNativeEndpoint<BuildCall, NativeRouteBuild, int> Builder =
            new SharedNativeEndpoint<BuildCall, NativeRouteBuild, int>("Pathfinding.BuildRoute", 0xF4930, 10,
                "48895C240848896C2410488974241857", BuildNative,
                (call, request) => call(request.Manager, request.MovementClass, request.MovementProfile));
        private static readonly SharedNativeEndpoint<ReconstructCall, NativeRouteBuild, int> Reconstruction =
            new SharedNativeEndpoint<ReconstructCall, NativeRouteBuild, int>("Pathfinding.ReconstructRoute", 0xE32B0, 6,
                "40534883EC30448B491033C0", ReconstructNative,
                (call, request) => call(request.Manager));

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            Builder.Initialize(context, hash);
            Reconstruction.Initialize(context, hash);
            if (context != null && string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
            {
                pathManager = context.ModuleHandle + PathManagerRva;
                unitBuffers = context.ModuleHandle + UnitManagerRva + UnitBufferOffset;
            }
        }

        private static int BuildNative(IntPtr manager, int movementClass, int movementProfile) =>
            Dispatch(Builder.Entry, new NativeRouteBuild(manager, movementClass, movementProfile));
        private static int ReconstructNative(IntPtr manager) =>
            Dispatch(Reconstruction.Entry, new NativeRouteBuild(manager, 0, 0));

        private static int Dispatch(NativeCallEntry<NativeRouteBuild, int> entry, NativeRouteBuild request)
        {
            IntPtr parent = activeManager;
            activeManager = request.Manager;
            try { return entry.Dispatch(request); }
            finally { activeManager = parent; }
        }
    }
}
