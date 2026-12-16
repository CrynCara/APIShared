using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Pathfinding
{
    internal static unsafe partial class GroundPortalRuntime
    {
        private static bool mixedFailureRecorded;

        private static void RecordMixedFailure(Exception error)
        {
            if (mixedFailureRecorded) return;
            mixedFailureRecorded = true;
            try
            {
                NativeApiLog.Error(BepInEx.Logging.Logger.CreateLogSource("Ground portals"),
                    "Dry ladder continuation unavailable: " + error.Message);
            }
            catch { }
        }

        internal static bool IsMixedRouteCurrent(IntPtr manager, long session, uint generation, object publication)
        {
            Graph graph = Volatile.Read(ref current);
            if (graph?.MixedReady != true || !ReferenceEquals(graph, publication) || graph.Manager != manager ||
                graph.Session != session || graph.Generation != generation) return false;

            var view = GamePathingManagerAPI.Instance.GetPathfindingContextView();
            return missions?.Current?.SessionId == session && view.Address == manager && view.ComponentGeneration == generation;
        }

        internal static bool TryResolveMixed(IntPtr manager, int player, int source, int target,
            int actorId, out GroundPortalLadderRoute route)
        {
            route = default;
            Graph graph = Volatile.Read(ref current);
            object monitor = engineMonitor;
            if (graph?.MixedReady != true || player < 1 || player > 8 || source == target ||
                !graph.IsComponent(source) || !graph.IsComponent(target) || monitor == null || !Monitor.IsEntered(monitor) ||
                (manager != IntPtr.Zero && manager != graph.Manager)) return false;

            try
            {
                if (!IsMixedRouteCurrent(graph.Manager, graph.Session, graph.Generation, graph) ||
                    !UnitAccess.TryGetById(actorId, out GameUnit* actor, out _) || !UnitAccess.IsReallyAlive(actor) ||
                    actor->r_GlobalId == 0) return false;

                var path = GamePathingManagerAPI.Instance;
                var tile = GameTileManagerAPI.Instance;
                var components = path.GetPathComponentGrid();
                uint start = actor->r_CurrentPositionTileId;
                if (start >= components.Length ||
                    (tile.GetTilePropertyFlag((int)start) & TilePropertyFlag.IsMoat) != 0 ||
                    !tile.IsTileInsideMapBounds(actor->r_CurrentTilePositionX, actor->r_CurrentTilePositionY) ||
                    start != tile.GetTileId(actor->r_CurrentTilePositionX, actor->r_CurrentTilePositionY)) return false;

                if (components[(int)start] != source)
                {
                    if ((actor->r_PathPlanStateBitFlags == 0 && actor->r_MovementSubstep == 8) ||
                        !tile.IsTileInsideMapBounds(actor->r_NextTilePositionX2, actor->r_NextTilePositionY2)) return false;
                    int next = tile.GetTileId(actor->r_NextTilePositionX2, actor->r_NextTilePositionY2);
                    if ((uint)next >= (uint)components.Length || components[next] != source ||
                        (tile.GetTilePropertyFlag(next) & TilePropertyFlag.IsMoat) != 0) return false;
                }

                if (!UnitPathTraits.CanTypeUseConnection(UnitPathTraits.GetEffectivePathfindingType(actor->r_GlobalId, actor->r_UnitChimp), PathConnectionClass.LadderClimb))
                    return false;

                return graph.FindMixed(path, player, source, target,
                    actor->r_CurrentTilePositionX, actor->r_CurrentTilePositionY, out route);
            }
            catch
            {
                return false;
            }
        }

        // Distances are encoded one-based; zero means no proof. A plain prefix
        // must be paired with a suffix that actually uses a published bridge edge.
        internal static bool TryCombineLadderLeg(int prefixPlain, int prefixAdded, int suffixPlain,
            int suffixAdded, out int firstHop, out int climbs)
        {
            firstHop = prefixAdded != 0 ? prefixAdded : prefixPlain;
            climbs = suffixAdded;
            if (prefixAdded != 0 && suffixPlain != 0 && (climbs == 0 || suffixPlain < climbs))
                climbs = suffixPlain;
            return firstHop != 0 && climbs != 0;
        }

        private sealed partial class Graph
        {
            internal bool HasMixedArcs, MixedReady;
            private MixedSearch mixed;

            internal bool FindMixed(GamePathingManagerAPI path, int player, int source, int target,
                int x, int y, out GroundPortalLadderRoute route)
            {
                route = default;
                if (searching || permissionVersion != GateAccessRules.Version || !TeamsMatch()) return false;
                searching = true;
                try
                {
                    if (mixed == null) mixed = new MixedSearch(this, queue.Length / 2);
                    return mixed.Find(path, player, source, target, x, y, out route);
                }
                finally { searching = false; }
            }

            private readonly struct IncomingArc
            {
                internal IncomingArc(int from, Arc arc) { From = from; Arc = arc; }
                internal readonly int From;
                internal readonly Arc Arc;
            }

            private readonly struct LadderLeg
            {
                internal LadderLeg(int slot, in PathConnectionRecord record, bool forward, int rank, int reverseNext)
                {
                    From = forward ? record.r_PathComponentA : record.r_PathComponentB;
                    To = forward ? record.r_PathComponentB : record.r_PathComponentA;
                    Entry = forward ? record.r_EntryTileId : record.r_ExitTileId;
                    Exit = forward ? record.r_ExitTileId : record.r_EntryTileId;
                    Serial = record.r_RecordGlobalId;
                    Subject = record.r_SubjectGlobalId;
                    Forward = forward;
                    Slot = slot;
                    Rank = rank;
                    ReverseNext = reverseNext;
                }

                internal readonly int From, To, Entry, Exit, Rank, Slot, ReverseNext;
                internal readonly uint Serial, Subject;
                internal readonly bool Forward;
            }

            // First find all reachable dry ladder entrances. A reverse search from the
            // destination counts the climbs still needed beyond each exit. Keeping the
            // added-edge bit in both searches requires evidence from this feature even
            // when the relevant bridge lies beyond the first ladder.
            private sealed class MixedSearch
            {
                private const int ActorRankLimit = 1000;
                private const int OccupancyWeight = 8;
                private const int ParticipantCapacity = 50;
                private readonly Graph graph;
                private readonly Dictionary<int, List<IncomingArc>> reverseGround = new Dictionary<int, List<IncomingArc>>();
                private readonly Queue<int> firstQueue, secondQueue;
                private readonly int[] firstHop, remainingClimbs, reverseLadder;
                private readonly LadderLeg[] ladders = new LadderLeg[2 * GamePathfindingContextView.PathConnectionRecordCapacity];
                private int ladderCount;

                internal MixedSearch(Graph graph, int capacity)
                {
                    this.graph = graph;
                    firstHop = new int[capacity * 2];
                    remainingClimbs = new int[firstHop.Length];
                    reverseLadder = new int[capacity];
                    firstQueue = new Queue<int>(firstHop.Length);
                    secondQueue = new Queue<int>(firstHop.Length);

                    foreach (var source in graph.adjacency)
                    foreach (Arc edge in source.Value)
                    {
                        if (!CanTraverse(edge)) continue;
                        if (!reverseGround.TryGetValue(edge.To, out var arcs))
                        {
                            arcs = new List<IncomingArc>();
                            reverseGround.Add(edge.To, arcs);
                        }
                        arcs.Add(new IncomingArc(source.Key, edge));
                    }
                }

                internal bool Find(GamePathingManagerAPI path, int player, int source, int target,
                    int x, int y, out GroundPortalLadderRoute route)
                {
                    route = default;
                    var directions = path.GetPathEdgeMaskGrid();
                    var records = path.GetPathConnectionRecords();
                    Array.Clear(firstHop, 0, firstHop.Length);
                    Array.Clear(remainingClimbs, 0, remainingClimbs.Length);
                    Array.Clear(reverseLadder, 0, reverseLadder.Length);
                    firstQueue.Clear();
                    secondQueue.Clear();
                    FindDryPrefix(player, source, directions, records);

                    // A dry path does not need a synthesized climb continuation.
                    if (firstHop[target * 2] != 0 || firstHop[target * 2 + 1] != 0) return false;

                    ReadLadders(path, records, player, x, y);
                    if (ladderCount == 0) return false;
                    FindClimbSuffix(player, source, target, directions, records);

                    int bestCount = int.MaxValue;
                    int bestRank = ActorRankLimit;
                    // Live records and legs are in ascending native slot order. Preserve
                    // that order for equal native scores.
                    for (int i = 0; i < ladderCount; i++)
                    {
                        ref var leg = ref ladders[i];
                        if (leg.Rank >= ActorRankLimit) continue;
                        if (!TryCombineLadderLeg(firstHop[leg.From * 2], firstHop[leg.From * 2 + 1],
                            remainingClimbs[leg.To * 2], remainingClimbs[leg.To * 2 + 1], out int prefix, out int suffix) ||
                            suffix > bestCount || (suffix == bestCount && leg.Rank >= bestRank)) continue;
                        bestCount = suffix;
                        bestRank = leg.Rank;
                        int next = leg.From == source ? leg.To : prefix;
                        route = new GroundPortalLadderRoute(next, leg.Slot, leg.Serial, leg.Subject,
                            leg.Forward, leg.Entry, leg.Exit, leg.From, leg.To, graph.Session, graph.Generation, graph);
                    }
                    return bestCount != int.MaxValue;
                }

                private void FindDryPrefix(int player, int source, Span<byte> directions, Span<PathConnectionRecord> records)
                {
                    int start = source * 2;
                    firstHop[start] = source;
                    firstQueue.Enqueue(start);
                    while (firstQueue.Count != 0)
                    {
                        int state = firstQueue.Dequeue();
                        if (!graph.adjacency.TryGetValue(state / 2, out var edges)) continue;
                        foreach (Arc edge in edges)
                        {
                            if (edge.To == source || !CanTraverse(edge)) continue;
                            int next = Advance(state, edge.To, edge.Slot == 0);
                            if (firstHop[next] != 0 || !edge.Allows(player, directions, records)) continue;
                            firstHop[next] = state == start ? edge.To : firstHop[state];
                            firstQueue.Enqueue(next);
                        }
                    }
                }

                private void FindClimbSuffix(int player, int source, int target,
                    Span<byte> directions, Span<PathConnectionRecord> records)
                {
                    // Stored distances start at one so zero means unvisited. Ground
                    // edges stay in this layer; a ladder enters the next layer.
                    int value = 1;
                    Queue<int> active = firstQueue, nextLayer = secondQueue;
                    AddSuffix(active, target * 2, value);
                    while (active.Count != 0 || nextLayer.Count != 0)
                    {
                        if (active.Count == 0)
                        {
                            Queue<int> swap = active;
                            active = nextLayer;
                            nextLayer = swap;
                            value++;
                        }
                        int state = active.Dequeue();
                        if (remainingClimbs[state] != value) continue;
                        int component = state / 2;
                        if (reverseGround.TryGetValue(component, out var arcs))
                        {
                            foreach (IncomingArc incoming in arcs)
                            {
                                if (incoming.From == source || !incoming.Arc.Allows(player, directions, records)) continue;
                                AddSuffix(active, Advance(state, incoming.From, incoming.Arc.Slot == 0), value);
                            }
                        }
                        for (int id = reverseLadder[component]; id != 0; id = ladders[id - 1].ReverseNext)
                        {
                            int predecessor = ladders[id - 1].From;
                            if (predecessor != source)
                                AddSuffix(nextLayer, Advance(state, predecessor, false), value + 1);
                        }
                    }
                }

                private void AddSuffix(Queue<int> queue, int state, int value)
                {
                    if (remainingClimbs[state] != 0 && remainingClimbs[state] <= value) return;
                    remainingClimbs[state] = value;
                    queue.Enqueue(state);
                }

                private void ReadLadders(GamePathingManagerAPI path, Span<PathConnectionRecord> records,
                    int player, int x, int y)
                {
                    ladderCount = 0;
                    var components = path.GetPathComponentGrid();
                    var tiles = GameTileManagerAPI.Instance;
                    int top = Math.Min(*(int*)graph.Manager.ToPointer(), records.Length);
                    for (int slot = 1; slot < top; slot++)
                    {
                        ref var record = ref records[slot];
                        if (record.r_IsActive != 1 || record.r_IsEnabledOrOpen == 0 ||
                            record.r_ConnectionClass != PathConnectionClass.LadderClimb ||
                            record.r_RecordGlobalId == 0 || record.r_SubjectGlobalId == 0 ||
                            (uint)record.r_RegisteredUnitCount >= ParticipantCapacity ||
                            !graph.Related(player, record.r_OwnerOrAccessPlayerId) ||
                            !graph.IsComponent(record.r_PathComponentA) || !graph.IsComponent(record.r_PathComponentB) ||
                            record.r_PathComponentA == record.r_PathComponentB ||
                            !LiveEndpoint(tiles, components, record.r_EntryTileId, record.r_EntryTilePositionX,
                                record.r_EntryTilePositionY, record.r_PathComponentA) ||
                            !LiveEndpoint(tiles, components, record.r_ExitTileId, record.r_ExitTilePositionX,
                                record.r_ExitTilePositionY, record.r_PathComponentB) ||
                            !GroundPortalMixedNative.IsInstalledLadder(in record)) continue;
                        AddLadder(slot, in record, true, x, y);
                        AddLadder(slot, in record, false, x, y);
                    }
                }

                private void AddLadder(int slot, in PathConnectionRecord record, bool forward, int x, int y)
                {
                    int dx = x - (forward ? record.r_EntryTilePositionX : record.r_ExitTilePositionX);
                    int dy = y - (forward ? record.r_EntryTilePositionY : record.r_ExitTilePositionY);
                    int end = forward ? record.r_PathComponentB : record.r_PathComponentA;
                    int rank = Math.Max(Math.Abs(dx), Math.Abs(dy)) + OccupancyWeight * record.r_RegisteredUnitCount;
                    ladders[ladderCount] = new LadderLeg(slot, in record, forward, rank, reverseLadder[end]);
                    reverseLadder[end] = ++ladderCount;
                }

                private static bool LiveEndpoint(GameTileManagerAPI tiles, Span<ushort> components,
                    int id, int x, int y, int component) =>
                    (uint)id < (uint)components.Length && components[id] == component &&
                    tiles.IsTileInsideMapBounds(x, y) && tiles.GetTileId(x, y) == id;

                private static bool CanTraverse(Arc edge) => edge.Slot != 0 || edge.AllowMixed;

                private static int Advance(int state, int component, bool added) =>
                    component * 2 + (added ? 1 : (state & 1));
            }
        }
    }
}
