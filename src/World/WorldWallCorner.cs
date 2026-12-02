using SHCDESE.API;
using SHCDESE.Interop.Enums;

namespace APIShared
{
    /// <summary>A wall tile contributing to a corner, copied from the current world.</summary>
    public readonly struct WorldWallCornerTile
    {
        internal WorldWallCornerTile(int x, int y, int ownerPlayerId)
        {
            X = x;
            Y = y;
            OwnerPlayerId = ownerPlayerId;
        }

        /// <summary>Game-map X coordinate, independent of the current view.</summary>
        public int X { get; }
        /// <summary>Game-map Y coordinate, independent of the current view.</summary>
        public int Y { get; }
        /// <summary>One-based owner at read time, or zero when neutral or unresolved.</summary>
        public int OwnerPlayerId { get; }
    }

    /// <summary>The two live wall tiles corresponding to a confirmed corner filler.</summary>
    public readonly struct WorldWallCorner
    {
        private readonly int kind;
        private readonly int frame;

        internal WorldWallCorner(WorldWallCornerTile first, WorldWallCornerTile second, int kind, int frame)
        {
            First = first;
            Second = second;
            this.kind = kind;
            this.frame = frame;
        }

        /// <summary>First contributing wall in game-map direction order.</summary>
        public WorldWallCornerTile First { get; }
        /// <summary>Second contributing wall in game-map direction order.</summary>
        public WorldWallCornerTile Second { get; }

        internal bool MatchesFrame(int requestedFrame, int quarterTurns) =>
            kind != 0 && (uint)quarterTurns < 4 && frame == requestedFrame &&
            WorldWallCornerQueries.FrameForSlot((kind + 3 - quarterTurns) & 3) == frame;
    }

    public sealed partial class NativeWorldReadClient
    {
        internal bool WallCornerLayoutAvailable { get; set; }

        /// <summary>Reads the two walls behind a confirmed corner filler at a game-map coordinate.</summary>
        /// <remarks>Hold the exact <see cref="SyncRoot"/> on the calling thread. Returns false if the world, layout,
        /// tile, or geometry cannot be confirmed. A confirmed pair keeps each wall's owner independently. The
        /// returned values are a point-in-time copy and carry no native pointer or guarantee of later ownership.</remarks>
        public bool TryReadWallCorner(int x, int y, out WorldWallCorner corner)
        {
            corner = default;
            if (!WallCornerLayoutAvailable || !TryReadCurrent(out var before, out _)) return false;
            if (!WorldWallCornerQueries.TryRead(GameTileManagerAPI.Instance, x, y, out var read) ||
                !TryReadCurrent(before, out _, out _)) return false;
            corner = read;
            return true;
        }
    }

    internal static class WorldWallCornerQueries
    {
        internal const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private const uint ExcludedCenterFlags = 0xBF1E0581;
        private const int CornerDisplayMask = 0x3C0;

        // Native tests 0x64B50 and 0x6621D use west/east bits 0x02/0x20 and north/south
        // bits 0x80/0x08. Listed in the game's N, NE, E, SE, S, SW, W, NW order.
        private static readonly (int X, int Y, int Mask)[] Neighbours =
        {
            (0, -1, 0x80), (1, -1, 0x40), (1, 0, 0x20), (1, 1, 0x10),
            (0, 1, 0x08), (-1, 1, 0x04), (-1, 0, 0x02), (-1, -1, 0x01)
        };

        internal static bool TryRead(GameTileManagerAPI tiles, int x, int y, out WorldWallCorner corner)
        {
            corner = default;
            if (!WorldTileQueries.TryRead(tiles, x, y, out var center) || center.RegisteredBuildingId != 0 ||
                ((uint)center.Flags & ExcludedCenterFlags) != 0) return false;

            int display = tiles.GetMiscDisplayLayer()[center.TileId];
            int frame = tiles.GetAlphaGfxLayer()[center.TileId];
            if (!HasFrameMarker(display, frame)) return false;

            int mask = 0;
            foreach (var direction in Neighbours)
            {
                int nextX = x + direction.X;
                int nextY = y + direction.Y;
                if (!tiles.IsTileInsideMapBounds(nextX, nextY)) return false;
                int tileId = tiles.GetTileId(nextX, nextY);
                if (!tiles.IsValidTileId(tileId)) return false;
                TilePropertyFlag flags = tiles.GetTilePropertyFlag(tileId);
                if ((flags & TilePropertyFlag.IsStairs) != 0) return false;
                if ((flags & (TilePropertyFlag.IsWall | TilePropertyFlag.GoodsyardRelated)) == TilePropertyFlag.IsWall)
                    mask |= direction.Mask;
            }

            int kind = FindKind(mask);
            if (kind == 0) return false;
            int firstIndex;
            int secondIndex;
            switch (kind)
            {
                case 1: firstIndex = 2; secondIndex = 4; break;
                case 2: firstIndex = 4; secondIndex = 6; break;
                case 3: firstIndex = 0; secondIndex = 6; break;
                case 4: firstIndex = 0; secondIndex = 2; break;
                default: return false;
            }
            if (!TryReadWall(tiles, x, y, firstIndex, out var first) ||
                !TryReadWall(tiles, x, y, secondIndex, out var second)) return false;
            corner = new WorldWallCorner(first, second, kind, frame);
            return true;
        }

        private static bool TryReadWall(GameTileManagerAPI tiles, int x, int y, int directionIndex,
            out WorldWallCornerTile wall)
        {
            var direction = Neighbours[directionIndex];
            x += direction.X;
            y += direction.Y;
            if (WorldTileQueries.TryRead(tiles, x, y, out var tile) &&
                (tile.Flags & (TilePropertyFlag.IsWall | TilePropertyFlag.GoodsyardRelated)) == TilePropertyFlag.IsWall)
            {
                // A gatehouse roof can supply the native wall bit. For that tile the shared read
                // resolves the building owner rather than interpreting it as a free-standing wall.
                wall = new WorldWallCornerTile(x, y, tile.OwnerPlayerId);
                return true;
            }
            wall = default;
            return false;
        }

        internal static int FindKind(int neighbourMask)
        {
            switch (neighbourMask & 0xAA)
            {
                case 0x28: return (neighbourMask & 0x54) != 0x54 ? 1 : 0;
                case 0x0A: return (neighbourMask & 0x15) != 0x15 ? 2 : 0;
                case 0x82: return (neighbourMask & 0x45) != 0x45 ? 3 : 0;
                case 0xA0: return 4;
                default: return 0;
            }
        }

        internal static bool HasFrameMarker(int display, int frame)
        {
            switch (display & CornerDisplayMask)
            {
                case 0x40: return frame == FrameForSlot(0);
                case 0x200: return frame == FrameForSlot(1);
                case 0x80: return frame == FrameForSlot(2);
                case 0x100: return frame == FrameForSlot(3);
                default: return false;
            }
        }

        internal static int FrameForSlot(int slot)
        {
            switch (slot)
            {
                case 0: return 47;
                case 1: return 46;
                case 2: return 49;
                default: return 48;
            }
        }
    }
}
