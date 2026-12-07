using System;
using System.Runtime.InteropServices;
using APIShared.Economy;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    // Marker signature (hidden and visible form) and the raw goods-yard record accessor on a
    // synthetic building array in private memory. These tests pin field offsets, widths and
    // write order against the values measured in game (R2 6.1, plan 16); they do not prove
    // native behaviour, hook installation or engine-monitor ordering.
    [TestClass]
    public unsafe class NativeStockpileMarkerTests
    {
        private static int[] Zero() => new int[25];
        private static StockpileProbe Probe(long aggregate, long max, int type, int reserved, int[] counters = null) =>
            StockpileProbe.FromCounters(7, 70, 1, counters ?? Zero(), aggregate, max, type, reserved);

        [TestMethod]
        public void VisibleMarkerWithPadOrPileCodeIsClassifiedAsMarked()
        {
            Assert.AreEqual(StockpileSectorState.Marked, Probe(1, 1, 0, 1).State, "hidden form");
            Assert.AreEqual(0, Probe(1, 1, 0, 1).VisualCode, "the hidden form carries no visual code");
            foreach (int code in new[] { StockpileMarker.PadVisualCode, 3, 160, StockpileMarker.MaximumVisualCode })
            {
                StockpileProbe visible = Probe(1, code, 0, 0);
                Assert.AreEqual(StockpileSectorState.Marked, visible.State, "visible code " + code);
                Assert.IsTrue(visible.HasMarker);
                Assert.AreEqual(code, visible.VisualCode);
            }
            Assert.AreEqual(StockpileSectorState.MarkedWithoutReservation, Probe(1, 1, 0, 0).State,
                "MAX 1 with RES 0 is a hidden marker whose reservation was cleared, not a visible code");
        }

        [TestMethod]
        public void MarkerOutsideTheSignatureIsForeign()
        {
            Assert.AreEqual(StockpileSectorState.Foreign, Probe(1, StockpileMarker.MaximumVisualCode + 1, 0, 0).State,
                "a code beyond the 1032 GM_GOODS frames is not ours");
            Assert.AreEqual(StockpileSectorState.Foreign, Probe(1, 0, 0, 0).State);
            Assert.AreEqual(StockpileSectorState.Foreign, Probe(1, 5, 0, 1).State, "a visible code never keeps RES 1");
            Assert.AreEqual(StockpileSectorState.Foreign, Probe(1, 5, 3, 0).State, "TYPE must stay 0");
            Assert.AreEqual(StockpileSectorState.Foreign, Probe(2, 5, 0, 0).State, "AGG must be exactly 1");
            Assert.AreEqual(StockpileSectorState.NativeEmpty, Probe(0, 0, 0, 0).State);
            Assert.AreEqual(StockpileSectorState.NativeEmpty, Probe(0, 48, 2, 0).State, "native leftovers of a drained pile stay empty");
            var counters = Zero(); counters[2] = 4;
            Assert.AreEqual(StockpileSectorState.NativeGoods, Probe(4, 48, 2, 0, counters).State);
        }

        [TestMethod]
        public void MarkerWritesCarryTheVisualForm()
        {
            StockpileProbe empty = Probe(0, 0, 0, 0);
            StockpileMarkerWrite hidden = StockpileMarkerWrite.For(empty, StockpileMarkerOperation.Apply);
            Assert.AreEqual((1, 1, (int?)0, 1), (hidden.Aggregate, hidden.MaxStack, hidden.GoodType, hidden.Reserved));

            StockpileMarkerWrite visible = StockpileMarkerWrite.For(empty, StockpileMarkerOperation.Apply, 159);
            Assert.AreEqual((1, 159, (int?)0, 0), (visible.Aggregate, visible.MaxStack, visible.GoodType, visible.Reserved));

            StockpileMarkerWrite level = StockpileMarkerWrite.For(Probe(1, 159, 0, 0), StockpileMarkerOperation.Visual, 150);
            Assert.AreEqual((1, 150, (int?)null, 0), (level.Aggregate, level.MaxStack, level.GoodType, level.Reserved));
            StockpileMarkerWrite toHidden = StockpileMarkerWrite.For(Probe(1, 159, 0, 0), StockpileMarkerOperation.Visual);
            Assert.AreEqual((1, 1, 1), (toHidden.Aggregate, toHidden.MaxStack, toHidden.Reserved));

            StockpileMarkerWrite release = StockpileMarkerWrite.For(Probe(1, 159, 0, 0), StockpileMarkerOperation.Release);
            Assert.AreEqual((0, 0, (int?)null, 0), (release.Aggregate, release.MaxStack, release.GoodType, release.Reserved));

            foreach (int bad in new[] { -1, 1, StockpileMarker.MaximumVisualCode + 1 })
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => StockpileMarkerWrite.For(empty, StockpileMarkerOperation.Apply, bad));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => StockpileMarkerWrite.For(empty, StockpileMarkerOperation.Release, 5),
                "release and reservation writes carry no visual code");
        }

        // ---- raw record accessor on a synthetic manager ----

        private sealed class Manager : IDisposable
        {
            internal readonly byte* Base;
            private readonly IntPtr memory;
            internal Manager()
            {
                memory = Marshal.AllocHGlobal(StockpileSectorMemory.ManagerExtent);
                Base = (byte*)memory;
                new Span<byte>(Base, StockpileSectorMemory.ManagerExtent).Clear();
            }
            internal byte* Record(int slot) => Base + StockpileSectorMemory.ArrayOffset + slot * StockpileSectorMemory.Stride;
            internal void Sector(int slot, uint global, ushort owner, int groupId = 11, ushort x = 20, ushort y = 30)
            {
                byte* r = Record(slot);
                *(short*)(r + 0xD0) = 2; *(ushort*)(r + 0xD2) = 10; *(ushort*)(r + 0xD6) = owner; *(uint*)(r + 0xD8) = global;
                *(int*)(r + 0x2A8) = groupId; *(ushort*)(r + 0xEE) = x; *(ushort*)(r + 0xF0) = y;
            }
            internal uint U32(int slot, int offset) => *(uint*)(Record(slot) + offset);
            internal short I16(int slot, int offset) => *(short*)(Record(slot) + offset);
            public void Dispose() => Marshal.FreeHGlobal(memory);
        }

        [TestMethod]
        public void ReaderReadsIdentityGroupOriginAndAllCounters()
        {
            using (var m = new Manager())
            {
                m.Sector(9, 0xABCDEF01, 3, groupId: 77, x: 120, y: 340);
                byte* r = m.Record(9);
                ((uint*)(r + 0x120))[24] = 2; ((uint*)(r + 0x120))[3] = 5;
                *(uint*)(r + 0x184) = 7; *(uint*)(r + 0x188) = 48; *(short*)(r + 0x18C) = 3; *(short*)(r + 0x9C) = 1;
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 9, out StockpileProbe probe));
                Assert.AreEqual((9, 0xABCDEF01u, 3, 77, 120, 340), (probe.Slot, probe.GlobalId, probe.PlayerId, probe.GroupId, probe.TileX, probe.TileY));
                Assert.AreEqual((7L, 3, 5, 7L, 48L, 3, 1), (probe.CounterTotal, probe.FirstGood, probe.FirstGoodQuantity,
                    probe.Aggregate, probe.MaxStack, probe.GoodType, probe.Reserved));
                Assert.AreEqual(StockpileSectorState.NativeGoods, probe.State);

                Assert.IsFalse(StockpileSectorMemory.TryRead(m.Base, 0, out _), "slot 0 is never a building");
                Assert.IsFalse(StockpileSectorMemory.TryRead(m.Base, 4000, out _));
                Assert.IsFalse(StockpileSectorMemory.TryRead(null, 9, out _));
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 10, out StockpileProbe dead), "a dead slot still reads");
                Assert.AreEqual(StockpileSectorState.Unavailable, dead.State);
            }
        }

        [TestMethod]
        public void ApplyWritesOnlyAggregateMaxTypeAndReservation()
        {
            using (var m = new Manager())
            {
                m.Sector(5, 50, 1);
                byte* r = m.Record(5);
                *(ushort*)(r + 0x9E) = 0xBEEF; // upper half of the SDK's UInt32 RES word: never touched
                byte[] before = new Span<byte>(r, StockpileSectorMemory.Stride).ToArray();
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe empty));
                var writes = new[] { StockpileMarkerWrite.For(empty, StockpileMarkerOperation.Apply, 159) };
                Assert.IsTrue(StockpileSectorMemory.TryValidate(m.Base, writes, out string reason), reason);
                StockpileSectorMemory.Store(m.Base, writes);
                Assert.AreEqual((1u, 159u, (short)0, (short)0), (m.U32(5, 0x184), m.U32(5, 0x188), m.I16(5, 0x18C), m.I16(5, 0x9C)));
                byte[] after = new Span<byte>(r, StockpileSectorMemory.Stride).ToArray();
                for (int i = 0; i < before.Length; i++)
                    if (!(i >= 0x184 && i < 0x18E) && !(i >= 0x9C && i < 0x9E))
                        Assert.AreEqual(before[i], after[i], "byte +0x" + i.ToString("X") + " must stay untouched");
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe marked));
                Assert.AreEqual(StockpileSectorState.Marked, marked.State);
                Assert.AreEqual(159, marked.VisualCode);
            }
        }

        [TestMethod]
        public void ReleaseClearsOnlyWhileTheSignatureMatchesAndKeepsType()
        {
            using (var m = new Manager())
            {
                m.Sector(5, 50, 1);
                byte* r = m.Record(5);
                *(uint*)(r + 0x184) = 1; *(uint*)(r + 0x188) = 159; *(short*)(r + 0x18C) = 0;
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe marked));
                var release = new[] { StockpileMarkerWrite.For(marked, StockpileMarkerOperation.Release) };

                ((uint*)(r + 0x120))[2] = 3; // a native good slipped in: the signature no longer matches
                Assert.IsFalse(StockpileSectorMemory.TryValidate(m.Base, release, out string reason));
                StringAssert.Contains(reason, "slot 5");
                ((uint*)(r + 0x120))[2] = 0;

                Assert.IsTrue(StockpileSectorMemory.TryValidate(m.Base, release, out reason), reason);
                StockpileSectorMemory.Store(m.Base, release);
                Assert.AreEqual((0u, 0u, (short)0, (short)0), (m.U32(5, 0x184), m.U32(5, 0x188), m.I16(5, 0x18C), m.I16(5, 0x9C)));
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe released));
                Assert.AreEqual(StockpileSectorState.NativeEmpty, released.State);
            }
        }

        [TestMethod]
        public void ValidationIsAllOrNoneAndChecksIdentityAndPrecondition()
        {
            using (var m = new Manager())
            {
                m.Sector(5, 50, 1); m.Sector(6, 60, 1); m.Sector(8, 80, 2);
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe five));
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 6, out StockpileProbe six));
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 8, out StockpileProbe eight));
                var good = StockpileMarkerWrite.For(five, StockpileMarkerOperation.Apply);
                var cases = new[]
                {
                    StockpileMarkerWrite.For(six, StockpileMarkerOperation.Release), // not marked
                    StockpileMarkerWrite.For(six, StockpileMarkerOperation.Reservation), // not MarkedWithoutReservation
                    StockpileMarkerWrite.For(six, StockpileMarkerOperation.Visual, 5), // no marker to retint
                    new StockpileMarkerWrite(8, 81, 2, StockpileMarkerOperation.Apply), // other GlobalId
                    new StockpileMarkerWrite(8, 80, 1, StockpileMarkerOperation.Apply), // other owner
                    new StockpileMarkerWrite(9, 90, 1, StockpileMarkerOperation.Apply), // dead slot
                };
                foreach (StockpileMarkerWrite bad in cases)
                {
                    Assert.IsFalse(StockpileSectorMemory.TryValidate(m.Base, new[] { good, bad }, out string reason), bad.Operation + " " + bad.Slot);
                    Assert.AreEqual(0u, m.U32(5, 0x184), "a refused batch stores nothing");
                }
                ((uint*)(m.Record(8) + 0x120))[3] = 1;
                Assert.IsFalse(StockpileSectorMemory.TryValidate(m.Base, new[] { StockpileMarkerWrite.For(eight, StockpileMarkerOperation.Apply) }, out _),
                    "apply never covers native goods");
                Assert.IsFalse(StockpileSectorMemory.TryValidate(m.Base, new[] { good, good }, out _), "one write per slot");
                Assert.IsFalse(StockpileSectorMemory.TryValidate(null, new[] { good }, out _));
                Assert.IsTrue(StockpileSectorMemory.TryValidate(m.Base, Array.Empty<StockpileMarkerWrite>(), out _));
            }
        }

        [TestMethod]
        public void ReservationAndVisualWritesKeepTheMarker()
        {
            using (var m = new Manager())
            {
                m.Sector(5, 50, 1);
                byte* r = m.Record(5);
                *(uint*)(r + 0x184) = 1; *(uint*)(r + 0x188) = 1; // hidden marker after DLL_StartMapAction(0) cleared RES
                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe cleared));
                Assert.AreEqual(StockpileSectorState.MarkedWithoutReservation, cleared.State);
                var reservation = new[] { StockpileMarkerWrite.For(cleared, StockpileMarkerOperation.Reservation) };
                Assert.IsTrue(StockpileSectorMemory.TryValidate(m.Base, reservation, out string reason), reason);
                StockpileSectorMemory.Store(m.Base, reservation);
                Assert.AreEqual((1u, 1u, (short)1), (m.U32(5, 0x184), m.U32(5, 0x188), m.I16(5, 0x9C)));

                Assert.IsTrue(StockpileSectorMemory.TryRead(m.Base, 5, out StockpileProbe hidden));
                var visual = new[] { StockpileMarkerWrite.For(hidden, StockpileMarkerOperation.Visual, 140) };
                Assert.IsTrue(StockpileSectorMemory.TryValidate(m.Base, visual, out reason), reason);
                StockpileSectorMemory.Store(m.Base, visual);
                Assert.AreEqual((1u, 140u, (short)0, (short)0), (m.U32(5, 0x184), m.U32(5, 0x188), m.I16(5, 0x18C), m.I16(5, 0x9C)));
            }
        }
    }
}
