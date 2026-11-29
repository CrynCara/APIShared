using System;
using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordOwnerSearchTests
    {
        [TestMethod]
        public void OwnTileNotConsulted()
        {
            var asked = new List<(int X, int Y)>();
            int result = LordOwnerSearch.Nearest(5, 5, 2, (x, y) => { asked.Add((x, y)); return x == 5 && y == 5 ? 9 : 0; });
            Assert.AreEqual(-1, result);
            CollectionAssert.DoesNotContain(asked, (5, 5));
        }

        [TestMethod]
        public void RingOneBeforeRingTwo()
        {
            // Owner 3 sits on ring 2, owner 4 on ring 1: ring 1 wins regardless of scan order.
            int result = LordOwnerSearch.Nearest(0, 0, 2, (x, y) =>
                (x, y) == (2, 0) ? 3 :
                (x, y) == (1, 1) ? 4 : 0);
            Assert.AreEqual(4, result);
        }

        [TestMethod]
        public void DeterministicScanOrderWithinRing()
        {
            // Both owners lie on ring 1. Scan order is dy ascending, then dx ascending:
            // (dx=1, dy=-1) comes before (dx=-1, dy=1), so smaller dy wins.
            int byDy = LordOwnerSearch.Nearest(0, 0, 1, (x, y) =>
                (x, y) == (1, -1) ? 7 :
                (x, y) == (-1, 1) ? 8 : 0);
            Assert.AreEqual(7, byDy);

            // Same dy: smaller dx wins.
            int byDx = LordOwnerSearch.Nearest(0, 0, 1, (x, y) =>
                (x, y) == (1, 0) ? 7 :
                (x, y) == (-1, 0) ? 8 : 0);
            Assert.AreEqual(8, byDx);
        }

        [TestMethod]
        public void ReportsTheRingOfTheOwner()
        {
            Assert.AreEqual(5, LordOwnerSearch.Nearest(10, 10, 4, (x, y) => (x, y) == (13, 8) ? 5 : 0, out int ring));
            Assert.AreEqual(3, ring);
            Assert.AreEqual(-1, LordOwnerSearch.Nearest(10, 10, 2, (x, y) => (x, y) == (13, 8) ? 5 : 0, out ring));
            Assert.AreEqual(0, ring);
        }

        [TestMethod]
        public void RadiusZeroReturnsMinusOne()
        {
            int calls = 0;
            Assert.AreEqual(-1, LordOwnerSearch.Nearest(0, 0, 0, (x, y) => { calls++; return 5; }));
            Assert.AreEqual(-1, LordOwnerSearch.Nearest(0, 0, -3, (x, y) => { calls++; return 5; }));
            Assert.AreEqual(0, calls);
        }

        [TestMethod]
        public void IgnoresNonPositiveOwners()
        {
            // Zero and negative owners are "no owner" and must be skipped; the first positive owner wins.
            int result = LordOwnerSearch.Nearest(0, 0, 2, (x, y) =>
                (x, y) == (1, 0) ? 0 :
                (x, y) == (0, 1) ? -1 :
                (x, y) == (-1, 0) ? 6 :
                (x, y) == (2, 2) ? 9 : 0);
            Assert.AreEqual(6, result);
            Assert.AreEqual(-1, LordOwnerSearch.Nearest(0, 0, 2, (x, y) => -2));
        }
    }
}
