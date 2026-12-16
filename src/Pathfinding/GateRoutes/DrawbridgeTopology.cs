using System;
using System.Collections.Generic;

namespace APIShared.Pathfinding
{
    // Direction byte layout of the native edge grid (RVA 0x51890D0, FBCB9319), taken from
    // the flood in 0xE49D0: bit -> neighbour offset. Opposite direction = (d + 4) % 8.
    /// <summary>Native eight-neighbour direction encoding for tile topology.</summary>
    public static class PathTileDirections
    {
        private static readonly int[] XOffsets = { 0, 1, 1, 1, 0, -1, -1, -1 };
        private static readonly int[] YOffsets = { -1, -1, 0, 1, 1, 1, 0, -1 };
        private static readonly byte[] Masks = { 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80 };
        /// <summary>X offsets in native packed direction order.</summary>
        public static ReadOnlySpan<int> Dx => XOffsets;
        /// <summary>Y offsets in native packed direction order.</summary>
        public static ReadOnlySpan<int> Dy => YOffsets;
        /// <summary>Direction masks in native packed direction order.</summary>
        public static ReadOnlySpan<byte> Bit => Masks;
        /// <summary>Whether the two adjacent tiles have reciprocal edges in this direction.</summary>
        public static bool IsReciprocal(byte from, byte to, int direction) =>
            (uint)direction < 8 && (from & Masks[direction]) != 0 && (to & Masks[Opposite(direction)]) != 0;
        /// <summary>Returns the direction across the same edge from the other tile.</summary>
        public static int Opposite(int direction) => (direction + 4) & 7;
        /// <summary>Returns the direction of a neighbour offset or minus one for a different offset.</summary>
        public static int FromDelta(int dx, int dy)
        {
            for (int d = 0; d < 8; d++) if (Dx[d] == dx && Dy[d] == dy) return d;
            return -1;
        }
    }

    // Abstraction over the packed tile grids, so the closure is testable without the game.
    /// <summary>Caller-owned view of native-format tile directions and tile coordinates.</summary>
    public interface IPathDirectionGrid
    {
        /// <summary>Reads a tile's current direction mask.</summary>
        byte GetDirections(int tile);
        /// <summary>Writes a tile's direction mask in the caller's synchronized topology scope.</summary>
        void SetDirections(int tile, byte value);
        /// <summary>Resolves a packed tile to map coordinates.</summary>
        bool TryGetCoordinates(int tile, out int x, out int y);
        /// <summary>Resolves map coordinates to a packed tile.</summary>
        bool TryGetTile(int x, int y, out int tile);
    }

    // Remembers the first original value of every edited direction byte and restores
    // exactly those bytes. Nothing else may write the grid inside a closure window
    // (audited callers of 0xC4BF0 only read directions between closing and restoring).
    /// <summary>Records the first mask of each edited tile. Use with one grid under a topology scope excluding concurrent edits.</summary>
    public sealed class PathDirectionJournal
    {
        private readonly int[] stamp;
        private readonly byte[] original;
        private readonly List<int> touched = new List<int>(256);
        private int generation = 1;
        /// <summary>Records the first mask of each edited tile. Use with one grid under a topology scope excluding concurrent edits.</summary>
        public PathDirectionJournal(int capacity) { stamp = new int[capacity]; original = new byte[capacity]; }
        /// <summary>Number of tiles with saved masks.</summary>
        public int Count => touched.Count;
        /// <summary>Updates a mask while retaining the first original mask for this tile.</summary>
        public void Write(IPathDirectionGrid grid, int tile, byte value)
        {
            if ((uint)tile >= (uint)stamp.Length) throw new ArgumentOutOfRangeException(nameof(tile));
            if (stamp[tile] != generation) { stamp[tile] = generation; original[tile] = grid.GetDirections(tile); touched.Add(tile); }
            grid.SetDirections(tile, value);
        }
        /// <summary>Restores the saved masks in reverse edit order and resets the journal.</summary>
        public void Restore(IPathDirectionGrid grid)
        {
            for (int i = touched.Count - 1; i >= 0; i--) grid.SetDirections(touched[i], original[touched[i]]);
            touched.Clear();
            if (++generation == int.MaxValue) { Array.Clear(stamp, 0, stamp.Length); generation = 1; }
        }
    }

    /// <summary>Directed edge joining two tiles across a bridge or gate footprint.</summary>
    public readonly struct BridgeGroundCrossing
    {
        /// <summary>Directed edge joining two tiles across a bridge or gate footprint.</summary>
        public BridgeGroundCrossing(int from, int to)
        {
            From = from;
            To = to;
        }

        /// <summary>Packed tile at the start of the crossing.</summary>
        public int From { get; }
        /// <summary>Packed tile at the end of the crossing.</summary>
        public int To { get; }
        /// <summary>Returns the same crossing in reverse direction.</summary>
        public BridgeGroundCrossing Reverse() => new BridgeGroundCrossing(To, From);
    }

    /// <summary>Shared bridge-deck and gate-aperture topology operations. The caller owns geometry predicates and synchronization.</summary>
    public static class DrawbridgeTopology
    {
        private static readonly int[] SideOffsets = { 0, 1, -1 };

        // Emulates the connectivity of a raised deck: every edge between a deck cell and a
        // non-deck neighbour is removed in both directions. Edges between deck cells stay,
        // so the deck forms its own island instead of component zero.
        /// <summary>Cuts the deck boundary in both directions while retaining its internal edges.</summary>
        public static int CutDeck(IPathDirectionGrid grid, IReadOnlyList<int> deck, Func<int, bool> isDeck, PathDirectionJournal journal)
        {
            int removed = 0;
            for (int i = 0; i < deck.Count; i++)
            {
                int cell = deck[i];
                if (!grid.TryGetCoordinates(cell, out int x, out int y)) continue;
                for (int d = 0; d < 8; d++)
                {
                    if (!grid.TryGetTile(x + PathTileDirections.Dx[d], y + PathTileDirections.Dy[d], out int neighbour) || isDeck(neighbour)) continue;
                    byte own = grid.GetDirections(cell);
                    if ((own & PathTileDirections.Bit[d]) != 0) { journal.Write(grid, cell, (byte)(own & ~PathTileDirections.Bit[d])); removed++; }
                    int back = PathTileDirections.Opposite(d);
                    byte other = grid.GetDirections(neighbour);
                    if ((other & PathTileDirections.Bit[back]) != 0) { journal.Write(grid, neighbour, (byte)(other & ~PathTileDirections.Bit[back])); removed++; }
                }
            }
            return removed;
        }

        // Re-adds the gate aperture edge between the deck tile in front of the gate and the
        // gate's own edge tile, with the values Vanilla computes for an open gate. The deck
        // island thereby joins the gate corridor component.
        /// <summary>Restores the requested directed links between adjacent tiles.</summary>
        public static int Link(IPathDirectionGrid grid, int outside, int inside, bool outsideToInside, bool insideToOutside, PathDirectionJournal journal)
        {
            if (!grid.TryGetCoordinates(outside, out int ox, out int oy) || !grid.TryGetCoordinates(inside, out int ix, out int iy)) return 0;
            int d = PathTileDirections.FromDelta(ix - ox, iy - oy);
            if (d < 0) return 0;
            int added = 0;
            if (outsideToInside) { journal.Write(grid, outside, (byte)(grid.GetDirections(outside) | PathTileDirections.Bit[d])); added++; }
            if (insideToOutside) { journal.Write(grid, inside, (byte)(grid.GetDirections(inside) | PathTileDirections.Bit[PathTileDirections.Opposite(d)])); added++; }
            return added;
        }

        // From the tile in front of the gate, follow the passage axis away from the gate to the
        // first deck cell. A 5x5 drawbridge usually has an abutment row (footprint, no deck)
        // between gate and deck; then 'abutment' is that row's axis tile, otherwise -1.
        /// <summary>Finds the end of the deck near the given gate aperture and the optional abutment.</summary>
        public static bool FindNearDeck(IPathDirectionGrid grid, int outside, int inside, Func<int, bool> isDeck, Func<int, bool> onBridge,
            out int abutment, out int nearDeck, int maxSteps = 8)
        {
            abutment = nearDeck = -1;
            if (isDeck(outside)) { nearDeck = outside; return true; }
            if (!grid.TryGetCoordinates(outside, out int x, out int y) || !grid.TryGetCoordinates(inside, out int ix, out int iy)) return false;
            int dx = x - ix, dy = y - iy;
            if (Math.Abs(dx) + Math.Abs(dy) != 1) return false;
            int current = outside;
            for (int step = 0; step < maxSteps; step++)
            {
                if (!onBridge(current) || !grid.TryGetTile(x + dx, y + dy, out int next)) return false;
                if (isDeck(next)) { abutment = current; nearDeck = next; return true; }
                x += dx; y += dy; current = next;
            }
            return false;
        }

        // Follow live, reciprocal edges within the footprint and across its boundary.
        // An abutment can itself belong to a land region separated by the planning cut.
        /// <summary>Follows reciprocal live edges to collect distinct landing regions for the aperture.</summary>
        public static bool CollectLandingRegions(IPathDirectionGrid grid, int outside, int inside, int corridor,
            Func<int, bool> onBridge, Func<int, bool> isDeck,
            Func<int, bool> otherConnection, Func<int, int> component, Span<int> footprint, Span<int> regions)
        {
            if (footprint.IsEmpty) return false;
            int count = 1, regionCount = 0;
            bool reachedDeck = false;
            footprint[0] = outside;
            for (int index = 0; index < count; index++)
            {
                int tile = footprint[index];
                reachedDeck |= isDeck(tile);
                if (!grid.TryGetCoordinates(tile, out int x, out int y)) return false;
                byte directions = grid.GetDirections(tile);
                for (int d = 0; d < 8; d++)
                {
                    if ((directions & PathTileDirections.Bit[d]) == 0 ||
                        !grid.TryGetTile(x + PathTileDirections.Dx[d], y + PathTileDirections.Dy[d], out int next) ||
                        footprint.Slice(0, count).IndexOf(next) >= 0 ||
                        (grid.GetDirections(next) & PathTileDirections.Bit[PathTileDirections.Opposite(d)]) == 0) continue;

                    int region = component(next);
                    if (region == 0) continue;
                    if (onBridge(next))
                    {
                        if (count == footprint.Length) return false;
                        footprint[count++] = next;
                    }
                    else if (otherConnection(next))
                    {
                        // A different bridge or gate requires its own access decision.
                        if (next != inside) return false;
                        continue;
                    }

                    if (region == corridor || regions.Slice(0, regionCount).IndexOf(region) >= 0) continue;
                    if (regionCount == regions.Length) return false;
                    regions[regionCount++] = region;
                }
            }
            return reachedDeck;
        }

        // The ordinary flood temporarily closes even a gate without a native portal.
        // Each live aperture can expose one distinct crossing after the gate reopens.
        /// <summary>Reads a reciprocal open gate aperture between different positive components.</summary>
        public static bool TryGetApertureCrossing(IPathDirectionGrid grid, int outside, int inside,
            Func<int, int> component, out BridgeGroundCrossing crossing)
        {
            crossing = default;
            if (!grid.TryGetCoordinates(outside, out int x, out int y) ||
                !grid.TryGetCoordinates(inside, out int ix, out int iy)) return false;
            int direction = PathTileDirections.FromDelta(ix - x, iy - y);
            if (direction < 0 || !PathTileDirections.IsReciprocal(
                grid.GetDirections(outside), grid.GetDirections(inside), direction)) return false;
            int first = component(outside), second = component(inside);
            if (first <= 0 || second <= 0 || first == second) return false;
            crossing = new BridgeGroundCrossing(outside, inside);
            return true;
        }

        // Keep the witness tile pair for every traversable cut edge, including the
        // abutment edge within the footprint. A land or support region need not be
        // unique on a rim, so stop only at the physical size of the bridge.
        /// <summary>Collects directed footprint boundary crossings into caller-provided storage.</summary>
        public static int CollectGroundCrossings(IPathDirectionGrid grid, int outside,
            Func<int, bool> onBridge, Func<int, bool> isDeck, Func<int, bool> otherConnection,
            Func<int, int> component, Span<int> footprint, Span<BridgeGroundCrossing> crossings)
        {
            if (footprint.IsEmpty) return 0;
            int count = 1, crossingCount = 0;
            footprint[0] = outside;
            for (int index = 0; index < count; index++)
            {
                int tile = footprint[index];
                int region = component(tile);
                if (region <= 0 || !grid.TryGetCoordinates(tile, out int x, out int y)) return 0;
                bool deck = isDeck(tile);
                byte edges = grid.GetDirections(tile);
                for (int d = 0; d < PathTileDirections.Bit.Length; d++)
                {
                    if ((edges & PathTileDirections.Bit[d]) == 0 ||
                        !grid.TryGetTile(x + PathTileDirections.Dx[d], y + PathTileDirections.Dy[d], out int next) ||
                        (grid.GetDirections(next) & PathTileDirections.Bit[PathTileDirections.Opposite(d)]) == 0) continue;
                    int nextRegion = component(next);
                    if (nextRegion <= 0) continue;
                    bool onFootprint = onBridge(next);
                    if (onFootprint)
                    {
                        if (footprint.Slice(0, count).IndexOf(next) < 0)
                        {
                            if (count == footprint.Length) return 0;
                            footprint[count++] = next;
                        }
                        if (tile >= next) continue;
                    }
                    else if (otherConnection(next)) continue;

                    if (region == nextRegion || (!deck && !isDeck(next))) continue;
                    if (crossingCount == crossings.Length) return 0;
                    crossings[crossingCount++] = new BridgeGroundCrossing(tile, next);
                }
            }
            return crossingCount;
        }

        /// <summary>Fits two landing-region collections in the native portal's three region fields.</summary>
        public static bool TryFitPortalRegions(ReadOnlySpan<int> first, ReadOnlySpan<int> second, int corridor,
            out int a, out int b, out int c)
        {
            foreach (int entry in first)
            {
                if (entry <= 0) continue;
                foreach (int exit in second)
                {
                    if (exit <= 0) continue;
                    int extra = 0;
                    if (CollectExtraRegion(first, entry, exit, corridor, ref extra) &&
                        CollectExtraRegion(second, entry, exit, corridor, ref extra) &&
                        (extra == 0 || corridor == entry || corridor == exit))
                    {
                        a = entry;
                        b = exit;
                        c = extra == 0 ? corridor : extra;
                        return true;
                    }
                }
            }
            a = b = c = 0;
            return false;
        }

        private static bool CollectExtraRegion(ReadOnlySpan<int> regions, int a, int b, int c, ref int extra)
        {
            foreach (int region in regions)
            {
                if (region == 0 || region == a || region == b || region == c) continue;
                if (extra != 0 && extra != region) return false;
                extra = region;
            }
            return true;
        }

        // Landing tiles beyond the far end of the bridge footprint, centre first. The walk starts
        // in front of the gate and follows the gate passage axis away from the gate.
        /// <summary>Finds a distinct landing region on or next to the bridge footprint.</summary>
        public static int FindLanding(IPathDirectionGrid grid, int outside, int inside, Func<int, bool> onBridge, Func<int, int> component, int maxDeckLength = 8) =>
            FindLanding(grid, outside, inside, onBridge, component, out _, maxDeckLength);

        /// <summary>Finds a distinct landing region on or next to the bridge footprint.</summary>
        public static int FindLanding(IPathDirectionGrid grid, int outside, int inside, Func<int, bool> onBridge, Func<int, int> component, out int landingTile, int maxDeckLength = 8)
        {
            landingTile = -1;
            if (!grid.TryGetCoordinates(outside, out int x, out int y) || !grid.TryGetCoordinates(inside, out int ix, out int iy)) return 0;
            int dx = x - ix, dy = y - iy;
            if (Math.Abs(dx) + Math.Abs(dy) != 1) return 0;
            for (int step = 0; step < maxDeckLength; step++)
            {
                int nx = x + dx, ny = y + dy;
                if (!grid.TryGetTile(nx, ny, out int next)) return 0;
                if (onBridge(next)) { x = nx; y = ny; continue; }
                foreach (int side in SideOffsets)
                    if (grid.TryGetTile(nx + side * dy, ny + side * dx, out int landing) && !onBridge(landing))
                    {
                        int value = component(landing);
                        if (value > 0) { landingTile = landing; return value; }
                    }
                return 0;
            }
            return 0;
        }
    }
}
