using APIShared;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Pathfinding
{
    /// <summary>Copied native ladder endpoints and their current path components. Read on the simulation
    /// thread while holding the engine monitor. Read again after topology changes.</summary>
    public readonly struct LadderGeometry
    {
        // State 3 and the foot marker are written by the audited native ladderman update.
        private const ushort InstalledState = 3;
        private const TilePropertyFlag FootMarker = TilePropertyFlag.Unknown23;
        private const TilePropertyFlag CrestMask =
            TilePropertyFlag.IsWall | TilePropertyFlag.CrenelatedHigh | TilePropertyFlag.GoodsyardRelated;

        /// <summary>Packed tile at the ladder foot.</summary>
        public readonly int Foot;
        /// <summary>Packed tile at the ladder exit.</summary>
        public readonly int Crest;
        /// <summary>Player that controls the ladder.</summary>
        public readonly int Owner;
        /// <summary>Current path component of the foot.</summary>
        public readonly int FootComponent;
        /// <summary>Current path component of the crest.</summary>
        public readonly int CrestComponent;
        private readonly int footX;
        private readonly int footY;
        private readonly int crestX;
        private readonly int crestY;
        private readonly int direction;

        private LadderGeometry(int foot, int crest, int owner, int footComponent, int crestComponent,
            int footX, int footY, int crestX, int crestY, int direction)
        {
            Foot = foot;
            Crest = crest;
            Owner = owner;
            FootComponent = footComponent;
            CrestComponent = crestComponent;
            this.footX = footX;
            this.footY = footY;
            this.crestX = crestX;
            this.crestY = crestY;
            this.direction = direction;
        }

        // Called in the simulation context. The native placement already stored its orientation.
        // Resolve current components from the two tiles so region renumbering needs no record update.
        /// <summary>Reads an installed ladder with its foot marker and a wall crest.</summary>
        public static unsafe bool TryReadInstalled(int unitId, uint globalId, out LadderGeometry geometry)
            => TryRead(unitId, globalId, requireMarker: true, out geometry);

        /// <summary>Reads the placement before the engine sets the foot marker.</summary>
        public static unsafe bool TryReadPlacement(int unitId, uint globalId, out LadderGeometry geometry)
            => TryRead(unitId, globalId, requireMarker: false, out geometry);

        // The fields Vanilla's type-1 portal handler 0xD7D50 validates and writes each tick: same global id,
        // state 3, death marker zero (enabled), region A = component of the foot, B = component of foot +
        // direction offset. The handler does not test the crest's wall flags, so neither does this read.
        // The foot marker stands for "record not retired": 0x195110 clears it when the ladderman leaves state 3.
        /// <summary>Reads the endpoint criteria used by the native ladder portal refresh.</summary>
        public static unsafe bool TryReadPortalRecord(int unitId, uint globalId, out LadderGeometry geometry)
            => TryRead(unitId, globalId, requireMarker: true, out geometry, requireCrestWall: false);

        private static unsafe bool TryRead(int unitId, uint globalId, bool requireMarker,
            out LadderGeometry geometry, bool requireCrestWall = true)
        {
            geometry = default;
            if (!UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) ||
                unit->r_GlobalId != globalId || unit->r_UnitChimp != eChimps.CHIMP_TYPE_LADDERMAN ||
                unit->r_AIState != InstalledState || unit->r_IsKilledByProjectile != 0)
                return false;

            // Laddermen store the raw zero-based path direction in this field, not the Dircs ordinal.
            int direction = (short)unit->r_MovementDirection;
            if (!TryOffset(direction, out int dx, out int dy))
                return false;

            var tiles = GameTileManagerAPI.Instance;
            int x = unit->r_CurrentTilePositionX;
            int y = unit->r_CurrentTilePositionY;
            if (!tiles.IsTileInsideMapBounds(x, y) || !tiles.IsTileInsideMapBounds(x + dx, y + dy))
                return false;

            int foot = tiles.GetTileId(x, y);
            int crest = tiles.GetTileId(x + dx, y + dy);
            var components = GamePathingManagerAPI.Instance.GetPathComponentGrid();
            if ((uint)foot >= (uint)components.Length || (uint)crest >= (uint)components.Length)
                return false;

            if ((requireMarker && (tiles.GetTilePropertyFlag(foot) & FootMarker) == 0) ||
                (requireCrestWall && (tiles.GetTilePropertyFlag(crest) & CrestMask) != TilePropertyFlag.IsWall))
                return false;

            int footComponent = (short)components[foot];
            int crestComponent = (short)components[crest];
            geometry = new LadderGeometry(foot, crest, unit->r_ControllableForPlayerId,
                footComponent, crestComponent, x, y, x + dx, y + dy, direction);
            return true;
        }

        /// <summary>Returns the coordinates of the foot or crest selected by an endpoint tile.</summary>
        public (int X, int Y) GetEntryCoordinates(int entry) =>
            entry == Foot ? (footX, footY) : (crestX, crestY);

        /// <summary>Tile coordinates at the foot.</summary>
        public (int X, int Y) FootPosition => (footX, footY);
        /// <summary>Tile coordinates at the crest.</summary>
        public (int X, int Y) CrestPosition => (crestX, crestY);

        // The layout is consumed only through the alternate entries, outside the game's table.
        /// <summary>Creates a private climb record with caller-owned identity. This does not register a native portal.</summary>
        public PathConnectionRecord CreateClimbRecord(int ladderId, uint globalId, uint serial)
        {
            return new PathConnectionRecord
            {
                r_IsActive = 1,
                r_ConnectionClass = PathConnectionClass.LadderClimb,
                r_RecordGlobalId = serial,
                r_UnitId = ladderId,
                r_SubjectGlobalId = globalId,
                r_IsEnabledOrOpen = 1,
                r_EntryTilePositionX = footX,
                r_EntryTilePositionY = footY,
                r_EntryTileId = Foot,
                r_ExitTilePositionX = crestX,
                r_ExitTilePositionY = crestY,
                r_ExitTileId = Crest,
                r_PathComponentA = FootComponent,
                r_PathComponentB = CrestComponent,
                r_SubtypeOrOrientation = direction,
                r_OwnerOrAccessPlayerId = Owner,
                r_PathComponentC = -1
            };
        }

        /// <summary>Resolves an allowed directed climb between these two components for a player and unit type.</summary>
        public bool TryGetLeg(int playerId, eChimps unitType, int sourceComponent, int destinationComponent,
            out int entry, out int exit)
        {
            entry = exit = default;
            if (!ConnectsForPlayer(playerId, sourceComponent, destinationComponent) ||
                !APIShared.Pathfinding.UnitPathTraits.CanTypeUseConnection(unitType, PathConnectionClass.LadderClimb))
                return false;

            (entry, exit) = sourceComponent == FootComponent ? (Foot, Crest) : (Crest, Foot);
            return true;
        }

        /// <summary>Whether the two components are distinct endpoints and the player is allied to the ladder owner.</summary>
        public bool ConnectsForPlayer(int playerId, int sourceComponent, int destinationComponent)
        {
            var players = GamePlayerManagerAPI.Instance;
            return sourceComponent > 0 && destinationComponent > 0 && sourceComponent != destinationComponent &&
                ((sourceComponent == FootComponent && destinationComponent == CrestComponent) ||
                 (sourceComponent == CrestComponent && destinationComponent == FootComponent)) &&
                players.IsPlayerIdValid(playerId) && players.IsPlayerIdValid(Owner) &&
                players.IsPlayerAlliedTo(playerId, Owner);
        }

        // Audited against the eight direction pairs at RVA 0x2D2E50.
        /// <summary>Looks up the tile offset for the native zero-based ladder orientation.</summary>
        public static bool TryOffset(int direction, out int dx, out int dy)
        {
            (dx, dy) = direction switch
            {
                (int)PackedPathDirection.North => (0, -1),
                (int)PackedPathDirection.NorthEast => (1, -1),
                (int)PackedPathDirection.East => (1, 0),
                (int)PackedPathDirection.SouthEast => (1, 1),
                (int)PackedPathDirection.South => (0, 1),
                (int)PackedPathDirection.SouthWest => (-1, 1),
                (int)PackedPathDirection.West => (-1, 0),
                (int)PackedPathDirection.NorthWest => (-1, -1),
                _ => (0, 0)
            };
            return dx != 0 || dy != 0;
        }
    }
}
