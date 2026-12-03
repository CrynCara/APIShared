using System;
using System.Collections.Generic;
using System.Threading;

namespace APIShared.Presentation
{
    /// <summary>
    /// Nearest-owner assignment for ground tiles, computed from building tiles away from paint. Unity-free so
    /// Core.Tests compiles it. A tile takes the owner of the nearest source tile within the radius, measured as
    /// max(|dx|, |dy|). Sources of different owners at the same smallest distance leave the tile unassigned (0).
    /// </summary>
    /// <remarks>Only edge tiles of each owner's area spread: for a tile outside the area, every nearest source has a
    /// king-move neighbour one step closer that is not a source of that owner, so interior tiles are never nearest and
    /// skipping them changes no distance and no tie. This bounds the work by the length of building outlines.</remarks>
    internal sealed class GroundOwnerGrid
    {
        private const byte Tie = 255;
        private readonly List<int> sources = new List<int>();
        private byte[] distance, sourceOwners;

        internal GroundOwnerGrid(int width, int height, int radius)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (radius < 1 || radius > GroundOwnerMap.MaxRadius) throw new ArgumentOutOfRangeException(nameof(radius));
            Width = width;
            Height = height;
            Radius = radius;
        }

        internal int Width { get; }
        internal int Height { get; }
        internal int Radius { get; }
        internal int SourceCount => sources.Count;

        internal void Clear() => sources.Clear();

        /// <summary>Records a tile occupied by a building of a one-based player (1..8). Other owners are ignored.</summary>
        internal void AddSource(int x, int y, int owner)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || owner < 1 || owner > 8) return;
            sources.Add((y * Width + x) << 4 | owner);
        }

        /// <summary>Owners per tile, row-major (index y * Width + x); 0 where no single nearest owner exists. Returns a new
        /// array (it is published); the work buffers are reused and the recorded sources are cleared.</summary>
        internal byte[] Compute()
        {
            int count = Width * Height;
            if (distance == null) { distance = new byte[count]; sourceOwners = new byte[count]; }
            else Array.Clear(sourceOwners, 0, count);
            var owners = new byte[count];
            for (int i = 0; i < count; i++) distance[i] = byte.MaxValue;

            // Pass 1: every source tile carries its own owner at distance 0.
            foreach (int packed in sources)
            {
                int index = packed >> 4;
                byte owner = (byte)(packed & 15);
                sourceOwners[index] = owner;
                distance[index] = 0;
                owners[index] = owner;
            }

            // Pass 2: spread from edge tiles only (see remarks).
            int r = Radius;
            foreach (int packed in sources)
            {
                int index = packed >> 4, owner = packed & 15;
                if (sourceOwners[index] != owner) continue; // duplicate entry for a cell, the last owner won pass 1
                int sx = index % Width, sy = index / Width;
                if (IsInterior(sx, sy, owner)) continue;
                int minY = Math.Max(0, sy - r), maxY = Math.Min(Height - 1, sy + r);
                int minX = Math.Max(0, sx - r), maxX = Math.Min(Width - 1, sx + r);
                for (int y = minY; y <= maxY; y++)
                {
                    int dy = Math.Abs(y - sy), row = y * Width;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int d = Math.Max(Math.Abs(x - sx), dy), i = row + x;
                        if (d < distance[i]) { distance[i] = (byte)d; owners[i] = (byte)owner; }
                        else if (d == distance[i] && owners[i] != owner) owners[i] = Tie;
                    }
                }
            }
            for (int i = 0; i < count; i++)
                if (owners[i] == Tie) owners[i] = 0;
            sources.Clear();
            return owners;
        }

        // Interior: every in-map king-move neighbour is a source of the same owner.
        private bool IsInterior(int x, int y, int owner)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)Height) continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((dx == 0 && dy == 0) || (uint)nx >= (uint)Width) continue;
                    if (sourceOwners[ny * Width + nx] != owner) return false;
                }
            }
            return true;
        }
    }

    /// <summary>What the sweep reads from the game (test seam). Called on the Unity main thread only.</summary>
    internal interface IGroundOwnerSource
    {
        /// <summary>Non-null once reads can never succeed in this process (for example an unsupported game build).</summary>
        string PermanentFailure { get; }
        /// <summary>Map dimensions and an opaque world identity; false while no mission world is readable.</summary>
        bool TryBegin(out long worldId, out int width, out int height);
        /// <summary>Reports every building-occupied tile in rows [firstRow, endRow) through <paramref name="add"/>
        /// (x, y, one-based owner). False when the world is gone or no longer <paramref name="worldId"/>.</summary>
        bool TryReadRows(long worldId, int firstRow, int endRow, Action<int, int, int> add);
    }

    /// <summary>
    /// Builds the shared ground owner maps in row slices: one scan feeds every requested radius, the result is
    /// published atomically when the scan completes, and the previous result stays readable meanwhile. A world
    /// change during a scan abandons it. <see cref="Invalidate"/> may run on any thread; everything else on Unity.
    /// </summary>
    internal sealed class GroundOwnerSweep
    {
        private readonly IGroundOwnerSource source;
        private readonly object gate = new object();
        private readonly SortedDictionary<int, GroundOwnerMap> maps = new SortedDictionary<int, GroundOwnerMap>();
        private readonly Dictionary<int, GroundOwnerGrid> grids = new Dictionary<int, GroundOwnerGrid>();
        private readonly Action<int, int, int> add;
        private long generation, scanGeneration;
        private long worldId;
        private int width, height, nextRow = -1;

        internal GroundOwnerSweep(IGroundOwnerSource source)
        {
            this.source = source ?? throw new ArgumentNullException(nameof(source));
            add = (x, y, owner) => { foreach (GroundOwnerGrid grid in grids.Values) grid.AddSource(x, y, owner); };
        }

        internal int MapCount { get { lock (gate) return maps.Count; } }
        internal bool Scanning => nextRow >= 0;
        internal string PermanentFailure => source.PermanentFailure;

        /// <summary>The shared map for a radius (1..<see cref="GroundOwnerMap.MaxRadius"/>), created on first request.</summary>
        internal GroundOwnerMap Map(int radius)
        {
            if (radius < 1 || radius > GroundOwnerMap.MaxRadius) throw new ArgumentOutOfRangeException(nameof(radius));
            lock (gate)
            {
                if (!maps.TryGetValue(radius, out GroundOwnerMap map))
                {
                    maps[radius] = map = new GroundOwnerMap(radius);
                    Interlocked.Increment(ref generation); // a running scan did not feed the new radius
                }
                return map;
            }
        }

        /// <summary>Any thread (mission start or end): clears every published table at once and abandons a running
        /// scan, so no lookup sees owners of the previous world and no stale scan is published later.</summary>
        internal void Invalidate()
        {
            lock (gate)
            {
                Interlocked.Increment(ref generation);
                foreach (GroundOwnerMap map in maps.Values) map.Publish(null, 0, 0);
            }
        }

        /// <summary>Reads up to <paramref name="rows"/> rows. Returns true when this call completed a scan and
        /// published it; false while scanning, idle without maps, without a readable world or after an abandoned scan.</summary>
        internal bool Step(int rows)
        {
            if (rows <= 0) return false;
            if (nextRow >= 0 && Interlocked.Read(ref generation) != scanGeneration) nextRow = -1;
            if (nextRow < 0 && !Begin()) return false;
            int end = Math.Min(height, nextRow + rows);
            if (!source.TryReadRows(worldId, nextRow, end, add))
            {
                nextRow = -1;
                return false;
            }
            nextRow = end;
            if (nextRow < height) return false;
            nextRow = -1;
            lock (gate)
            {
                if (Interlocked.Read(ref generation) != scanGeneration) return false;
                foreach (KeyValuePair<int, GroundOwnerMap> entry in maps)
                    entry.Value.Publish(grids[entry.Key].Compute(), width, height);
            }
            return true;
        }

        private bool Begin()
        {
            long current = Interlocked.Read(ref generation);
            if (MapCount == 0 || !source.TryBegin(out worldId, out width, out height) || width <= 0 || height <= 0) return false;
            lock (gate)
            {
                if (maps.Count == 0) return false;
                foreach (int radius in maps.Keys)
                    if (!grids.TryGetValue(radius, out GroundOwnerGrid grid) || grid.Width != width || grid.Height != height)
                        grids[radius] = new GroundOwnerGrid(width, height, radius);
                    else grid.Clear();
            }
            scanGeneration = current;
            nextRow = 0;
            return true;
        }
    }

    /// <summary>
    /// The sweep's frame scheduling, apart from the game (Core-testable). A scan starts after <see cref="MarkDirty"/>
    /// (building events, a new radius, mission start), runs one slice per rendered frame until complete and then goes
    /// dormant. Changes during a scan queue one more scan, no sooner than <see cref="MinInterval"/> after the previous
    /// one. Outside a mission nothing runs. Event methods may be called on any thread; <see cref="Tick"/> on Unity.
    /// </summary>
    internal sealed class GroundOwnerScheduler
    {
        internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
        internal static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);
        // A scan reads at most this many map rows per rendered frame.
        internal const int RowsPerFrame = 25;

        private readonly GroundOwnerSweep sweep;
        private readonly Action<string> warn;
        private IUiFrameWorkRegistration work;
        private int dirty, warned;
        // -1 unknown (maps requested before the lifecycle reported a mission), 0 no mission, 1 mission loaded.
        private int mission = -1;

        internal GroundOwnerScheduler(GroundOwnerSweep sweep, Action<string> warn)
        {
            this.sweep = sweep ?? throw new ArgumentNullException(nameof(sweep));
            this.warn = warn;
        }

        internal GroundOwnerSweep Sweep => sweep;

        /// <summary>Binds the before-render registration once it exists.</summary>
        internal void Attach(IUiFrameWorkRegistration registration) => work = registration;

        internal void MarkDirty()
        {
            if (Interlocked.Exchange(ref dirty, 1) == 0) work?.Request();
        }

        /// <summary>Mission start (scan the new world) or end (clear only; menus run nothing).</summary>
        internal void Boundary(bool start)
        {
            Interlocked.Exchange(ref mission, start ? 1 : 0);
            sweep.Invalidate();
            Interlocked.Exchange(ref dirty, start ? 1 : 0);
            work?.Request();
        }

        internal void Tick()
        {
            if (work == null) return;
            if (Volatile.Read(ref mission) == 0 || sweep.PermanentFailure != null)
            {
                Interlocked.Exchange(ref dirty, 0);
                work.SetContinuous(false);
                if (sweep.PermanentFailure != null && Interlocked.Exchange(ref warned, 1) == 0)
                    warn?.Invoke("Ground owner maps unavailable, ground stays vanilla: " + sweep.PermanentFailure);
                return;
            }
            bool wasScanning = sweep.Scanning;
            if (!wasScanning && Interlocked.Exchange(ref dirty, 0) == 0) { work.SetContinuous(false); return; }
            if (sweep.Step(RowsPerFrame))
            {
                Interlocked.CompareExchange(ref mission, 1, -1); // a readable world means a mission is loaded
                work.SetContinuous(false);
                if (Volatile.Read(ref dirty) != 0) work.RequestAfter(MinInterval);
                return;
            }
            if (sweep.Scanning) { work.SetContinuous(true); return; }
            work.SetContinuous(false);
            if (wasScanning)
            {
                // Abandoned mid-scan (world change or invalidation): start over on the next frame.
                Interlocked.Exchange(ref dirty, 1);
                work.Request();
                return;
            }
            // No maps or no readable world. Inside a mission the world becomes readable shortly: look again. With an
            // unknown state (requested outside a mission) wait for the next mission start.
            if (sweep.MapCount > 0 && Interlocked.CompareExchange(ref mission, 0, -1) == 1)
            {
                Interlocked.Exchange(ref dirty, 1);
                work.RequestAfter(Retry);
            }
        }
    }
}
