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
        private const ushort PlayerBits = (1 << 9) - 1;
        private static readonly object Sync = new object();
        private static readonly List<Registration> Registrations = new List<Registration>();
        private static IMissionLifecycleCapability missions;
        private static object engineMonitor;
        private static Graph current;

        internal static bool HasDemand => Volatile.Read(ref current) != null;
        internal static bool HasMixedDemand => Volatile.Read(ref current)?.MixedReady == true;

        internal static bool HasForeignPublisher(string owner) => Volatile.Read(ref current)?.HasForeignPublisher(owner) == true;

        private sealed class Registration
        {
            internal Registration(GroundPortalRegistration handle) => Handle = handle;
            internal readonly GroundPortalRegistration Handle;
            internal GroundPortalTransition[] Edges = Array.Empty<GroundPortalTransition>();
            internal uint Generation;
            internal long Session;
            internal bool AllowMixed;
        }

        internal static bool TryRegister(string owner, string id, out GroundPortalRegistration handle, out string reason)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id))
            {
                reason = "An owner GUID and registration ID are required.";
                return false;
            }

            lock (Sync)
            {
                foreach (Registration item in Registrations)
                    if (item.Handle.Owner == owner && item.Handle.Id == id)
                    {
                        reason = "Ground portal registration already exists.";
                        return false;
                    }

                if (missions == null)
                {
                    if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic) ||
                        !lifecycle.TryRegisterObserver("ground-portals", OnMissionStart, OnMissionEnd, null, out diagnostic))
                    {
                        reason = diagnostic?.Reason ?? "Mission lifecycle unavailable.";
                        return false;
                    }

                    missions = lifecycle;
                }

                handle = new GroundPortalRegistration(owner, id);
                Registrations.Add(new Registration(handle));
                Registrations.Sort((left, right) =>
                {
                    int order = StringComparer.Ordinal.Compare(left.Handle.Owner, right.Handle.Owner);
                    return order != 0 ? order : StringComparer.Ordinal.Compare(left.Handle.Id, right.Handle.Id);
                });
                reason = null;
                return true;
            }
        }

        private static void OnMissionStart(MissionLifecycleNotification notification)
        {
            lock (Sync)
            {
                Reset();
                engineMonitor = EngineMonitor.Current;
            }
        }

        private static void OnMissionEnd(MissionLifecycleNotification notification)
        {
            lock (Sync) Reset();
        }

        private static void Reset()
        {
            foreach (Registration item in Registrations) item.Edges = Array.Empty<GroundPortalTransition>();
            SetGraph(null);
        }

        internal static bool TryPublish(GroundPortalRegistration handle, ReadOnlySpan<GroundPortalTransition> edges,
            bool allowMixed, out string reason)
        {
            lock (Sync)
            {
                Registration item = Find(handle);
                if (item == null)
                {
                    reason = "Ground portal registration was retired.";
                    return false;
                }

                object monitor = engineMonitor;
                long session = missions?.Current?.SessionId ?? 0;
                if (session == 0 || monitor == null || !Monitor.IsEntered(monitor))
                {
                    reason = "Ground portal publication requires the current mission and engine monitor.";
                    return false;
                }

                try
                {
                    var path = GamePathingManagerAPI.Instance;
                    var view = path.GetPathfindingContextView();
                    int limit = Math.Min(view.NextComponentId, path.GetNativeComponentTileCounts().Length);
                    if (view.Address == IntPtr.Zero || limit < 1)
                        throw new InvalidOperationException("The active component grid is unavailable.");

                    if (current != null && item.Session == session && item.Generation == view.ComponentGeneration &&
                        item.AllowMixed == allowMixed && edges.SequenceEqual(item.Edges.AsSpan()) && current.MatchesPublication(path))
                    {
                        reason = null;
                        return true;
                    }

                    item.Edges = edges.ToArray();
                    item.Generation = view.ComponentGeneration;
                    item.Session = session;
                    item.AllowMixed = allowMixed;
                    Publish(session, view, limit, path);
                    reason = null;
                    return true;
                }
                catch (Exception error)
                {
                    item.Edges = Array.Empty<GroundPortalTransition>();
                    RepublishOrStop();
                    reason = error.Message;
                    return false;
                }
            }
        }

        internal static void Clear(GroundPortalRegistration handle, bool remove)
        {
            lock (Sync)
            {
                Registration item = Find(handle);
                if (item == null) return;
                bool changed = item.Edges.Length != 0;
                item.Edges = Array.Empty<GroundPortalTransition>();
                if (remove) Registrations.Remove(item);
                if (changed) RepublishOrStop();
            }
        }

        private static Registration Find(GroundPortalRegistration handle)
        {
            foreach (Registration item in Registrations)
                if (ReferenceEquals(item.Handle, handle)) return item;
            return null;
        }

        private static void RepublishOrStop()
        {
            try
            {
                var old = current;
                if (old == null) return;
                object monitor = engineMonitor;
                if (monitor == null || !Monitor.IsEntered(monitor))
                {
                    // Filter on the next validated publication. Do not retain withdrawn paths.
                    SetGraph(null);
                    return;
                }

                var path = GamePathingManagerAPI.Instance;
                var view = path.GetPathfindingContextView();
                Publish(missions?.Current?.SessionId ?? 0, view,
                    Math.Min(view.NextComponentId, path.GetNativeComponentTileCounts().Length), path);
            }
            catch
            {
                SetGraph(null);
            }
        }

        private static void SetGraph(Graph graph)
        {
            if (graph == null && current == null) return;
            if (graph != null)
            {
                GroundPortalNative.EnsureInstalled();
                GroundPortalNative.SetDemand(true);
                if (graph.HasMixedArcs && !mixedFailureRecorded)
                {
                    try { GroundPortalMixedNative.EnsureInstalled(); graph.MixedReady = true; }
                    catch (Exception error) { RecordMixedFailure(error); }
                }
                GroundPortalMixedNative.SetDemand(graph.MixedReady);
                Volatile.Write(ref current, graph);
            }
            else
            {
                Volatile.Write(ref current, null);
                GroundPortalMixedNative.SetDemand(false);
                GroundPortalNative.SetDemand(false);
            }
        }

        private static void Publish(long session, GamePathfindingContextView view, int limit, GamePathingManagerAPI path)
        {
            Graph next = null;
            foreach (Registration item in Registrations)
            {
                if (item.Edges.Length == 0 || session == 0 || item.Session != session ||
                    item.Generation != view.ComponentGeneration) continue;
                if (next == null) next = new Graph(session, view, limit);
                foreach (GroundPortalTransition edge in item.Edges)
                    if (next.Add(edge, path, item.AllowMixed)) next.MarkPublisher(item.Handle.Owner);
            }

            if (next?.HasAdded != true)
            {
                SetGraph(null);
                return;
            }

            next.AddNativeConnections(path);
            SetGraph(next);
        }

        internal static bool TryResolveCurrent(int player, int source, int target, out int next) =>
            TryResolve(IntPtr.Zero, player, source, target, out next);

        internal static bool TryResolve(IntPtr manager, int player, int source, int target, out int next)
        {
            next = 0;
            Graph graph = Volatile.Read(ref current);
            if (graph == null || (uint)player > 8 || source == target || !graph.IsComponent(source) ||
                !graph.IsComponent(target) || !graph.HasOutgoing(source) ||
                (manager != IntPtr.Zero && manager != graph.Manager)) return false;

            object monitor = engineMonitor;
            if (monitor == null || !Monitor.IsEntered(monitor)) return false;

            try
            {
                var path = GamePathingManagerAPI.Instance;
                var view = path.GetPathfindingContextView();
                return graph.Session == missions?.Current?.SessionId && view.Address == graph.Manager &&
                    view.ComponentGeneration == graph.Generation && graph.Find(path, player, source, target, out next);
            }
            catch
            {
                // A failed optional lookup leaves both the native result and scratch untouched.
                return false;
            }
        }

        private readonly struct GateProof
        {
            internal GateProof(int id, uint global, int owner, int capturer)
            { Id = id; Global = global; Owner = owner; Capturer = capturer; }

            internal readonly int Id, Owner, Capturer;
            internal readonly uint Global;

            internal static bool TryRead(int id, uint global, out GateProof result)
            {
                result = default;
                if (!BuildingAccess.TryGetById(id, out GameBuilding* gate, out _) ||
                    gate->r_GlobalId != global || gate->r_AliveState != AliveState.IsAlive) return false;
                result = new GateProof(id, global, gate->r_PlayerIdOwner, gate->r_CapturedByPlayerId);
                return true;
            }

            internal bool Matches() => Id == 0 ||
                (TryRead(Id, Global, out GateProof now) && now.Owner == Owner && now.Capturer == Capturer);
        }

        private readonly struct EdgeProof
        {
            private EdgeProof(int from, int to, int direction)
            { From = from; To = to; Direction = direction; }

            internal readonly int From, To, Direction;

            internal static bool TryRead(int from, int to, Span<byte> directions, out EdgeProof proof)
            {
                proof = default;
                if ((uint)from >= (uint)directions.Length || (uint)to >= (uint)directions.Length) return false;
                var tiles = GameTileManagerAPI.Instance;
                var a = tiles.GetTileVectorFromId(from);
                var b = tiles.GetTileVectorFromId(to);
                if (!tiles.IsTileInsideMapBounds(a.X, a.Y) || !tiles.IsTileInsideMapBounds(b.X, b.Y) ||
                    tiles.GetTileId(a.X, a.Y) != from || tiles.GetTileId(b.X, b.Y) != to) return false;
                int dx = b.X - a.X, dy = b.Y - a.Y;
                if (Math.Abs(dx) > 1 || Math.Abs(dy) > 1 || (dx == 0 && dy == 0)) return false;
                int direction = dy < 0 ? (dx + 8) & 7 : dy > 0 ? 4 - dx : dx > 0 ? 2 : 6;
                proof = new EdgeProof(from, to, direction);
                return proof.Matches(directions);
            }

            internal bool Matches(Span<byte> directions) =>
                (directions[From] & (1 << Direction)) != 0 &&
                (directions[To] & (1 << ((Direction + 4) & 7))) != 0;
        }

        private sealed class Arc
        {
            internal int To, Slot;
            internal bool AllowMixed;
            internal ushort Mask;
            internal uint Serial;
            internal PathConnectionClass Class;
            internal int RegionA, RegionB, RegionC;
            internal GateProof Gate;
            internal EdgeProof Edge, Aperture;

            internal bool Allows(int player, Span<byte> directions, Span<PathConnectionRecord> records)
            {
                if ((Mask & (1 << player)) == 0 || !Gate.Matches()) return false;
                if (Slot == 0)
                    return Edge.Matches(directions) && (Gate.Id == 0 || Aperture.Matches(directions));

                ref var portal = ref records[Slot];
                return portal.r_IsActive == 1 && portal.r_IsEnabledOrOpen != 0 &&
                    portal.r_ConnectionClass == Class && portal.r_RecordGlobalId == Serial &&
                    portal.r_BuildingId == Gate.Id && portal.r_SubjectGlobalId == Gate.Global &&
                    portal.r_PathComponentA == RegionA && portal.r_PathComponentB == RegionB &&
                    portal.r_PathComponentC == RegionC;
            }
        }

        private sealed partial class Graph
        {
            private readonly Dictionary<int, List<Arc>> adjacency = new Dictionary<int, List<Arc>>();
            private readonly HashSet<int> incoming = new HashSet<int>();
            private readonly HashSet<string> publishers = new HashSet<string>(StringComparer.Ordinal);
            private readonly int[] teams = new int[9];
            private readonly int[] queue, seen, firstHop;
            private readonly long permissionVersion;
            private ulong nativeFingerprint;
            private int searchStamp;
            private bool searching;

            internal Graph(long session, GamePathfindingContextView view, int limit)
            {
                Session = session;
                Manager = view.Address;
                Generation = view.ComponentGeneration;
                permissionVersion = GateAccessRules.Version;
                queue = new int[limit * 2];
                seen = new int[queue.Length];
                firstHop = new int[queue.Length];
                var players = GamePlayerManagerAPI.Instance;
                for (int player = 1; player < teams.Length; player++) teams[player] = players.GetPlayerTeam(player);
            }

            internal readonly long Session;
            internal readonly IntPtr Manager;
            internal readonly uint Generation;
            internal bool HasAdded => publishers.Count != 0;
            internal void MarkPublisher(string owner) => publishers.Add(owner);
            internal bool HasForeignPublisher(string owner) => publishers.Count > (publishers.Contains(owner) ? 1 : 0);
            internal bool IsComponent(int component) => component > 0 && component < queue.Length / 2;
            internal bool HasOutgoing(int component) => adjacency.ContainsKey(component);

            private void Add(int from, Arc arc)
            {
                if (!adjacency.TryGetValue(from, out var list))
                {
                    list = new List<Arc>();
                    adjacency.Add(from, list);
                }
                list.Add(arc);
                incoming.Add(arc.To);
            }

            internal bool Add(GroundPortalTransition edge, GamePathingManagerAPI path, bool allowMixed)
            {
                // An absent live edge can occur as the bridge changes; omit it from this generation.
                var directions = path.GetPathEdgeMaskGrid();
                if (edge.AllowedPlayerMask == 0 || (edge.AllowedPlayerMask & ~PlayerBits) != 0 ||
                    edge.GuardBuildingId < 0 || (edge.GuardBuildingId > 0 && edge.GuardGlobalId == 0) ||
                    !EdgeProof.TryRead(edge.FromTile, edge.ToTile, directions, out EdgeProof proof)) return false;
                var components = path.GetPathComponentGrid();
                int from = components[edge.FromTile], to = components[edge.ToTile];
                if (from == to || !IsComponent(from) || !IsComponent(to)) return false;
                GateProof gate = default;
                EdgeProof aperture = default;
                if (edge.GuardBuildingId != 0 &&
                    (!GateProof.TryRead(edge.GuardBuildingId, edge.GuardGlobalId, out gate) ||
                     !EdgeProof.TryRead(edge.ApertureFromTile, edge.ApertureToTile, directions, out aperture))) return false;
                Add(from, new Arc { To = to, Mask = edge.AllowedPlayerMask, Edge = proof, Gate = gate, Aperture = aperture,
                    AllowMixed = allowMixed });
                HasMixedArcs |= allowMixed;
                return true;
            }

            internal void AddNativeConnections(GamePathingManagerAPI path)
            {
                var records = path.GetPathConnectionRecords();
                int top = Math.Min(*(int*)Manager.ToPointer(), records.Length);
                nativeFingerprint = Fingerprint(records, top);
                for (int slot = 1; slot < top; slot++)
                {
                    ref var portal = ref records[slot];
                    if (portal.r_IsActive != 1 || portal.r_IsEnabledOrOpen == 0 ||
                        (portal.r_ConnectionClass != PathConnectionClass.GatehouseBig &&
                         portal.r_ConnectionClass != PathConnectionClass.GatehouseSmall) ||
                        !GateProof.TryRead(portal.r_BuildingId, portal.r_SubjectGlobalId, out GateProof gate)) continue;

                    ushort mask = 1;
                    for (int player = 1; player < teams.Length; player++)
                    {
                        bool allowed = Related(player, gate.Owner) || Related(player, gate.Capturer);
                        if (GateAccessRules.Evaluate(new GateAccessQuery(player, gate.Id, gate.Global,
                            gate.Owner, gate.Capturer, allowed))) mask |= (ushort)(1 << player);
                    }

                    ConnectNative(slot, portal, gate, mask, portal.r_PathComponentA, portal.r_PathComponentB);
                    ConnectNative(slot, portal, gate, mask, portal.r_PathComponentA, portal.r_PathComponentC);
                    ConnectNative(slot, portal, gate, mask, portal.r_PathComponentB, portal.r_PathComponentC);
                }
            }

            internal bool MatchesPublication(GamePathingManagerAPI path)
            {
                if (permissionVersion != GateAccessRules.Version || !TeamsMatch()) return false;
                var records = path.GetPathConnectionRecords();
                return nativeFingerprint == Fingerprint(records, Math.Min(*(int*)Manager.ToPointer(), records.Length));
            }

            private bool TeamsMatch()
            {
                var players = GamePlayerManagerAPI.Instance;
                for (int p = 1; p < teams.Length; p++)
                    if (players.GetPlayerTeam(p) != teams[p]) return false;
                return true;
            }

            private static ulong Fingerprint(Span<PathConnectionRecord> records, int top)
            {
                ulong code = unchecked((uint)top);
                for (int slot = 1; slot < top; slot++)
                {
                    ref var portal = ref records[slot];
                    if (portal.r_IsActive != 1 || (portal.r_ConnectionClass != PathConnectionClass.GatehouseBig &&
                        portal.r_ConnectionClass != PathConnectionClass.GatehouseSmall)) continue;
                    code = Mix(code, slot);
                    code = Mix(code, unchecked((int)portal.r_RecordGlobalId));
                    code = Mix(code, portal.r_IsEnabledOrOpen);
                    code = Mix(code, portal.r_OwnerOrAccessPlayerId);
                    code = Mix(code, portal.r_PathComponentA);
                    code = Mix(code, portal.r_PathComponentB);
                    code = Mix(code, portal.r_PathComponentC);
                    if (GateProof.TryRead(portal.r_BuildingId, portal.r_SubjectGlobalId, out GateProof gate))
                        code = Mix(code, (gate.Capturer << 16) | gate.Owner);
                }
                return code;
            }

            private static ulong Mix(ulong code, int value) => unchecked((code ^ (uint)value) * 1099511628211UL);

            private bool Related(int player, int subject) => subject > 0 && subject < teams.Length &&
                (player == subject || teams[player] == teams[subject]);

            private void ConnectNative(int slot, in PathConnectionRecord portal, GateProof gate, ushort mask, int a, int b)
            {
                if (a == b || !IsComponent(a) || !IsComponent(b)) return;
                AddNative(a, b, slot, portal, gate, mask);
                AddNative(b, a, slot, portal, gate, mask);
            }

            private void AddNative(int from, int to, int slot, in PathConnectionRecord portal, GateProof gate, ushort mask) =>
                Add(from, new Arc { To = to, Slot = slot, Serial = portal.r_RecordGlobalId, Class = portal.r_ConnectionClass,
                    RegionA = portal.r_PathComponentA, RegionB = portal.r_PathComponentB, RegionC = portal.r_PathComponentC,
                    Gate = gate, Mask = mask });

            internal bool Find(GamePathingManagerAPI path, int player, int source, int target, out int next)
            {
                next = 0;
                if (searching || !incoming.Contains(target) || permissionVersion != GateAccessRules.Version || !TeamsMatch())
                    return false;

                searching = true;
                try
                {
                    if (searchStamp == int.MaxValue) { Array.Clear(seen, 0, seen.Length); searchStamp = 0; }
                    int stamp = ++searchStamp;
                    int start = source * 2, read = 0, write = 1;
                    queue[0] = start;
                    seen[start] = stamp;
                    var directions = path.GetPathEdgeMaskGrid();
                    var records = path.GetPathConnectionRecords();
                    while (read < write)
                    {
                        int state = queue[read++];
                        if (!adjacency.TryGetValue(state / 2, out var arcs)) continue;
                        foreach (Arc arc in arcs)
                        {
                            if (arc.To == source) continue;
                            int leg = arc.To * 2 + ((state & 1) != 0 || arc.Slot == 0 ? 1 : 0);
                            if (seen[leg] == stamp || !arc.Allows(player, directions, records)) continue;
                            int hop = state == start ? arc.To : firstHop[state];
                            if (leg == target * 2 + 1)
                            {
                                next = hop;
                                return true;
                            }
                            seen[leg] = stamp;
                            firstHop[leg] = hop;
                            queue[write++] = leg;
                        }
                    }
                    return false;
                }
                finally { searching = false; }
            }
        }
    }
}
