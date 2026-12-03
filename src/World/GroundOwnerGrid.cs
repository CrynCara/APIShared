using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using APIShared.Presentation;

namespace APIShared
{
    // One breadth-first pass for all radii. FIFO order resolves all competing
    // owners of a tile before that tile can propagate to the next distance.
    internal sealed class GroundOwnerGrid
    {
        internal const byte Tie = 15;
        private readonly byte[] cells;
        private readonly bool[] playable;
        private readonly int[] queue;
        private int head, tail;

        internal GroundOwnerGrid(int width, int height, int radius, int[] queue = null)
        {
            Width = width;
            Height = height;
            Radius = radius;
            cells = new byte[width * height];
            playable = new bool[cells.Length];
            this.queue = queue ?? new int[cells.Length];
        }

        internal int Width { get; }
        internal int Height { get; }
        internal int Radius { get; }

        internal void SetPlayableTile(int x, int y, int owner)
        {
            int index = y * Width + x;
            playable[index] = true;
            if (owner == 0) return;
            if (cells[index] == 0) queue[tail++] = index;
            cells[index] = (byte)owner;
        }

        internal bool Step(int budget)
        {
            int end = head + budget;
            while (head < tail && head < end)
            {
                int index = queue[head++];
                int distance = (cells[index] >> 4) + 1;
                if (distance > Radius) continue;

                int x = index % Width, y = index / Width;
                int owner = cells[index] & 15;
                int assignment = (distance << 4) | owner;
                int minX = Math.Max(0, x - 1), maxX = Math.Min(Width - 1, x + 1);
                int minY = Math.Max(0, y - 1), maxY = Math.Min(Height - 1, y + 1);
                for (int ny = minY; ny <= maxY; ny++)
                {
                    for (int nx = minX; nx <= maxX; nx++)
                    {
                        int neighbour = ny * Width + nx;
                        int old = cells[neighbour];
                        if (old == 0)
                        {
                            cells[neighbour] = (byte)assignment;
                            queue[tail++] = neighbour;
                        }
                        else if ((old >> 4) == distance && (old & 15) != owner)
                            cells[neighbour] = (byte)((distance << 4) | Tie);
                    }
                }
            }
            return head == tail;
        }

        internal GroundOwnerMap.Table Complete() => new GroundOwnerMap.Table(cells, playable, Width, Height, Radius);
    }

    internal enum GroundOwnerRead { Ready, Busy, Unavailable }

    internal interface IGroundOwnerSource
    {
        GroundOwnerRead TryBegin(out int width, out int height);
        GroundOwnerRead TryReadRows(int firstRow, int endRow, Action<int, int, int> copyTile);
        GroundOwnerRead Validate();
    }

    internal sealed class GroundOwnerSweep
    {
        private readonly IGroundOwnerSource source;
        private readonly Action<int, int, int> copyTile;
        private readonly List<GroundOwnerMap> requests = new List<GroundOwnerMap>();
        private GroundOwnerMap.Table published;
        private GroundOwnerGrid grid;
        private int[] frontier;
        private int row;
        private bool computed;

        internal GroundOwnerSweep(IGroundOwnerSource source)
        {
            this.source = source;
            copyTile = (x, y, owner) => grid.SetPlayableTile(x, y, owner);
        }

        internal int Demand => requests.Count;
        internal bool Scanning => grid != null;

        internal GroundOwnerMap Acquire(int radius, Action<GroundOwnerMap> release)
        {
            var map = new GroundOwnerMap(radius, release);
            requests.Add(map);
            if (published != null && radius <= published.Radius) map.Publish(published);
            return map;
        }

        internal void Release(GroundOwnerMap map)
        {
            requests.Remove(map);
            map.Publish(null);
            if (requests.Count == 0) Invalidate();
        }

        internal void Invalidate()
        {
            grid = null;
            frontier = null;
            published = null;
            foreach (var request in requests) request.Publish(null);
        }

        // All callers serialize via the scheduler. No method waits for the engine monitor.
        internal GroundOwnerRead Step(int rows, int cells)
        {
            if (grid == null)
            {
                var begin = source.TryBegin(out int width, out int height);
                if (begin != GroundOwnerRead.Ready)
                {
                    if (begin == GroundOwnerRead.Unavailable) Invalidate();
                    return begin;
                }
                int radius = 0;
                foreach (var request in requests) radius = Math.Max(radius, request.Radius);
                // Only the cell values are published. Reuse the private search queue across refreshes.
                if (frontier == null || frontier.Length < width * height) frontier = new int[width * height];
                grid = new GroundOwnerGrid(width, height, radius, frontier);
                row = 0;
                computed = false;
            }

            GroundOwnerRead status;
            if (row < grid.Height)
            {
                int end = Math.Min(grid.Height, row + rows);
                status = source.TryReadRows(row, end, copyTile);
                if (status == GroundOwnerRead.Ready) row = end;
                else if (status == GroundOwnerRead.Unavailable) Invalidate();
                return status;
            }

            status = source.Validate();
            if (status != GroundOwnerRead.Ready)
            {
                if (status == GroundOwnerRead.Unavailable) Invalidate();
                return status;
            }
            if (!computed) computed = grid.Step(cells);
            if (!computed) return GroundOwnerRead.Ready;

            status = source.Validate();
            if (status != GroundOwnerRead.Ready)
            {
                if (status == GroundOwnerRead.Unavailable) Invalidate();
                return status;
            }
            published = grid.Complete();
            grid = null;
            foreach (var request in requests)
                if (request.Radius <= published.Radius) request.Publish(published);
            return GroundOwnerRead.Ready;
        }
    }

    internal sealed class GroundOwnerScheduler
    {
        internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
        internal const int RowsPerFrame = 8;
        internal const int CellsPerFrame = 8192;

        private readonly object gate = new object();
        private readonly GroundOwnerSweep sweep;
        private readonly Func<TimeSpan> clock;
        private IUiFrameWorkRegistration work;
        private TimeSpan earliest;
        private bool mission;
        private int dirty, needed;

        internal GroundOwnerScheduler(GroundOwnerSweep sweep, Func<TimeSpan> clock = null)
        {
            this.sweep = sweep;
            if (clock == null)
            {
                var elapsed = Stopwatch.StartNew();
                clock = () => elapsed.Elapsed;
            }
            this.clock = clock;
        }

        internal bool HasDemand => Volatile.Read(ref needed) != 0;

        internal void Attach(IUiFrameWorkRegistration registration) => work = registration;

        internal GroundOwnerMap Acquire(int radius)
        {
            lock (gate)
            {
                var map = sweep.Acquire(radius, Release);
                Volatile.Write(ref needed, 1);
                if (!map.IsReady) MarkDirty();
                return map;
            }
        }

        private void Release(GroundOwnerMap map)
        {
            lock (gate)
            {
                sweep.Release(map);
                if (sweep.Demand != 0) return;
                Volatile.Write(ref needed, 0);
                earliest = TimeSpan.Zero;
                Interlocked.Exchange(ref dirty, 0);
                Stop();
            }
        }

        // Event publishers may hold the game monitor. Do not enter the sweep gate here.
        internal void MarkDirty()
        {
            if (HasDemand && Interlocked.Exchange(ref dirty, 1) == 0) work?.Request();
        }

        internal void Boundary(bool start)
        {
            lock (gate)
            {
                mission = start;
                sweep.Invalidate();
                earliest = TimeSpan.Zero;
                Interlocked.Exchange(ref dirty, start && sweep.Demand != 0 ? 1 : 0);
                Stop();
                if (start && sweep.Demand != 0) work.Request();
            }
        }

        internal void Tick()
        {
            lock (gate)
            {
                if (!mission || sweep.Demand == 0)
                {
                    Interlocked.Exchange(ref dirty, 0);
                    Stop();
                    return;
                }

                if (!sweep.Scanning)
                {
                    if (Volatile.Read(ref dirty) == 0) return;
                    TimeSpan remaining = earliest - clock();
                    if (remaining > TimeSpan.Zero)
                    {
                        work.RequestAfter(remaining);
                        return;
                    }
                    Interlocked.Exchange(ref dirty, 0);
                }

                var result = sweep.Step(RowsPerFrame, CellsPerFrame);
                if (result == GroundOwnerRead.Busy)
                {
                    if (!sweep.Scanning) Interlocked.Exchange(ref dirty, 1);
                    work.SetContinuous(true);
                    return;
                }

                work.SetContinuous(sweep.Scanning);
                if (sweep.Scanning) return;

                earliest = clock() + MinInterval;
                if (result == GroundOwnerRead.Unavailable) Interlocked.Exchange(ref dirty, 1);
                if (Volatile.Read(ref dirty) != 0) work.RequestAfter(MinInterval);
            }
        }

        private void Stop()
        {
            work?.SetContinuous(false);
            work?.CancelPending();
        }
    }
}
