namespace APIShared.Presentation
{
    /// <summary>
    /// Pure conversion between game tiles and the tilemap coordinates that <c>GameMap.processTestMap</c> passes to
    /// <c>addUpdateWallFillin</c> and <c>addUpdateBuildingAnim</c> (<c>GameMap.mapGameTileToTilemapCoord</c>: centring
    /// offset (800 - size) / 2, view rotation, diamond transform). Rotation is in quarter turns: 0 North, 1 East,
    /// 2 South, 3 West. No game state.
    /// </summary>
    internal static class LordTilemapCoordinates
    {
        /// <summary>Same arithmetic as <c>GameMap.mapGameTileToTilemapCoord</c> (C# integer division truncates).</summary>
        internal static void ToTilemap(int gameX, int gameY, int tilemapSize, int quarterTurns, out int tileMapX, out int tileMapY)
        {
            int half = tilemapSize / 2;
            int offset = (800 - tilemapSize) / 2;
            int a = gameX - offset, b = gameY - offset, x, y;
            switch (quarterTurns)
            {
                case 1: x = b - 1; y = tilemapSize - a; break;
                case 2: x = tilemapSize - a - 1; y = tilemapSize - b - 1; break;
                case 3: x = tilemapSize - b; y = a - 1; break;
                default: x = a; y = b; break;
            }
            int s = x + y - half;
            int column = x - s / 2;
            int t = tilemapSize - s;
            tileMapX = column + t / 2;
            tileMapY = t + half - tileMapX;
            tileMapX--;
            tileMapY--;
        }

        /// <summary>Exact inverse of <see cref="ToTilemap"/> for the same size and rotation.</summary>
        internal static void ToGameTile(int tileMapX, int tileMapY, int tilemapSize, int quarterTurns, out int gameX, out int gameY)
        {
            int half = tilemapSize / 2;
            int offset = (800 - tilemapSize) / 2;
            int x1 = tileMapX + 1, y1 = tileMapY + 1;
            // Forward: x1 + y1 = t + half with t = size - s, and x1 = column + t / 2 with column = x - s / 2.
            int t = x1 + y1 - half;
            int s = tilemapSize - t;
            int x = x1 - t / 2 + s / 2;
            int y = s + half - x;
            int a, b;
            switch (quarterTurns)
            {
                case 1: b = x + 1; a = tilemapSize - y; break;
                case 2: a = tilemapSize - 1 - x; b = tilemapSize - 1 - y; break;
                case 3: b = tilemapSize - x; a = y + 1; break;
                default: a = x; b = y; break;
            }
            gameX = a + offset;
            gameY = b + offset;
        }
    }
}
