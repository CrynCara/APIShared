using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using System;
using System.Collections.Generic;

namespace APIShared
{
    /// <summary>A point-in-time copy of the game data for a single playable tile.</summary>
    public readonly struct WorldTileInfo
    {
        internal WorldTileInfo(int tileId, TilePropertyFlag flags, int registeredBuildingId,
            int buildingId, eStructs buildingType, int ownerPlayerId)
        {
            TileId = tileId;
            Flags = flags;
            RegisteredBuildingId = registeredBuildingId;
            BuildingId = buildingId;
            BuildingType = buildingType;
            OwnerPlayerId = ownerPlayerId;
        }

        /// <summary>The packed native tile ID. Use only after a successful read.</summary>
        public int TileId { get; }
        /// <summary>The tile's native property flags, including overlapping flags.</summary>
        public TilePropertyFlag Flags { get; }
        /// <summary>The one-based entry in the ordinary building grid, or zero. The entry may be stale.</summary>
        public int RegisteredBuildingId { get; }
        /// <summary>The verified live building or stockpile sector ID, or zero when absent or unresolved.</summary>
        public int BuildingId { get; }
        /// <summary>The resolved building's type, or STRUCT_NULL without a resolved building.</summary>
        public eStructs BuildingType { get; }
        /// <summary>The verified one-based owner of the building or free wall, or zero if unresolved or neutral.</summary>
        public int OwnerPlayerId { get; }
        /// <summary>True when the native flags and building grid describe a free-standing wall.</summary>
        public bool IsFreeStandingWall =>
            RegisteredBuildingId == 0 &&
            (Flags & (TilePropertyFlag.IsWall | TilePropertyFlag.GoodsyardRelated)) == TilePropertyFlag.IsWall;
        /// <summary>True when the tile has stockpile connection flags and no ordinary building-grid entry.</summary>
        public bool IsStockpileConnection =>
            RegisteredBuildingId == 0 && (Flags & TilePropertyFlag.GoodsyardConnection) == TilePropertyFlag.GoodsyardConnection;
    }

    /// <summary>A resolved building record and its nearest occupied tile's distance from the query origin.</summary>
    public readonly struct NearbyBuildingInfo
    {
        internal NearbyBuildingInfo(int id, eStructs type, int owner, int distanceInTiles)
        {
            BuildingId = id;
            BuildingType = type;
            OwnerPlayerId = owner;
            DistanceInTiles = distanceInTiles;
        }

        /// <summary>The one-based native building record ID. Each stockpile sector is a separate record.</summary>
        public int BuildingId { get; }
        /// <summary>The building type at the time of the read.</summary>
        public eStructs BuildingType { get; }
        /// <summary>The one-based owner at the time of the read, or zero if neutral or unresolved.</summary>
        public int OwnerPlayerId { get; }
        /// <summary>The minimum of max(abs(dx), abs(dy)) over the building's occupied tiles.</summary>
        public int DistanceInTiles { get; }
    }

    internal static unsafe class WorldTileQueries
    {
        internal static bool TryRead(GameTileManagerAPI tiles, int x, int y, out WorldTileInfo result)
        {
            result = default;
            if (tiles == null || tiles.GetTileManager() == IntPtr.Zero ||
                !TryReadBuilding(tiles, x, y, out result)) return false;
            if (result.IsFreeStandingWall)
                result = new WorldTileInfo(result.TileId, result.Flags, 0, 0, eStructs.STRUCT_NULL,
                    DecodeOwner(tiles.GetTilePlayerOwnerId(result.TileId)));
            return true;
        }

        // The row scanner has already validated the tile manager for its current slice.
        internal static bool TryReadBuilding(GameTileManagerAPI tiles, int x, int y, out WorldTileInfo result)
        {
            result = default;
            if (!tiles.IsTileInsideMapBounds(x, y)) return false;
            int id = tiles.GetTileId(x, y);
            if (!tiles.IsValidTileId(id)) return false;

            var flags = tiles.GetTilePropertyFlag(id);
            int registeredId = tiles.GetTileBuildingId(id);
            var unassigned = new WorldTileInfo(id, flags, registeredId, 0, eStructs.STRUCT_NULL, 0);
            // Vanilla's connection cross has no StructureGrid ID. The alpha layer contains its
            // sector reference only in this context, and removal clears the flags and reference.
            int buildingId = unassigned.IsStockpileConnection ? tiles.GetAlphaGfxLayer()[id] : registeredId;
            if (BuildingAccess.TryGetById(buildingId, out GameBuilding* building, out _) &&
                building->r_GlobalId != 0 && building->r_AliveState == AliveState.IsAlive &&
                (!unassigned.IsStockpileConnection ||
                    IsExpectedStockpileSector(x, y, building->r_TilePositionXBegin, building->r_TilePositionYBegin,
                        building->r_BuildingType, building->r_PlayerIdOwner, tiles.GetTilePlayerOwnerId(id))))
            {
                int owner = building->r_PlayerIdOwner;
                if (owner > GamePlayerManagerAPI.MAX_PLAYERS) owner = 0;
                result = new WorldTileInfo(id, flags, registeredId, buildingId, building->r_BuildingType, owner);
                return true;
            }

            result = unassigned;
            return true;
        }

        internal static int DecodeOwner(byte raw) => (raw & 7) + 1; // Packed zero-based player; upper bits describe tile state.

        internal static bool IsExpectedStockpileSector(int x, int y, int sectorX, int sectorY,
            eStructs type, int owner, byte rawOwner)
        {
            // The constructor assigns the cross to one of four 2-by-2 sectors in a 5-by-5 site.
            // Check the established bounded sector neighbourhood before trusting a reused slot.
            return type == eStructs.STRUCT_GOODS_YARD && owner == DecodeOwner(rawOwner) &&
                x - sectorX >= -3 && x - sectorX <= 4 && y - sectorY >= -3 && y - sectorY <= 4;
        }

        internal delegate bool ReadTile(int x, int y, out WorldTileInfo tile);

        internal static bool TryFindBuildings(GameTileManagerAPI tiles, int x, int y, int radius,
            out IReadOnlyList<NearbyBuildingInfo> buildings) =>
            TryFindBuildings(x, y, radius, (int tileX, int tileY, out WorldTileInfo tile) =>
                TryRead(tiles, tileX, tileY, out tile), out buildings);

        internal static bool TryFindBuildings(int x, int y, int radius, ReadTile read,
            out IReadOnlyList<NearbyBuildingInfo> buildings)
        {
            buildings = null;
            if (radius < 0 || !read(x, y, out _)) return false;

            int minX = (int)Math.Max(0, (long)x - radius);
            int maxX = (int)Math.Min(GameTileManagerAPI.MAX_WIDTH - 1, (long)x + radius);
            int minY = (int)Math.Max(0, (long)y - radius);
            int maxY = (int)Math.Min(GameTileManagerAPI.MAX_HEIGHT - 1, (long)y + radius);
            var nearest = new Dictionary<int, NearbyBuildingInfo>();
            for (int tileY = minY; tileY <= maxY; tileY++)
            {
                for (int tileX = minX; tileX <= maxX; tileX++)
                {
                    if (!read(tileX, tileY, out var tile) || tile.BuildingId == 0) continue;
                    int distance = Math.Max(Math.Abs(tileX - x), Math.Abs(tileY - y));
                    if (!nearest.TryGetValue(tile.BuildingId, out var existing) || distance < existing.DistanceInTiles)
                        nearest[tile.BuildingId] = new NearbyBuildingInfo(tile.BuildingId, tile.BuildingType, tile.OwnerPlayerId, distance);
                }
            }

            var result = new List<NearbyBuildingInfo>(nearest.Values);
            result.Sort((left, right) =>
            {
                int order = left.DistanceInTiles.CompareTo(right.DistanceInTiles);
                return order != 0 ? order : left.BuildingId.CompareTo(right.BuildingId);
            });
            buildings = result.AsReadOnly();
            return true;
        }
    }
}
