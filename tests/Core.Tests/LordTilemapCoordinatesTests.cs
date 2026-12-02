using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordTilemapCoordinatesTests
    {
        // Independent formulation of the game-tile-to-tilemap formula documented in UpdateToNewDLL.md ("Lord graphic
        // variants"), written from that description rather than from game code. Integer divisions truncate as in C#.
        //   1. Centre: (a, b) = game tile - (800 - size) / 2.
        //   2. View rotation in quarter turns: North (a, b), East (b - 1, size - a), South (size - 1 - a, size - 1 - b),
        //      West (size - b, a - 1).
        //   3. Diamond: d = x + y - size / 2, e = size - d; tilemap X = x - d / 2 + e / 2 - 1,
        //      tilemap Y = e + size / 2 - (tilemap X + 1) - 1.
        private static (int X, int Y) Reference(int gameX, int gameY, int size, int quarterTurns)
        {
            int a = gameX - (800 - size) / 2, b = gameY - (800 - size) / 2;
            (int x, int y)[] views = { (a, b), (b - 1, size - a), (size - 1 - a, size - 1 - b), (size - b, a - 1) };
            (int x, int y) = views[quarterTurns];
            int d = x + y - size / 2, e = size - d;
            int tileMapX = x - d / 2 + e / 2 - 1;
            return (tileMapX, e + size / 2 - (tileMapX + 1) - 1);
        }

        [TestMethod]
        public void InverseRoundTripsEveryRotationAndMapSize()
        {
            foreach (int size in new[] { 800, 400, 200, 160 })
            {
                int offset = (800 - size) / 2;
                for (int rotation = 0; rotation < 4; rotation++)
                    for (int gy = offset; gy < offset + size; gy += 3)
                        for (int gx = offset; gx < offset + size; gx += 5)
                        {
                            (int tx, int ty) = Reference(gx, gy, size, rotation);
                            LordTilemapCoordinates.ToGameTile(tx, ty, size, rotation, out int backX, out int backY);
                            if (backX != gx || backY != gy)
                                Assert.Fail($"size {size}, rotation {rotation}: ({gx},{gy}) -> ({tx},{ty}) -> ({backX},{backY})");
                        }
            }
        }

        [TestMethod]
        public void ForwardMatchesTheDocumentedFormula()
        {
            for (int rotation = 0; rotation < 4; rotation++)
                for (int gy = 0; gy < 800; gy += 37)
                    for (int gx = 0; gx < 800; gx += 41)
                    {
                        LordTilemapCoordinates.ToTilemap(gx, gy, 400, rotation, out int ax, out int ay);
                        Assert.AreEqual(Reference(gx, gy, 400, rotation), (ax, ay), $"rotation {rotation} at ({gx},{gy})");
                    }
        }

        [TestMethod]
        public void RotationsDifferSoTheInverseNeedsTheLiveRotation()
        {
            LordTilemapCoordinates.ToTilemap(250, 300, 400, 0, out int northX, out int northY);
            LordTilemapCoordinates.ToTilemap(250, 300, 400, 1, out int eastX, out int eastY);
            Assert.AreNotEqual((northX, northY), (eastX, eastY));
            LordTilemapCoordinates.ToGameTile(eastX, eastY, 400, 1, out int gx, out int gy);
            Assert.AreEqual((250, 300), (gx, gy));
        }
    }
}
