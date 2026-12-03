using System;
using System.Collections.Generic;
using APIShared;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class GroundOwnerMapTests
    {
        private sealed class Source : IGroundOwnerSource
        {
            internal readonly Dictionary<(int x, int y), int> Buildings = new Dictionary<(int, int), int>();
            internal readonly List<(int first, int end)> Rows = new List<(int, int)>();
            internal int Scans, Width = 23, Height = 19;
            internal bool Busy, Replaced;
            internal readonly HashSet<(int x, int y)> Outside = new HashSet<(int, int)>();
            internal Action LastRow;

            public GroundOwnerRead TryBegin(out int width, out int height)
            {
                width = Width;
                height = Height;
                if (Busy) return GroundOwnerRead.Busy;
                Replaced = false;
                Scans++;
                return GroundOwnerRead.Ready;
            }

            public GroundOwnerRead TryReadRows(int firstRow, int endRow, Action<int, int, int> add)
            {
                var state = Validate();
                if (state != GroundOwnerRead.Ready) return state;
                Rows.Add((firstRow, endRow));
                for (int y = firstRow; y < endRow; y++)
                    for (int x = 0; x < Width; x++)
                        if (!Outside.Contains((x, y)))
                            add(x, y, Buildings.TryGetValue((x, y), out int owner) ? owner : 0);
                if (endRow == Height) LastRow?.Invoke();
                return GroundOwnerRead.Ready;
            }

            public GroundOwnerRead Validate() =>
                Busy ? GroundOwnerRead.Busy : Replaced ? GroundOwnerRead.Unavailable : GroundOwnerRead.Ready;
        }

        private sealed class Frames
        {
            private int frame;
            private long now;
            internal readonly Source Source = new Source();
            internal readonly GroundOwnerScheduler Owners;
            private readonly UiWorkScheduler ui;

            internal Frames()
            {
                ui = new UiWorkScheduler(() => now, 1000, (_, ex) => Assert.Fail(ex.ToString()));
                Owners = new GroundOwnerScheduler(new GroundOwnerSweep(Source), () => TimeSpan.FromMilliseconds(now));
                Assert.IsTrue(ui.TryRegister("test", "owners", Owners.Tick, 0, out var work, out var reason), reason);
                Owners.Attach(work);
            }

            internal void Next(int milliseconds = 16)
            {
                now += milliseconds;
                ui.Pump(++frame);
            }

            internal void Until(Func<bool> done)
            {
                for (int i = 0; i < 80 && !done(); i++) Next();
                Assert.IsTrue(done(), "The requested table was not published.");
            }
        }

        [TestMethod]
        public void OneScanMatchesDirectReferenceForEveryRadius()
        {
            var random = new Random(185);
            for (int fixture = 0; fixture < 16; fixture++)
            {
                var frames = new Frames();
                var source = frames.Source;
                for (int i = 0; i < fixture * 4; i++)
                    source.Buildings[(random.Next(source.Width), random.Next(source.Height))] = random.Next(1, 9);
                source.Buildings[(0, 0)] = 1;
                source.Buildings[(2, 0)] = 2;

                var maps = new List<GroundOwnerMap>();
                for (int radius = 1; radius <= GroundOwnerMap.MaxRadius; radius++) maps.Add(frames.Owners.Acquire(radius));
                frames.Owners.Boundary(true);
                frames.Until(() => maps[maps.Count - 1].IsReady);
                Assert.AreEqual(1, source.Scans);
                foreach (var map in maps)
                {
                    for (int y = 0; y < source.Height; y++)
                        for (int x = 0; x < source.Width; x++)
                            Assert.AreEqual(Reference(source, map.Radius, x, y), map.OwnerAt(x, y), $"({x},{y}) r={map.Radius}");
                    Assert.AreEqual(0, map.OwnerAt(-1, 0));
                    Assert.AreEqual(0, map.OwnerAt(source.Width, 0));
                    map.Dispose();
                }
            }
        }

        [TestMethod]
        public void NonPlayableCellIsNeverAssignedEvenInsideTheSearchRadius()
        {
            var frames = new Frames();
            frames.Source.Buildings[(4, 4)] = 2;
            frames.Source.Outside.Add((5, 4));
            using var map = frames.Owners.Acquire(3);
            frames.Owners.Boundary(true);
            frames.Until(() => map.IsReady);
            Assert.AreEqual(0, map.OwnerAt(5, 4));
            Assert.AreEqual(2, map.OwnerAt(6, 4), "Distance is geometric and does not depend on pathing.");
        }

        private static int Reference(Source source, int radius, int x, int y)
        {
            int best = radius + 1, owner = 0;
            foreach (var b in source.Buildings)
            {
                int distance = Math.Max(Math.Abs(b.Key.x - x), Math.Abs(b.Key.y - y));
                if (distance > radius || distance > best) continue;
                if (distance < best) { best = distance; owner = b.Value; }
                else if (owner != b.Value) owner = 0;
            }
            return owner;
        }

        [TestMethod]
        public void DirtyOnLastReadDoesNotBypassTheAbsoluteDeadline()
        {
            var frames = new Frames();
            frames.Source.Height = GroundOwnerScheduler.RowsPerFrame;
            frames.Source.Buildings[(4, 4)] = 2;
            frames.Source.LastRow = frames.Owners.MarkDirty;
            using var map = frames.Owners.Acquire(3);
            frames.Owners.Boundary(true);
            frames.Until(() => map.IsReady);
            Assert.AreEqual(2, map.OwnerAt(4, 4));
            frames.Source.Buildings[(4, 4)] = 5;
            frames.Source.LastRow = null;
            frames.Next();
            frames.Next(983);
            Assert.AreEqual(1, frames.Source.Scans);
            Assert.AreEqual(2, map.OwnerAt(4, 4));
            frames.Next(1);
            Assert.AreEqual(2, frames.Source.Scans);
            frames.Until(() => map.OwnerAt(4, 4) == 5);
        }

        [TestMethod]
        public void ContentionKeepsTheScanAndWorldReplacementClearsIt()
        {
            var frames = new Frames();
            frames.Source.Buildings[(4, 4)] = 2;
            using var map = frames.Owners.Acquire(1);
            frames.Next();
            Assert.AreEqual(0, frames.Source.Scans);
            frames.Owners.Boundary(true);
            frames.Next();
            frames.Source.Busy = true;
            frames.Next();
            Assert.AreEqual(1, frames.Source.Rows.Count);
            frames.Source.Busy = false;
            frames.Until(() => map.IsReady);
            Assert.AreEqual(1, frames.Source.Scans);
            Assert.AreEqual(2, map.OwnerAt(4, 4));
            frames.Owners.MarkDirty();
            frames.Next(1000);
            frames.Source.Replaced = true;
            frames.Next();
            Assert.IsFalse(map.IsReady);
            frames.Owners.Boundary(false);
            frames.Next(1000);
            Assert.AreEqual(2, frames.Source.Scans);
        }

        [TestMethod]
        public void DisposingLastIndependentRequestStopsDemandAndClearsTheTable()
        {
            var frames = new Frames();
            frames.Source.Buildings[(4, 4)] = 2;
            using var first = frames.Owners.Acquire(2);
            using var second = frames.Owners.Acquire(2);
            frames.Owners.Boundary(true);
            frames.Until(() => second.IsReady);
            using var smaller = frames.Owners.Acquire(1);
            Assert.IsTrue(smaller.IsReady);
            first.Dispose();
            Assert.IsFalse(first.IsReady);
            Assert.AreEqual(2, second.OwnerAt(4, 4));
            frames.Owners.MarkDirty();
            second.Dispose();
            smaller.Dispose();
            frames.Next(2000);
            Assert.AreEqual(1, frames.Source.Scans);
            using var larger = frames.Owners.Acquire(3);
            Assert.IsFalse(larger.IsReady);
            frames.Until(() => larger.IsReady);
            Assert.AreEqual(2, frames.Source.Scans);
        }
    }
}
