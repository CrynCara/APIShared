using Microsoft.VisualStudio.TestTools.UnitTesting;
using APIShared.Pathfinding;

namespace APISharedTests
{
    [TestClass]
    public sealed class GroundPortalLadderGraphTests
    {
        [TestMethod]
        public void ABridgeMayAppearBeforeOrAfterTheFirstLadder()
        {
            Assert.IsTrue(GroundPortalRuntime.TryCombineLadderLeg(0, 67, 1, 0, out int hop, out int remaining));
            Assert.AreEqual(67, hop);
            Assert.AreEqual(1, remaining);
            Assert.IsTrue(GroundPortalRuntime.TryCombineLadderLeg(11, 0, 0, 2, out hop, out remaining));
            Assert.AreEqual(11, hop);
            Assert.AreEqual(2, remaining);
        }

        [TestMethod]
        public void ARealLadderAloneDoesNotCreateAnAdditionalRoute()
        {
            Assert.IsFalse(GroundPortalRuntime.TryCombineLadderLeg(11, 0, 1, 0, out _, out _));
            Assert.IsFalse(GroundPortalRuntime.TryCombineLadderLeg(0, 0, 1, 2, out _, out _));
            Assert.IsFalse(GroundPortalRuntime.TryCombineLadderLeg(11, 67, 0, 0, out _, out _));
        }

        [TestMethod]
        public void AnAlreadyUsedBridgeAllowsTheSuffixWithFewerClimbs()
        {
            Assert.IsTrue(GroundPortalRuntime.TryCombineLadderLeg(11, 67, 1, 3, out int hop, out int remaining));
            Assert.AreEqual(67, hop);
            Assert.AreEqual(1, remaining);
        }
    }
}
