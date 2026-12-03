using System;
using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class GroundOwnerMapTests
    {
        private static byte[] Compute(int width, int height, int radius, params (int x, int y, int owner)[] sources)
        {
            var grid = new GroundOwnerGrid(width, height, radius);
            foreach (var s in sources) grid.AddSource(s.x, s.y, s.owner);
            return grid.Compute();
        }

        [TestMethod]
        public void NearestOwnerWithinRadiusUsesChebyshevDistance()
        {
            byte[] owners = Compute(20, 20, 3, (10, 10, 2));
            Assert.AreEqual(2, owners[10 * 20 + 13], "3 tiles east is inside radius 3.");
            Assert.AreEqual(2, owners[13 * 20 + 13], "The diagonal corner counts as distance 3.");
            Assert.AreEqual(0, owners[10 * 20 + 14], "4 tiles east is outside radius 3.");
            Assert.AreEqual(2, owners[10 * 20 + 10], "The source tile itself carries its owner.");
        }

        [TestMethod]
        public void CloserOwnerWins()
        {
            byte[] owners = Compute(20, 1, 5, (2, 0, 1), (9, 0, 4));
            Assert.AreEqual(1, owners[5], "Distance 3 to player 1 beats distance 4 to player 4.");
            Assert.AreEqual(4, owners[6], "Distance 3 to player 4 beats distance 4 to player 1.");
        }

        [TestMethod]
        public void EqualDistanceToDifferentOwnersLeavesTileUnassigned()
        {
            byte[] owners = Compute(20, 1, 5, (2, 0, 1), (8, 0, 4));
            Assert.AreEqual(0, owners[5], "Distance 3 to both players is a tie.");
            Assert.AreEqual(1, owners[4]);
            Assert.AreEqual(4, owners[6]);
        }

        [TestMethod]
        public void EqualDistanceToTheSameOwnerIsNoTie()
        {
            byte[] owners = Compute(20, 1, 5, (2, 0, 3), (8, 0, 3));
            Assert.AreEqual(3, owners[5]);
        }

        [TestMethod]
        public void SourcesNearTheMapEdgeAreClamped()
        {
            byte[] owners = Compute(4, 4, 10, (0, 0, 1), (3, 3, 2));
            Assert.AreEqual(1, owners[0 * 4 + 1]);
            Assert.AreEqual(2, owners[3 * 4 + 2]);
            Assert.AreEqual(0, owners[0 * 4 + 3], "(3,0) is distance 3 from both corners.");
        }

        [TestMethod]
        public void InvalidSourcesAreIgnored()
        {
            byte[] owners = Compute(5, 5, 2, (-1, 0, 1), (5, 0, 1), (2, 2, 0), (2, 2, 9));
            CollectionAssert.AreEqual(new byte[25], owners);
        }

        [TestMethod]
        public void RadiusOutsideOneToTenIsRejected()
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new GroundOwnerGrid(5, 5, 0));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new GroundOwnerGrid(5, 5, GroundOwnerMap.MaxRadius + 1));
        }

        private sealed class FakeSource : IGroundOwnerSource
        {
            public long World = 1;
            public bool Available = true;
            public string PermanentFailure { get; set; }
            public int Width = 10, Height = 10;
            public readonly Dictionary<(int x, int y), int> Buildings = new Dictionary<(int x, int y), int>();
            public readonly List<(int first, int end)> Reads = new List<(int first, int end)>();

            public bool TryBegin(out long worldId, out int width, out int height)
            {
                worldId = World; width = Width; height = Height;
                return Available;
            }

            public bool TryReadRows(long worldId, int firstRow, int endRow, Action<int, int, int> add)
            {
                if (!Available || worldId != World) return false;
                Reads.Add((firstRow, endRow));
                foreach (var b in Buildings)
                    if (b.Key.y >= firstRow && b.Key.y < endRow) add(b.Key.x, b.Key.y, b.Value);
                return true;
            }
        }

        private static int StepsUntilPublished(GroundOwnerSweep sweep, int rows, int limit = 100)
        {
            for (int i = 1; i <= limit; i++)
                if (sweep.Step(rows)) return i;
            return -1;
        }

        [TestMethod]
        public void SweepPublishesOnlyWhenTheScanIsComplete()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(2);
            Assert.IsFalse(map.IsReady);
            Assert.IsFalse(sweep.Step(4));
            Assert.IsFalse(sweep.Step(4));
            Assert.AreEqual(0, map.OwnerAt(6, 6), "Nothing is published before the last row.");
            Assert.IsTrue(sweep.Step(4));
            Assert.IsTrue(map.IsReady);
            Assert.AreEqual(2, map.OwnerAt(7, 7));
            Assert.AreEqual(0, map.OwnerAt(8, 5));
            CollectionAssert.AreEqual(new[] { (0, 4), (4, 8), (8, 10) }, source.Reads);
        }

        [TestMethod]
        public void OneScanFeedsEveryRadiusAndMapsAreShared()
        {
            var source = new FakeSource();
            source.Buildings[(0, 0)] = 1;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap near = sweep.Map(1), far = sweep.Map(4);
            Assert.AreSame(near, sweep.Map(1));
            Assert.AreEqual(1, StepsUntilPublished(sweep, 10));
            Assert.AreEqual(1, source.Reads.Count, "Both radii come from one read.");
            Assert.AreEqual(0, near.OwnerAt(2, 0));
            Assert.AreEqual(1, far.OwnerAt(4, 4));
        }

        [TestMethod]
        public void PreviousTableStaysReadableDuringTheNextScan()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(1);
            StepsUntilPublished(sweep, 10);
            long published = map.Version;
            source.Buildings[(5, 5)] = 3;
            Assert.IsFalse(sweep.Step(5));
            Assert.AreEqual(2, map.OwnerAt(5, 6), "The old table is kept until the new scan completes.");
            Assert.IsTrue(sweep.Step(5));
            Assert.AreEqual(3, map.OwnerAt(5, 6));
            Assert.IsTrue(map.Version > published);
        }

        [TestMethod]
        public void WorldChangeDuringAScanRestartsIt()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(1);
            Assert.IsFalse(sweep.Step(5));
            source.World = 2;
            Assert.IsFalse(sweep.Step(5), "The second half belongs to another world.");
            Assert.IsFalse(map.IsReady);
            Assert.AreEqual(2, StepsUntilPublished(sweep, 5), "A fresh scan of the new world.");
            Assert.AreEqual(2, map.OwnerAt(5, 6));
        }

        [TestMethod]
        public void UnreadableWorldPublishesNothing()
        {
            var source = new FakeSource { Available = false };
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(3);
            Assert.AreEqual(-1, StepsUntilPublished(sweep, 10, 5));
            Assert.IsFalse(map.IsReady);
        }

        [TestMethod]
        public void InvalidateClearsPublishedOwners()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(1);
            StepsUntilPublished(sweep, 10);
            Assert.IsTrue(map.IsReady);
            sweep.Invalidate();
            Assert.IsFalse(map.IsReady);
            Assert.AreEqual(0, map.OwnerAt(5, 5));
        }

        [TestMethod]
        public void NewRadiusDuringAScanRestartsSoItIsFed()
        {
            var source = new FakeSource();
            source.Buildings[(5, 8)] = 2;
            var sweep = new GroundOwnerSweep(source);
            sweep.Map(1);
            Assert.IsFalse(sweep.Step(5));
            GroundOwnerMap later = sweep.Map(2);
            Assert.AreEqual(2, StepsUntilPublished(sweep, 5));
            Assert.AreEqual(2, later.OwnerAt(5, 6), "Row 8 was read for the new radius too.");
        }

        [TestMethod]
        public void SweepWithoutMapsReadsNothing()
        {
            var source = new FakeSource();
            var sweep = new GroundOwnerSweep(source);
            Assert.IsFalse(sweep.Step(10));
            Assert.AreEqual(0, source.Reads.Count);
        }

        [TestMethod]
        public void OwnerAtOutsideTheTableIsZero()
        {
            var source = new FakeSource();
            source.Buildings[(0, 0)] = 1;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(1);
            StepsUntilPublished(sweep, 10);
            Assert.AreEqual(0, map.OwnerAt(-1, 0));
            Assert.AreEqual(0, map.OwnerAt(0, 10));
            Assert.AreEqual(0, map.OwnerAt(int.MaxValue, int.MinValue));
        }
        [TestMethod]
        public void EdgeOnlySpreadingMatchesBruteForce()
        {
            var random = new Random(4711);
            for (int round = 0; round < 40; round++)
            {
                int width = 30, height = 24, radius = 1 + random.Next(GroundOwnerMap.MaxRadius);
                var cells = new Dictionary<(int x, int y), int>();
                for (int b = 0; b < 6; b++)
                {
                    int owner = 1 + random.Next(4), bx = random.Next(width), by = random.Next(height);
                    int bw = 1 + random.Next(6), bh = 1 + random.Next(6);
                    for (int y = by; y < Math.Min(height, by + bh); y++)
                        for (int x = bx; x < Math.Min(width, bx + bw); x++) cells[(x, y)] = owner;
                }
                var grid = new GroundOwnerGrid(width, height, radius);
                foreach (var c in cells) grid.AddSource(c.Key.x, c.Key.y, c.Value);
                byte[] fast = grid.Compute();
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int best = int.MaxValue, owner = 0;
                        foreach (var c in cells)
                        {
                            int d = Math.Max(Math.Abs(c.Key.x - x), Math.Abs(c.Key.y - y));
                            if (d > radius) continue;
                            if (d < best) { best = d; owner = c.Value; }
                            else if (d == best && owner != c.Value) owner = -1;
                        }
                        Assert.AreEqual(owner < 0 ? 0 : owner, fast[y * width + x], "round " + round + " at " + x + "," + y);
                    }
            }
        }

        [TestMethod]
        public void ComputeClearsSourcesAndReusesTheGrid()
        {
            var grid = new GroundOwnerGrid(10, 10, 2);
            grid.AddSource(5, 5, 1);
            Assert.AreEqual(1, grid.Compute()[5 * 10 + 6]);
            Assert.AreEqual(0, grid.SourceCount);
            grid.AddSource(0, 0, 2);
            byte[] second = grid.Compute();
            Assert.AreEqual(0, second[5 * 10 + 6], "Sources of the previous scan do not leak into the next.");
            Assert.AreEqual(2, second[1]);
        }

        [TestMethod]
        public void InvalidateDuringAScanDiscardsIt()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var sweep = new GroundOwnerSweep(source);
            GroundOwnerMap map = sweep.Map(1);
            Assert.IsFalse(sweep.Step(5));
            sweep.Invalidate();
            Assert.IsFalse(sweep.Step(5), "The invalidated scan starts over instead of finishing.");
            Assert.IsFalse(map.IsReady);
            Assert.IsTrue(sweep.Step(5));
            CollectionAssert.AreEqual(new[] { (0, 5), (0, 5), (5, 10) }, source.Reads);
        }

        private sealed class FakeWork : IUiFrameWorkRegistration
        {
            public int Requests, Delayed;
            public bool Continuous;
            public TimeSpan LastDelay;
            public void Request() => Requests++;
            public void RequestAfter(TimeSpan delay) { Delayed++; LastDelay = delay; }
            public void CancelPending() { }
            public void SetContinuous(bool enabled) => Continuous = enabled;
        }

        private static (GroundOwnerScheduler scheduler, FakeWork work, FakeSource source, GroundOwnerMap map, List<string> warnings) Scheduler()
        {
            var source = new FakeSource();
            source.Buildings[(5, 5)] = 2;
            var warnings = new List<string>();
            var scheduler = new GroundOwnerScheduler(new GroundOwnerSweep(source), warnings.Add);
            var work = new FakeWork();
            scheduler.Attach(work);
            GroundOwnerMap map = scheduler.Sweep.Map(1);
            return (scheduler, work, source, map, warnings);
        }

        [TestMethod]
        public void SchedulerScansAfterMissionStartAndGoesDormant()
        {
            var (scheduler, work, source, map, _) = Scheduler();
            source.Height = 50; // two slices of 25 rows
            scheduler.Boundary(true);
            scheduler.Tick();
            Assert.IsTrue(work.Continuous, "A running scan keeps per-frame demand.");
            scheduler.Tick();
            Assert.IsTrue(map.IsReady);
            Assert.IsFalse(work.Continuous, "A completed scan goes dormant.");
            int reads = source.Reads.Count;
            for (int i = 0; i < 5; i++) scheduler.Tick();
            Assert.AreEqual(reads, source.Reads.Count, "No work without a building event.");
        }

        [TestMethod]
        public void EventDuringAScanQueuesOneDelayedFollowUp()
        {
            var (scheduler, work, source, map, _) = Scheduler();
            source.Height = 50;
            scheduler.Boundary(true);
            scheduler.Tick();
            scheduler.MarkDirty();
            scheduler.MarkDirty();
            scheduler.Tick();
            Assert.IsTrue(map.IsReady);
            Assert.IsFalse(work.Continuous);
            Assert.AreEqual(1, work.Delayed, "The follow-up waits for the minimum interval.");
            Assert.AreEqual(GroundOwnerScheduler.MinInterval, work.LastDelay);
            scheduler.Tick();
            scheduler.Tick();
            Assert.AreEqual(4, source.Reads.Count, "Exactly one follow-up scan of two slices.");
            scheduler.Tick();
            Assert.AreEqual(4, source.Reads.Count);
        }

        [TestMethod]
        public void MissionEndClearsAtOnceAndMenusRunNothing()
        {
            var (scheduler, work, source, map, _) = Scheduler();
            scheduler.Boundary(true);
            scheduler.Tick();
            Assert.IsTrue(map.IsReady);
            scheduler.Boundary(false);
            Assert.IsFalse(map.IsReady, "Cleared in the boundary call, before any frame.");
            int reads = source.Reads.Count;
            scheduler.MarkDirty(); // building deleted during unload
            scheduler.Tick();
            Assert.AreEqual(reads, source.Reads.Count);
            Assert.IsFalse(work.Continuous);
            Assert.AreEqual(0, work.Delayed, "No retries in menus.");
        }

        [TestMethod]
        public void UnreadableWorldRetriesOnlyInsideAMission()
        {
            var (scheduler, work, source, map, _) = Scheduler();
            source.Available = false;
            scheduler.MarkDirty(); // requested before any mission was reported
            scheduler.Tick();
            Assert.AreEqual(0, work.Delayed, "Outside a known mission the scheduler waits for the mission start.");
            scheduler.Boundary(true);
            scheduler.Tick();
            Assert.AreEqual(1, work.Delayed, "Inside a mission the loading world is checked again.");
            Assert.AreEqual(GroundOwnerScheduler.Retry, work.LastDelay);
            source.Available = true;
            scheduler.Tick();
            Assert.IsTrue(map.IsReady);
        }

        [TestMethod]
        public void PermanentFailureWarnsOnceAndStops()
        {
            var (scheduler, work, source, map, warnings) = Scheduler();
            source.PermanentFailure = "unsupported build";
            scheduler.Boundary(true);
            for (int i = 0; i < 3; i++) { scheduler.MarkDirty(); scheduler.Tick(); }
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains(warnings[0], "unsupported build");
            Assert.AreEqual(0, source.Reads.Count);
            Assert.AreEqual(0, work.Delayed);
            Assert.IsFalse(work.Continuous);
        }

        [TestMethod]
        public void WorldChangeMidScanRestartsOnTheNextFrame()
        {
            var (scheduler, work, source, map, _) = Scheduler();
            source.Height = 50;
            scheduler.Boundary(true);
            scheduler.Tick();
            source.World = 2;
            int before = work.Requests;
            scheduler.Tick();
            Assert.AreEqual(before + 1, work.Requests, "An abandoned scan asks for the next frame, not a delayed retry.");
            Assert.AreEqual(0, work.Delayed);
            scheduler.Tick();
            scheduler.Tick();
            Assert.IsTrue(map.IsReady);
        }
    }
}
