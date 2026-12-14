using System;

namespace APIShared.Pathfinding
{
    internal readonly struct GroundPortalLadderRoute
    {
        internal GroundPortalLadderRoute(int nextComponent, int slot, uint recordSerial, uint subjectGlobal,
            bool forward, int entryTile, int exitTile, int entryComponent, int exitComponent, long session, uint generation, object publication)
        {
            NextComponent = nextComponent;
            Slot = slot;
            RecordSerial = recordSerial;
            SubjectGlobal = subjectGlobal;
            Forward = forward;
            EntryTile = entryTile;
            ExitTile = exitTile;
            EntryComponent = entryComponent;
            ExitComponent = exitComponent;
            Session = session;
            Generation = generation;
            Publication = publication;
        }

        internal readonly int NextComponent, Slot, EntryTile, ExitTile, EntryComponent, ExitComponent;
        internal readonly uint RecordSerial, SubjectGlobal, Generation;
        internal readonly bool Forward;
        internal readonly long Session;
        internal readonly object Publication;
    }

    /// <summary>Exact native ladder selection made during a scoped dry movement probe.</summary>
    public readonly struct GroundPortalLadderSelection
    {
        internal GroundPortalLadderSelection(in GroundPortalLadderRoute route)
        {
            Slot = route.Slot;
            RecordSerial = route.RecordSerial;
            SubjectGlobal = route.SubjectGlobal;
            Forward = route.Forward;
            EntryTile = route.EntryTile;
            ExitTile = route.ExitTile;
            EntryComponent = route.EntryComponent;
            ExitComponent = route.ExitComponent;
        }

        /// <summary>One-based native portal slot chosen for the approach.</summary>
        public int Slot { get; }
        /// <summary>Native portal serial guarding against slot reuse.</summary>
        public uint RecordSerial { get; }
        /// <summary>Global identity of the installed ladder unit.</summary>
        public uint SubjectGlobal { get; }
        /// <summary>True when the route enters at the native A endpoint.</summary>
        public bool Forward { get; }
        /// <summary>Packed tile ID to approach before climbing.</summary>
        public int EntryTile { get; }
        /// <summary>Packed tile ID reached after the climb.</summary>
        public int ExitTile { get; }
        /// <summary>Current positive path component at the approach.</summary>
        public int EntryComponent { get; }
        /// <summary>Current positive path component after the climb.</summary>
        public int ExitComponent { get; }
    }

    /// <summary>Captures the exact sidecar ladder selected by a synchronous native dry movement probe.</summary>
    public static class GroundPortalMixedLadders
    {
        /// <summary>Opens a caller-thread capture for one matching dry native probe. Returns null when
        /// mixed routing is inactive or this thread already has a capture. Use under the engine
        /// monitor and dispose on the same thread. This neither walks the unit nor reserves a slot.</summary>
        public static GroundPortalLadderProbe BeginProbe(int actorId, int sourceComponent, int destinationComponent) =>
            GroundPortalLadderProbe.Begin(actorId, sourceComponent, destinationComponent);
    }

    /// <summary>Thread-local capture. Handles remain private to the synchronous probing caller.</summary>
    public sealed class GroundPortalLadderProbe : IDisposable
    {
        [ThreadStatic] private static GroundPortalLadderProbe active;
        private readonly int actor, source, destination;
        private GroundPortalLadderSelection selection;

        private GroundPortalLadderProbe(int actor, int source, int destination)
        {
            this.actor = actor;
            this.source = source;
            this.destination = destination;
        }

        internal static GroundPortalLadderProbe Begin(int actor, int source, int destination)
        {
            if (!GroundPortalRuntime.HasMixedDemand || active != null || actor <= 0 || source <= 0 || destination <= 0)
                return null;
            return active = new GroundPortalLadderProbe(actor, source, destination);
        }

        internal static void Record(int actor, int source, int destination, in GroundPortalLadderRoute route)
        {
            GroundPortalLadderProbe probe = active;
            if (probe != null && probe.actor == actor && probe.source == source && probe.destination == destination)
                probe.selection = new GroundPortalLadderSelection(in route);
        }

        /// <summary>Reads the captured slot and endpoint witness while the capture is active.</summary>
        public bool TryGetSelection(out GroundPortalLadderSelection result)
        {
            result = ReferenceEquals(active, this) ? selection : default;
            return result.Slot != 0;
        }

        /// <summary>Closes this capture on the thread that opened it. Repeated disposal has no effect.</summary>
        public void Dispose()
        {
            if (ReferenceEquals(active, this)) active = null;
        }
    }
}
