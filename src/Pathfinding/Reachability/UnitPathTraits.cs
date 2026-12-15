using System;
using System.Threading;
using APIShared.Internal;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using NativePathing = SHCDESE.API.GamePathingManagerAPI;
using ValidatedTables = APIShared.ScriptExtenderReplacements.GamePathingManagerAPI;

namespace APIShared.Pathfinding
{
    /// <summary>Copied movement inputs for an exact live unit at the time of a query.</summary>
    public readonly struct UnitPathTraits
    {
        private readonly uint allowedConnections;

        private UnitPathTraits(eChimps type, PathfindingProfile profile, PathConnectionQueryMode mode,
            MovementSurfaceClass surface, ushort movementDelay, uint allowedConnections)
        {
            UnitType = type;
            SearchProfile = profile;
            ConnectionMode = mode;
            Surface = surface;
            MovementDelay = movementDelay;
            this.allowedConnections = allowedConnections;
        }

        /// <summary>The native carrier type.</summary>
        public eChimps UnitType { get; }
        /// <summary>The live search profile for this unit.</summary>
        public PathfindingProfile SearchProfile { get; }
        /// <summary>The connection-query mode stored on the unit.</summary>
        public PathConnectionQueryMode ConnectionMode { get; }
        /// <summary>The combined search and physical-entry surface rule.</summary>
        public MovementSurfaceClass Surface { get; }
        /// <summary>The current per-unit delay before group pace and tile adjustments. A lower value is faster.</summary>
        public ushort MovementDelay { get; }

        /// <summary>Whether the captured type rule allows this connection class. Individual connections still need validation.</summary>
        public bool CanUseConnection(PathConnectionClass connectionClass) =>
            IsSupported(connectionClass) && (allowedConnections & (1u << (int)connectionClass)) != 0;

        /// <summary>Reads the live Extender type permission on the caller's existing game thread.
        /// Use the unit query when making a decision about a specific, live unit.</summary>
        public static bool CanTypeUseConnection(eChimps unitType, PathConnectionClass connectionClass) =>
            IsSupported(connectionClass) && NativePathing.Instance?.CanUnitTypeUsePathConnectionClass(unitType, connectionClass) == true;

        /// <summary>Copies the movement inputs under the engine monitor in a live, confirmed native world.
        /// Returns false for a stale identity, unavailable game state or an unvalidated search profile.</summary>
        public static unsafe bool TryRead(int unitId, uint globalId, out UnitPathTraits traits)
        {
            traits = default;
            object gate = EngineMonitor.Current;
            var world = MissionLifecycleService.NativeWorld;
            if (gate == null || !Monitor.IsEntered(gate) || world == null || globalId == 0 ||
                !UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) || unit->r_GlobalId != globalId ||
                !UnitAccess.IsReallyAlive(unit)) return false;

            var pathing = NativePathing.Instance;
            var profiles = ValidatedTables.Instance.GetUnitTypePathfindingProfiles();
            eChimps type = unit->r_UnitChimp;
            if (pathing == null || (uint)type >= ValidatedTables.PATHFINDING_UNIT_TYPE_COUNT || (uint)type >= (uint)profiles.Length)
                return false;

            PathfindingProfile profile = profiles[(int)type];
            if ((uint)profile > (uint)PathfindingProfile.Default) return false;
            uint allowed = 0;
            for (int i = ValidatedTables.FIRST_PATH_CONNECTION_CLASS; i <= ValidatedTables.LAST_PATH_CONNECTION_CLASS; i++)
                if (pathing.CanUnitTypeUsePathConnectionClass(type, (PathConnectionClass)i)) allowed |= 1u << i;

            var surface = MovementSurfaceRules.Resolve((int)type, (int)profile, pathing.GetUnitTypeNextTileSurfaceValidationBypass(type));
            if (!ReferenceEquals(world, MissionLifecycleService.NativeWorld) || unit->r_GlobalId != globalId) return false;
            traits = new UnitPathTraits(type, profile, (PathConnectionQueryMode)unit->r_PathConnectionMode,
                surface, unit->r_CurrentSpeed, allowed);
            return true;
        }

        private static bool IsSupported(PathConnectionClass connectionClass) =>
            (int)connectionClass >= ValidatedTables.FIRST_PATH_CONNECTION_CLASS &&
            (int)connectionClass <= ValidatedTables.LAST_PATH_CONNECTION_CLASS;
    }
}
