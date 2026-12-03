using System;
using APIShared.Pathfinding;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using CorrectedPathing = APIShared.ScriptExtenderReplacements.GamePathingManagerAPI;

namespace ThirdPartyMod
{
    internal static class PathfindingReplacementExample
    {
        // Keep an existing consumer's input-scope check inside its transform. The broker
        // additionally limits this registration to audited direct boolean callers.
        internal static PclReachabilityRegistration PrepareDispatcherPolicy(
            string ownerGuid, PclReachabilityTransform transform, Action<string> log)
        {
            if (PclReachabilityBroker.TryRegister(ownerGuid, "dispatcher-policy", 0,
                PclReachabilityScope.DispatcherBoolean, transform, out var registration, out var reason))
                return registration;
            log("Dispatcher policy unavailable: " + reason);
            return null;
        }

        // Register during LibraryLoaded after APIShared. Enable only after any related
        // consumer state is ready. Dispose an unused handle if that preparation fails.
        internal static TileRefreshRegistration PrepareTileRefreshObserver(
            string ownerGuid, TileRefreshHandler observe, Action<string> log)
        {
            if (TileRefreshBroker.TryRegister(ownerGuid, "tile-observer", 0, observe, out var registration, out var reason))
                return registration;
            log("Tile-refresh observer unavailable: " + reason);
            return null;
        }

        // Call after APIShared readiness, on the appropriate game thread. This example only reads.
        internal static void Inspect(Action<string> log)
        {
            var pathing = CorrectedPathing.Instance;
            if (!pathing.IsAvailable)
            {
                log("Pathfinding tables unavailable: " + pathing.UnavailabilityReason);
                return;
            }
            var permissions = pathing.GetUnitTypePathfindingConnectionClassPermissions(PathConnectionClass.Connection2);
            bool archerAllowed = pathing.CanUnitTypeUsePathConnectionClass(
                eChimps.CHIMP_TYPE_ARCHER, PathConnectionClass.Connection2);
            log("Permission row length=" + permissions.Length + "; archer allowed=" + archerAllowed);
        }
    }
}
