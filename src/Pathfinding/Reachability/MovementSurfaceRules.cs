using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Pathfinding
{
    /// <summary>Destination surface restriction used by the movement search or by the physical next step.</summary>
    public enum MovementSurfaceClass
    {
        /// <summary>No restriction from these two surface predicates.</summary>
        Any = 0,
        /// <summary>The native large-unit search predicate.</summary>
        LargeSearch = 1,
        /// <summary>The stricter native physical next-step predicate.</summary>
        RestrictedMovement = 2
    }

    /// <summary>Shared, side-effect-free classification of native movement surfaces.</summary>
    public static class MovementSurfaceRules
    {
        private const byte Valid = 0x80, LargeAllowed = 1, RestrictedAllowed = 2;
        // Native machine masks shared by F32B0/DB650 and DCD60 (FBCB9319).
        private const uint WallOrElevated = 0x10000100u, Goodsyard = 2u;

        /// <summary>Classifies a tile from its native flags and building whitelist result.
        /// Bit 7 is validity, bit 0 permits large searches, and bit 1 permits restricted physical movement.</summary>
        public static byte EncodeTile(uint flags, int buildingId, bool whitelisted, bool valid = true)
        {
            if (!valid) return 0;
            bool ground = (flags & WallOrElevated) == 0;
            bool large = ground || (flags & Goodsyard) != 0 || whitelisted;
            // DCD60's goodsyard exception requires both bits and no linked building.
            bool restricted = ground || ((flags & 0x102u) == 0x102u && buildingId == 0) || whitelisted;
            return (byte)(Valid | (large ? LargeAllowed : 0) | (restricted ? RestrictedAllowed : 0));
        }

        /// <summary>Tests a classified destination tile. These rules restrict entry, not the starting tile.</summary>
        public static bool Allows(MovementSurfaceClass surface, byte metadata) =>
            surface == MovementSurfaceClass.Any ||
            ((metadata & Valid) != 0 &&
             (surface == MovementSurfaceClass.LargeSearch ? (metadata & LargeAllowed) != 0 :
              surface == MovementSurfaceClass.RestrictedMovement && (metadata & RestrictedAllowed) != 0));

        /// <summary>Resolves the combined search and physical-entry rule from a native type, the live search
        /// profile and the Extender's physical surface bypass. This pure calculation makes no game query.</summary>
        public static MovementSurfaceClass Resolve(int nativeType, int searchProfile, bool bypass)
        {
            if (!bypass)
            {
                // DCD60's complete switch. Profile and the independent SE override are live.
                switch (nativeType)
                {
                    case (int)eChimps.CHIMP_TYPE_KNIGHT:
                    case (int)eChimps.CHIMP_TYPE_LADDERMAN:
                    case (int)eChimps.CHIMP_TYPE_CATAPULT:
                    case (int)eChimps.CHIMP_TYPE_TREBUCHET:
                    case (int)eChimps.CHIMP_TYPE_SIEGE_TOWER:
                    case (int)eChimps.CHIMP_TYPE_BATTERING_RAM:
                    case (int)eChimps.CHIMP_TYPE_PORTABLE_SHIELD:
                    case (int)eChimps.CHIMP_TYPE_ARAB_HORSEMAN:
                    case (int)eChimps.CHIMP_TYPE_ARAB_BALLISTA:
                    case (int)eChimps.CHIMP_TYPE_BEDOUIN_CAMEL_LANCER:
                    case (int)eChimps.CHIMP_TYPE_BEDOUIN_HEAVY_CAMEL:
                        return MovementSurfaceClass.RestrictedMovement;
                }
            }
            return searchProfile == (int)PathfindingProfile.Large ? MovementSurfaceClass.LargeSearch : MovementSurfaceClass.Any;
        }
    }
}
