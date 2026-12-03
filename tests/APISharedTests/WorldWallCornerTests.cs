using APIShared;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class WorldWallCornerTests
    {
        [TestMethod]
        [DataRow(0x28, 1, 47, 48, 49, 46)]
        [DataRow(0x0A, 2, 46, 47, 48, 49)]
        [DataRow(0x82, 3, 49, 46, 47, 48)]
        [DataRow(0xA0, 4, 48, 49, 46, 47)]
        public void CurrentFrameMustAgreeWithBothCornerAndRotation(
            int neighbourMask, int expectedKind, int north, int east, int south, int west)
        {
            int kind = WorldWallCornerQueries.FindKind(neighbourMask);
            Assert.AreEqual(expectedKind, kind);
            var expectedFrames = new[] { north, east, south, west };
            for (int turns = 0; turns < expectedFrames.Length; turns++)
            {
                int frame = expectedFrames[turns];
                var corner = new WorldWallCorner(new WorldWallCornerTile(10, 11, 1),
                    new WorldWallCornerTile(11, 10, 2), kind, frame);
                Assert.IsTrue(corner.MatchesFrame(frame, turns));
                Assert.IsFalse(corner.MatchesFrame(frame, (turns + 1) & 3));
                Assert.IsFalse(corner.MatchesFrame(50, turns));
                Assert.AreEqual(1, corner.First.OwnerPlayerId);
                Assert.AreEqual(2, corner.Second.OwnerPlayerId);
            }
        }

        [TestMethod]
        [DataRow(0x00)]
        [DataRow(0x80)]
        [DataRow(0x88)]
        [DataRow(0x2A)]
        [DataRow(0x28 | 0x54)]
        [DataRow(0x0A | 0x15)]
        [DataRow(0x82 | 0x45)]
        public void UnsupportedOrOccludedWallPatternsHaveNoCorner(int neighbourMask) =>
            Assert.AreEqual(0, WorldWallCornerQueries.FindKind(neighbourMask));

        [TestMethod]
        public void NativeSingleCornerMarkerMustMatchTheAlphaFrame()
        {
            Assert.IsTrue(WorldWallCornerQueries.HasFrameMarker(0x40, 47));
            Assert.IsTrue(WorldWallCornerQueries.HasFrameMarker(0x200, 46));
            Assert.IsTrue(WorldWallCornerQueries.HasFrameMarker(0x80, 49));
            Assert.IsTrue(WorldWallCornerQueries.HasFrameMarker(0x100, 48));
            Assert.IsFalse(WorldWallCornerQueries.HasFrameMarker(0x3C0, 47));
            Assert.IsFalse(WorldWallCornerQueries.HasFrameMarker(0x40, 46));
        }
    }
}
