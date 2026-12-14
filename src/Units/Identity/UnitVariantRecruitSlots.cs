using APIShared.Units.AiMilitary.Native;

namespace APIShared.Units
{
    // Pure rules: which lord-file field and position an AI recruit is for (build 24816905). No game access.
    //
    // 0x40740 (one AI player's recruitment pass) reads one entry per recruit:
    //   moat work (R12D set, lord moat_diggers > 0 and moat digger group short; needs a barracks, mercenary post or palisade,
    //       0x40A33): moat_digger_type (lord +0x164); the unit gets role 5 (0x29360).
    //   pass 0 defence: defensive_troops[PB+0x3100], pass 1 raid: harrasment_troops[PB+0x3104]; the cursor is stored as
    //       entry + 1 before the type test (0x409F9, 0x40AE1); roles 1/4 (0x291F0, 0x29430) and 2 (0x292F0).
    //   pass 2 siege: 0x2CE40 picks a subrole at random among the siege groups still short (table 0x2CEDA0: 0xA..0x14),
    //       0x2D120 maps it to a type: 0xA engineer, 0xB siege_moat_troop (+0x240), 0xC type 0x49, 0xD siege_herring_troop
    //       (+0x248), 0xE ladderman, 0xF tunneler, 0x10 siege_storm_troop (+0x25C), 0x11 siege_cover_troop (+0x268),
    //       0x12 siege_shock_troop (+0x274), 0x13 siege_reserve_troop (+0x27C), 0x14 siege_wall_troops[PB+0x3108] (+0x288,
    //       24 entries, wrap at 24 or an empty entry, cursor stored as entry + 1). The subrole stays at [rsp+0x30] and
    //       0x294B0 writes it as the unit's role.
    // 0x40230 recruits bodyguard_type (+0x15C, count +0x158, role 7) and 0x40430 economy_protection_type (+0x154, count
    // +0x150, role 6); both run right before 0x40740 from the AI tick (0x2AEB2, 0x2AEBC, 0x2AEC6). They are not sorties.
    internal static class UnitVariantRecruitSlots
    {
        internal const string Defence = "defensive_troops", Raid = "harrasment_troops", Wall = "siege_wall_troops",
            MoatDigger = "moat_digger_type", Bodyguard = "bodyguard_type", EconomyProtection = "economy_protection_type";
        internal const int RoleDefence = 1, RoleRaid = 2, RoleWallDefence = 4, RoleMoatDigger = 5, RoleEconomyProtection = 6,
            RoleBodyguard = 7;
        internal const int PassDefence = 0, PassRaid = 1, PassSiege = 2;
        internal const int SiegeEngineer = 0xA, SiegeMoat = 0xB, SiegeAssassin = 0xC, SiegeHerring = 0xD, SiegeLadder = 0xE,
            SiegeTunneler = 0xF, SiegeStorm = 0x10, SiegeCover = 0x11, SiegeShock = 0x12, SiegeReserve = 0x13,
            SiegeWall = AiRaidAdmissionNative.SiegeWall;
        internal const int ListLength = AiRaidAdmissionNative.VariantListLength, WallLength = AiRaidAdmissionNative.VariantWallLength;

        // The lord-file single field of a siege subrole; null for the wall list and the fixed-type subroles.
        internal static string SiegeField(int subrole)
        {
            switch (subrole)
            {
                case SiegeMoat: return "siege_moat_troop";
                case SiegeHerring: return "siege_herring_troop";
                case SiegeStorm: return "siege_storm_troop";
                case SiegeCover: return "siege_cover_troop";
                case SiegeShock: return "siege_shock_troop";
                case SiegeReserve: return "siege_reserve_troop";
                default: return null;
            }
        }

        // Subroles whose type is fixed by the game (engineer, 0x49, ladderman, tunneler): no lord-file entry.
        internal static bool IsFixedSiegeType(int subrole) =>
            subrole == SiegeEngineer || subrole == SiegeAssassin || subrole == SiegeLadder || subrole == SiegeTunneler;

        // Field and index of the entry a recorded recruit is for. True with a null field: the recruit is known but names no
        // lord-file entry (fixed siege type). False: the source cannot be told (the share rule decides).
        internal static bool TryLocate(int kind, bool moat, int pass, int subrole, int defenceCursor, int raidCursor, int wallCursor,
            out string field, out int index)
        {
            field = null; index = 0;
            switch (kind)
            {
                case AiRaidAdmissionNative.ContextBodyguard: field = Bodyguard; return true;
                case AiRaidAdmissionNative.ContextEconomyProtection: field = EconomyProtection; return true;
                case AiRaidAdmissionNative.ContextRecruitment: break;
                default: return false;
            }
            if (moat) { field = MoatDigger; return true; }
            if (pass == PassDefence) return Entry(Defence, defenceCursor, ListLength, out field, out index);
            if (pass == PassRaid) return Entry(Raid, raidCursor, ListLength, out field, out index);
            if (pass != PassSiege) return false;
            if (subrole == SiegeWall) return Entry(Wall, wallCursor, WallLength, out field, out index);
            field = SiegeField(subrole);
            return field != null || IsFixedSiegeType(subrole);
        }

        // The game stores a list cursor as entry + 1 before it recruits the entry.
        private static bool Entry(string list, int cursor, int length, out string field, out int index)
        {
            field = null; index = cursor - 1;
            if (index < 0 || index >= length) { index = 0; return false; }
            field = list;
            return true;
        }

        // The field of a unit by its role (unit raw +0xA82) after the group assignment; lists need their cursor replayed.
        internal static string FieldOfRole(int role)
        {
            switch (role)
            {
                case RoleDefence: case RoleWallDefence: return Defence;
                case RoleRaid: return Raid;
                case RoleMoatDigger: return MoatDigger;
                case RoleEconomyProtection: return EconomyProtection;
                case RoleBodyguard: return Bodyguard;
                case SiegeWall: return Wall;
                default: return SiegeField(role);
            }
        }

        internal static bool IsList(string field) => field == Defence || field == Raid || field == Wall;

        // Slot of the variant admission table (AiRaidAdmissionNative) for a lord-file entry; -1 when the game reads none there.
        internal static int AdmissionSlot(string field, int index)
        {
            switch (field)
            {
                case Defence: return index >= 0 && index < ListLength ? index : -1;
                case Raid: return index >= 0 && index < ListLength ? AiRaidAdmissionNative.VariantRaidSlot + index : -1;
                case Wall: return index >= 0 && index < WallLength ? AiRaidAdmissionNative.VariantWallSlot + index : -1;
                case MoatDigger: return index == 0 ? AiRaidAdmissionNative.VariantMoatDiggerSlot : -1;
                case Bodyguard: return index == 0 ? AiRaidAdmissionNative.VariantBodyguardSlot : -1;
                case EconomyProtection: return index == 0 ? AiRaidAdmissionNative.VariantEconomyProtectionSlot : -1;
            }
            if (index != 0) return -1;
            for (int subrole = AiRaidAdmissionNative.SiegeFirstSingle; subrole <= AiRaidAdmissionNative.SiegeLastSingle; subrole++)
                if (SiegeField(subrole) == field) return AiRaidAdmissionNative.VariantSiegeSlot + subrole - AiRaidAdmissionNative.SiegeFirstSingle;
            return -1;
        }

        // Fields whose entries the admission table carries, in slot order; the guards are also read outside 0x40740.
        internal static readonly string[] AdmittedFields = { Defence, Raid, MoatDigger, "siege_moat_troop", "siege_herring_troop",
            "siege_storm_troop", "siege_cover_troop", "siege_shock_troop", "siege_reserve_troop", Wall, Bodyguard, EconomyProtection };
        internal static readonly string[] GuardFields = { Bodyguard, EconomyProtection };

        internal static string Describe(string field, int index) => IsList(field) ? field + "[" + index + "]" : field;
    }
}
