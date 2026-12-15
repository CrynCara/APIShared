using System;

namespace APIShared.Pathfinding
{
    /// <summary>A directional ground transition proved by adjacent live map tiles.</summary>
    public readonly struct GroundPortalTransition : IEquatable<GroundPortalTransition>
    {
        /// <summary>
        /// Uses packed tile IDs. Bit 0 allows neutral queries and bits 1–8 allow those players.
        /// A guarded transition also requires the same live building and a reciprocal aperture.
        /// </summary>
        public GroundPortalTransition(int fromTile, int toTile, ushort allowedPlayerMask,
            int guardBuildingId = 0, uint guardGlobalId = 0, int apertureFromTile = -1, int apertureToTile = -1)
        {
            FromTile = fromTile;
            ToTile = toTile;
            AllowedPlayerMask = allowedPlayerMask;
            GuardBuildingId = guardBuildingId;
            GuardGlobalId = guardGlobalId;
            ApertureFromTile = apertureFromTile;
            ApertureToTile = apertureToTile;
        }

        /// <summary>Packed tile at the origin of this directed transition.</summary>
        public int FromTile { get; }
        /// <summary>Packed tile at the destination of this directed transition.</summary>
        public int ToTile { get; }
        /// <summary>Permission bits for neutral and players 1 through 8.</summary>
        public ushort AllowedPlayerMask { get; }
        /// <summary>One-based guard building identity, or zero when absent.</summary>
        public int GuardBuildingId { get; }
        /// <summary>Generation identity of the guard building.</summary>
        public uint GuardGlobalId { get; }
        /// <summary>Packed tile on one side of the guarded aperture.</summary>
        public int ApertureFromTile { get; }
        /// <summary>Adjacent packed tile on the other side of the guarded aperture.</summary>
        public int ApertureToTile { get; }

        /// <inheritdoc/>
        public bool Equals(GroundPortalTransition other) =>
            FromTile == other.FromTile && ToTile == other.ToTile && AllowedPlayerMask == other.AllowedPlayerMask &&
            GuardBuildingId == other.GuardBuildingId && GuardGlobalId == other.GuardGlobalId &&
            ApertureFromTile == other.ApertureFromTile && ApertureToTile == other.ApertureToTile;

        /// <inheritdoc/>
        public override bool Equals(object obj) => obj is GroundPortalTransition other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => (FromTile * 397) ^ ToTile;
    }

    /// <summary>Optional additional ground connections. Runtime registrations do not consume native portal IDs.</summary>
    public static class GroundPortals
    {
        /// <summary>Whether the current publication can supplement a verified dry route to a ladder.</summary>
        public static bool HasActiveDryLadderRoutes => GroundPortalRuntime.HasMixedDemand;

        /// <summary>
        /// Registers an owner-local publisher without installing a hook. The registration survives
        /// map changes, but its connections do not. Register on the Unity thread and publish on the synchronized simulation path.
        /// </summary>
        public static bool TryRegister(string ownerGuid, string registrationId,
            out GroundPortalRegistration registration, out string reason) =>
            GroundPortalRuntime.TryRegister(ownerGuid, registrationId, out registration, out reason);

        /// <summary>
        /// Tests the optional ground graph without running or writing native path-search scratch.
        /// Call under the engine's simulation synchronization. Success uses at least one new transition
        /// and does not guarantee that the detailed movement builder will accept a particular actor.
        /// </summary>
        public static bool TryGetNextComponent(int player, int first, int second, out int next) =>
            GroundPortalRuntime.TryResolveCurrent(player, first, second, out next);

        /// <summary>
        /// Tests a supplemental route containing a real ladder for the specified dry ordinary actor.
        /// This reads live route data without changing native search state or reserving a ladder slot.
        /// </summary>
        public static bool TryGetDryLadderRoute(int player, int first, int second, int actor, out int next)
        {
            bool found = GroundPortalRuntime.TryResolveMixed(IntPtr.Zero, player, first, second, actor, out var route);
            next = found ? route.NextComponent : 0;
            return found;
        }
    }

    /// <summary>Owner-scoped registration for additional ground transitions.</summary>
    public sealed class GroundPortalRegistration : IDisposable
    {
        internal GroundPortalRegistration(string owner, string id) { Owner = owner; Id = id; }
        internal string Owner { get; }
        internal string Id { get; }

        /// <summary>
        /// Copies and replaces this owner's transitions for the active mission. Use the engine monitor.
        /// Publish again when geometry or admission changes. A failure withdraws this owner's data.
        /// A publication containing no usable connections is equivalent to clearing it.
        /// </summary>
        public bool TryPublish(ReadOnlySpan<GroundPortalTransition> transitions, out string reason) =>
            GroundPortalRuntime.TryPublish(this, transitions, allowMixed: false, out reason);

        /// <summary>
        /// Publishes directed ground transitions and explicitly allows their use in verified dry
        /// routes to installed native ladders. Ground routes remain available if that adapter is unavailable.
        /// </summary>
        public bool TryPublish(ReadOnlySpan<GroundPortalTransition> transitions, bool allowDryLadderRoutes, out string reason) =>
            GroundPortalRuntime.TryPublish(this, transitions, allowDryLadderRoutes, out reason);

        /// <summary>Withdraws this owner's transitions. The same registration can publish again.</summary>
        public void Clear() => GroundPortalRuntime.Clear(this, remove: false);

        /// <summary>Withdraws the transitions and retires this registration.</summary>
        public void Dispose() => GroundPortalRuntime.Clear(this, remove: true);
    }
}
