using SHCDESE.EventAPI.Buildings;

namespace APIShared.Buildings
{
    /// <summary>Reads effective Pre arguments without retaining transient Script Extender event arguments.</summary>
    /// <remarks>
    /// Call synchronously on the thread raising the existing Extender events. A snapshot is an
    /// immutable value copy. A successful read does not prove that the game placed a building.
    /// The Extender still owns dispatch, cancellation, and all calls to the game.
    /// </remarks>
    public static class PlacementValidation
    {
        /// <summary>
        /// Reads the innermost placement validator's effective arguments while its original is running.
        /// Returns false outside that interval or when observation is unavailable.
        /// </summary>
        public static bool TryGetActivePlacement(out BuildingPlacementSnapshot snapshot) =>
            PlacementValidationRuntime.TryGetActivePlacement(out snapshot);

        /// <summary>
        /// Reads the final Pre arguments for the exact placement event currently being delivered in Post.
        /// Returns false outside that Post dispatch or when observation is unavailable.
        /// </summary>
        public static bool TryGetPlacement(BuildingPlacementValidationEventArgs post, out BuildingPlacementSnapshot snapshot) =>
            PlacementValidationRuntime.TryGetPlacement(post, out snapshot);

        /// <summary>
        /// Reads the final Pre arguments for the exact adjacency event currently being delivered in Post.
        /// Returns false outside that Post dispatch or when observation is unavailable.
        /// </summary>
        public static bool TryGetAdjacency(IsGameBuildingAdjacentToOtherEventArgs post, out BuildingAdjacencySnapshot snapshot) =>
            PlacementValidationRuntime.TryGetAdjacency(post, out snapshot);
    }
}
