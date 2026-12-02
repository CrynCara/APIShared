using System;
using System.Collections.Generic;

namespace APIShared.Presentation
{
    /// <summary>How the game draws a sprite file: the material spriteLoader binds to it.</summary>
    internal enum LordVariantMaterialKind
    {
        /// <summary>Not a vanilla sprite file of the table below.</summary>
        Unknown,
        /// <summary><c>plainMaterials</c>: no team colour.</summary>
        Plain,
        /// <summary><c>Unlit/TeamColour</c> with the atlas mask: replacements need their own mask.</summary>
        TeamColour,
        /// <summary><c>Unlit/Foliage</c> with the atlas mask (trees); not supported for replacement.</summary>
        Foliage
    }

    /// <summary>
    /// The vanilla sprite files as the decompiled spriteLoader.SpriteLoad registers them (addGMFile calls):
    /// graphics group name, GM file and material. Available before the sprite loader runs, so registration can
    /// classify a package's files at plugin startup. The Script Extender's group names are the same strings.
    /// </summary>
    /// <remarks>Groups registered with <c>plainShader: true</c> draw with the shared plain material; every other
    /// group draws with a team-colour material built from its atlas mask (trees: foliage material).</remarks>
    internal static class LordVariantGmFiles
    {
        private static readonly Dictionary<int, LordVariantMaterialKind> Materials = new Dictionary<int, LordVariantMaterialKind>();
        private static readonly HashSet<int> UnitFiles = new HashSet<int>();
        private static readonly Dictionary<(int File, string Group), int> SlotOffsets =
            new Dictionary<(int File, string Group), int>();

        static LordVariantGmFiles()
        {
            const LordVariantMaterialKind P = LordVariantMaterialKind.Plain, T = LordVariantMaterialKind.TeamColour,
                F = LordVariantMaterialKind.Foliage;
            Add("tile_land8", Enums.GM.GM_LAND, P);
            Add("tile_sea8", Enums.GM.GM_SEA, P);
            Add("tile_buildings1", Enums.GM.GM_BUILDINGS1, P);
            Add("tile_buildings2", Enums.GM.GM_BUILDINGS2, P);
            Add("tile_workshops", Enums.GM.GM_WORKSHOPS, P);
            Add("tile_land3", Enums.GM.GM_MISC_LAND, P);
            Add("tile_farmland", Enums.GM.GM_FARMLAND, P);
            Add("tile_goods", Enums.GM.GM_GOODS, P);
            Add("tile_churches", Enums.GM.GM_CHURCHS, P);
            Add("tile_castle", Enums.GM.GM_CASTLES, P);
            Add("tile_land_macros", Enums.GM.GM_MACRO_LAND, P);
            Add("tile_rocks8", Enums.GM.GM_ROCKS, P);
            Add("tile_land_and_stones", Enums.GM.GM_LAND_AND_STONES, P);
            Add("killing_pits", Enums.GM.GM_KILLING_PITS, P);
            Add("pitch_ditches", Enums.GM.GM_PITCH_DITCHES, P);
            Add("tile_ruins", Enums.GM.GM_TILE_RUINS, P);
            Add("tile_sea_new_01", Enums.GM.GM_NEW_SEA, P);
            Add("tile_sea_shore", Enums.GM.GM_NEW_SEA, P, 2167);
            Add("tile_flatties", Enums.GM.GM_TILE_FLATTIES, P);
            Add("tile_chevrons", Enums.GM.GM_PILLARS, P);
            Add("tile_cliffs", Enums.GM.GM_CLIFFS, P);
            Add("tile_walls", Enums.GM.GM_WALLS, P);
            Add("Tree_Oak", Enums.GM.GM_TREE_OAK, F);
            Add("tree_pine", Enums.GM.GM_TREE_PINE, F);
            Add("tree_shrub1", Enums.GM.GM_TREE_SHRUB1, F);
            Add("tree_shrub2", Enums.GM.GM_TREE_SHRUB2, F);
            Add("tree_apple", Enums.GM.GM_TREE_APPLE, F);
            Add("tree_birch", Enums.GM.GM_TREE_BIRCH, F);
            Add("Tree_Chestnut", Enums.GM.GM_TREE_CHESTNUT, F);
            Add("body_fighting_monk", Enums.GM.GM_BODY_FIGHTING_MONK, T);
            Add("body_temple_guard", Enums.GM.GM_BODY_TEMPLE_GUARD, T);
            Add("body_knight", Enums.GM.GM_BODY_KNIGHT, T);
            Add("body_ladder_bearer", Enums.GM.GM_BODY_LADDERMAN, T);
            Add("body_pikeman", Enums.GM.GM_BODY_PIKEMAN, T);
            Add("body_pitch_worker", Enums.GM.GM_BODY_PITCHWORKER, T);
            Add("body_tunnelor", Enums.GM.GM_BODY_TUNNELER, T);
            Add("body_armourer", Enums.GM.GM_BODY_ARMOURER, T);
            Add("body_healer", Enums.GM.GM_BODY_HEALER, T);
            Add("body_ballista", Enums.GM.GM_BODY_BALLISTA, T);
            Add("body_battering_ram", Enums.GM.GM_BODY_BATTERING_RAM, T);
            Add("body_catapult", Enums.GM.GM_BODY_CATAPULT, T);
            Add("body_mangonel", Enums.GM.GM_BODY_MANGONEL, T);
            Add("body_siege_tower", Enums.GM.GM_BODY_SIEGE_TOWER, P);
            Add("body_trebutchet", Enums.GM.GM_BODY_TREBUCHET, T);
            Add("body_lion", Enums.GM.GM_BODY_LION, P);
            Add("body_rabbit", Enums.GM.GM_BODY_RABBIT, T);
            Add("body_fireman", Enums.GM.GM_BODY_FIREMAN, T);
            Add("body_animal_burning_big", Enums.GM.GM_BODY_ANIMAL_BURNING_BIG, P);
            Add("body_animal_burning_small", Enums.GM.GM_BODY_ANIMAL_BURNING_SMALL, P);
            Add("body_archer", Enums.GM.GM_BODY_ARCHER, T);
            Add("body_baker", Enums.GM.GM_BODY_BAKER, T);
            Add("body_blacksmith", Enums.GM.GM_BODY_BLACKSMITH, T);
            Add("body_boy", Enums.GM.GM_BODY_BOY, T);
            Add("body_brewer", Enums.GM.GM_BODY_BREWER, T);
            Add("body_chicken", Enums.GM.GM_BODY_CHICKEN, T);
            Add("body_chicken_brown", Enums.GM.GM_BODY_CHICKEN_BROWN, T);
            Add("body_crossbowman", Enums.GM.GM_BODY_CROSSBOWMAN, T);
            Add("body_cow", Enums.GM.GM_BODY_COW, T);
            Add("body_deer", Enums.GM.GM_BODY_DEER, T);
            Add("body_dog", Enums.GM.GM_BODY_DOG, T);
            Add("body_drunkard", Enums.GM.GM_BODY_DRUNKARD, T);
            Add("body_farmer", Enums.GM.GM_BODY_FARMER, T);
            Add("body_fire_eater", Enums.GM.GM_BODY_FIREEATER, T);
            Add("body_fletcher", Enums.GM.GM_BODY_FLETCHER, T);
            Add("body_ghost", Enums.GM.GM_BODY_GHOST, T);
            Add("body_girl", Enums.GM.GM_BODY_GIRL, T);
            Add("body_horse_trader", Enums.GM.GM_BODY_TRADER_HORSE, T);
            Add("body_hunter", Enums.GM.GM_BODY_HUNTER, T);
            Add("body_innkeeper", Enums.GM.GM_BODY_INNKEEPER, T);
            Add("body_iron_miner", Enums.GM.GM_BODY_IRONMINER, T);
            Add("body_jester", Enums.GM.GM_BODY_JESTER, T);
            Add("body_juggler", Enums.GM.GM_BODY_JUGGLER, T);
            Add("body_lady", Enums.GM.GM_BODY_LADY, T);
            Add("body_lord", Enums.GM.GM_BODY_LORD, T);
            Add("body_maceman", Enums.GM.GM_BODY_MACEMAN, T);
            Add("body_man_burning", Enums.GM.GM_BODY_BURNING_MAN, T);
            Add("body_miller", Enums.GM.GM_BODY_MILLER, T);
            Add("body_mother", Enums.GM.GM_BODY_MOTHER, T);
            Add("body_ox", Enums.GM.GM_BODY_OXCART, T);
            Add("body_peasant", Enums.GM.GM_BODY_PEASANT, T);
            Add("body_poleturner", Enums.GM.GM_BODY_POLETURNER, T);
            Add("body_priest", Enums.GM.GM_BODY_PRIEST, T);
            Add("body_shield", Enums.GM.GM_BODY_SHIELD, T);
            Add("body_siege_engineer", Enums.GM.GM_BODY_SIEGE_ENGINEER, T);
            Add("body_spearman", Enums.GM.GM_BODY_SPEARMAN, T);
            Add("body_stonemason", Enums.GM.GM_BODY_STONEMASON, T);
            Add("body_swordsman", Enums.GM.GM_BODY_SWORDSMAN, T);
            Add("body_tanner", Enums.GM.GM_BODY_TANNER, T);
            Add("body_trader", Enums.GM.GM_BODY_TRADER, T);
            Add("body_woodcutter", Enums.GM.GM_BODY_WOODCUTTER, T);
            Add("body_arab_shortbow", Enums.GM.GM_BODY_ARAB_BOW, T);
            Add("body_arab_assasin", Enums.GM.GM_BODY_ARAB_ASSASIN, T);
            Add("body_horse_archer", Enums.GM.GM_BODY_ARAB_HORSE, T);
            Add("body_horse_archer_top", Enums.GM.GM_BODY_ARAB_HORSEMAN, T);
            Add("body_arab_grenadier", Enums.GM.GM_BODY_ARAB_GRENADIER, T);
            Add("body_sapper", Enums.GM.GM_BODY_BEDOUIN_SAPPER, T);
            Add("body_bedouin_healer", Enums.GM.GM_BODY_BEDOUIN_HEALER, T);
            Add("body_eunuch", Enums.GM.GM_BODY_BEDOUIN_EUNUCH, T);
            Add("body_ambusher", Enums.GM.GM_BODY_BEDOUIN_AMBUSHER, T);
            Add("body_arab_slave", Enums.GM.GM_BODY_ARAB_SLAVE, T);
            Add("body_arab_slinger", Enums.GM.GM_BODY_ARAB_SLINGER, T);
            Add("body_arab_swordsman", Enums.GM.GM_BODY_ARAB_SWORDSMAN, T);
            Add("body_arab_ballista", Enums.GM.GM_BODY_ARAB_BALLISTA, T);
            Add("assasin_rope", Enums.GM.GM_ASSASIN_ROPE, P);
            Add("tree_cactii", Enums.GM.GM_TREE_CACTII, P);
            Add("anim_crusader_flag", Enums.GM.GM_ANIM_CRUSADER_FLAG, T);
            Add("anim_arab_flag", Enums.GM.GM_ANIM_ARAB_FLAG, T);
            Add("body_info", Enums.GM.GM_BODY_INFO, P);
            Add("body_wolf", Enums.GM.GM_BODY_WOLF, P);
            Add("body_saladin", Enums.GM.GM_BODY_ARABIC_LORD, T);
            Add("body_camel", Enums.GM.GM_BODY_CAMEL, T);
            Add("body_camel_lancer", Enums.GM.GM_BODY_BEDOUIN_CAMEL_LANCER, T);
            Add("body_missile_firepot", Enums.GM.GM_BODY_MISSILE_FIREPOT, P);
            Add("body_skirmisher", Enums.GM.GM_BODY_BEDOUIN_SKIRMISHER, T);
            Add("body_heavy_camel", Enums.GM.GM_BODY_BEDOUIN_HEAVY_CAMEL, T);
            Add("body_demolisher", Enums.GM.GM_BODY_BEDOUIN_DEMOLISHER, T);
            Add("body_javelin", Enums.GM.GM_BODY_JAVELIN, P);
            Add("body_goat", Enums.GM.GM_BODY_GOAT, T);
            Add("body_hyena", Enums.GM.GM_BODY_HYENA, T);
            Add("body_crocodile", Enums.GM.GM_BODY_CROCODILE, T);
            Add("body_condor", Enums.GM.GM_BODY_CONDOR, P);
            Add("body_bedouin_lord", Enums.GM.GM_BODY_BEDOUIN_LORD, T);
            Add("body_imam", Enums.GM.GM_BODY_IMAM, T);
            Add("body_scribe_lord", Enums.GM.GM_BODY_SCRIBE_LORD, T);
            Add("body_lord_female", Enums.GM.GM_BODY_LORD_FEMALE, T);
            Add("body_bessie", Enums.GM.GM_BODY_LORD_BESSY, T);
            Add("body_arab_lord_female", Enums.GM.GM_BODY_ARABIC_LORD_FEMALE, T);
            Add("body_bedouin_lord_female", Enums.GM.GM_BODY_BEDOUIN_LORD_FEMALE, T);
            Add("body_brazier", Enums.GM.GM_BODY_BRAZIER, P);
            Add("body_disease", Enums.GM.GM_BODY_DISEASE, P);
            Add("body_fire", Enums.GM.GM_BODY_FIRE, P);
            Add("body_fire2", Enums.GM.GM_BODY_FIRE2, P);
            Add("body_crow", Enums.GM.GM_BODY_CROW, P);
            Add("body_missile", Enums.GM.GM_BODY_MISSILE, P);
            Add("body_missile_2", Enums.GM.GM_BODY_MISSILE_2, P);
            Add("body_missile_cow", Enums.GM.GM_BODY_MISSILE_COW, P);
            Add("body_missile_fire", Enums.GM.GM_ANIM_MISSILE_FIRE, P);
            Add("body_seagull", Enums.GM.GM_BODY_SEAGULL, P);
            Add("body_splash", Enums.GM.GM_BODY_SPLASH, P);
            Add("body_steam", Enums.GM.GM_BODY_STEAM, P);
            Add("body_gate", Enums.GM.GM_BODY_GATE, P);
            Add("body_tent", Enums.GM.GM_BODY_TENT, T);
            Add("rock_chips", Enums.GM.GM_ROCK_CHIPS, P);
            Add("oil_dropped", Enums.GM.GM_BODY_OIL, P);
            Add("cracks", Enums.GM.GM_CRACKS, P);
            Add("puff of smoke", Enums.GM.GM_PUFF_OF_SMOKE, P);
            Add("blast3", Enums.GM.GM_BLAST, P);
            Add("smoke-30x30", Enums.GM.GM_SMOKE_ANIMS, P);
            Add("anim_armourer", Enums.GM.GM_ARMOURER_ANIMS, T);
            Add("anim_baker", Enums.GM.GM_WORKSHOP_BAKER_ANIMS, T);
            Add("anim_blacksmith", Enums.GM.GM_WORKSHOP_SMITH_ANIMS, T);
            Add("anim_boiled_oil", Enums.GM.GM_OIL_ANIMS, P);
            Add("anim_brewer", Enums.GM.GM_WORKSHOP_BREW_ANIMS, T);
            Add("anim_buildings2", Enums.GM.GM_BUILDING_ANIMS2, P);
            Add("anim_castle", Enums.GM.GM_CASTLE_ANIMS, P);
            Add("anim_chopping_block", Enums.GM.GM_ANIM_CHOPPING_BLOCK, T);
            Add("anim_dancing_bear", Enums.GM.GM_ANIM_DANCING_BEAR, P);
            Add("anim_dog_cage", Enums.GM.GM_ANIM_DOG_CAGE, T);
            Add("anim_drawbridge", Enums.GM.GM_DRAWBRIDGE_ANIMS, P);
            Add("anim_ducking_stool", Enums.GM.GM_ANIM_DUNKING_STOOL, T);
            Add("anim_dungeon", Enums.GM.GM_ANIM_DUNGEON, T);
            Add("anim_farmer", Enums.GM.GM_FARMER_ANIMS, T);
            Add("anim_flags", Enums.GM.GM_FLAG_ANIMS, T);
            Add("anim_flag_small", Enums.GM.GM_ANIM_FLAG_SMALL, T);
            Add("anim_fletcher", Enums.GM.GM_FLETCHER_ANIMS, T);
            Add("anim_gallows", Enums.GM.GM_GALLOWS_ANIMS, P);
            Add("anim_gibbet", Enums.GM.GM_ANIM_GIBBET, T);
            Add("anim_goods", Enums.GM.GM_GOODS_ANIMS, P);
            Add("anim_heads", Enums.GM.GM_ANIM_HEADS, P);
            Add("anim_healer", Enums.GM.GM_ANIM_HEALER, P);
            Add("anim_hunter", Enums.GM.GM_HUNTER_ANIMS, T);
            Add("anim_inn", Enums.GM.GM_ANIM_INN, T);
            Add("anim_iron_miner", Enums.GM.GM_MINE_ANIMS, T);
            Add("anim_killing_pits", Enums.GM.GM_ANIM_KILLING_PITS, P);
            Add("anim_market", Enums.GM.GM_ANIM_MARKET, T);
            Add("anim_maypole", Enums.GM.GM_MAYPOLE_ANIMS, T);
            Add("anim_pitch_dugout", Enums.GM.GM_PITCH_ANIMS, T);
            Add("anim_poleturner", Enums.GM.GM_WORKSHOP_POLE_ANIMS, T);
            Add("anim_quarry", Enums.GM.GM_QUARRY_ANIMS, T);
            Add("anim_rack", Enums.GM.GM_ANIM_RACK, T);
            Add("anim_shields", Enums.GM.GM_SHEILD_ANIMS, T);
            Add("anim_stables", Enums.GM.GM_STABLE_ANIMS, T);
            Add("anim_stake", Enums.GM.GM_ANIM_STAKE, T);
            Add("anim_stocks", Enums.GM.GM_ANIM_STOCKS, T);
            Add("anim_tanner", Enums.GM.GM_WORKSHOP_TANNER_ANIMS, T);
            Add("anim_tunnelors_guild", Enums.GM.GM_ANIM_TUNNELERS_GUILD, P);
            Add("anim_tunnels", Enums.GM.GM_ANIM_TUNNELS, T);
            Add("anim_whitecaps_wave", Enums.GM.GM_ANIM_WHITECAPS, P);
            Add("anim_windmill", Enums.GM.GM_WINDMILL_ANIMS, T);
            Add("anim_woodcutter", Enums.GM.GM_WOODCUTTER_ANIMS, T);
            Add("float_pop_circ-1", Enums.GM.GM_FLOAT_POP_CIRC, P);
            Add("float_pop_circ-2", Enums.GM.GM_FLOAT_POP_CIRC_2, P);
            Add("floats", Enums.GM.GM_FLOATS, P);
            Add("floats_new", Enums.GM.GM_FLOATS_NEW, P);
            Add("cursors", Enums.GM.GM_CURSORS, P);
        }

        // The first registration of a file decides its material (spriteLoader.addGMFile: first sprite found).
        // A body_* group marks its file as a unit file, the same rule as LordVariantGameWorld.IsUnitFile.
        private static void Add(string group, Enums.GM file, LordVariantMaterialKind kind, int slotOffset = 0)
        {
            int id = (int)file;
            SlotOffsets[(id, group.ToLowerInvariant())] = slotOffset;
            if (!Materials.ContainsKey(id)) Materials.Add(id, kind);
            if (group.StartsWith(LordVariantPackageFolder.UnitGroupPrefix, StringComparison.OrdinalIgnoreCase)) UnitFiles.Add(id);
        }

        // A normal frame carries its group's local image number. The second new-sea group
        // is the only occupied GM group whose loader registration uses a nonzero offset.
        internal static bool TryGetCanonicalSlot(int file, string frame, out int slot)
        {
            slot = -1;
            if (!LordVariantFrameNames.TrySplit(frame, out string group, out int image) ||
                !SlotOffsets.TryGetValue((file, group), out int offset) || image > int.MaxValue - offset)
                return false;
            slot = image + offset;
            return true;
        }

        /// <summary>The material the game draws a vanilla file with; Unknown for files outside the table.</summary>
        internal static LordVariantMaterialKind MaterialOf(int file) =>
            Materials.TryGetValue(file, out LordVariantMaterialKind kind) ? kind : LordVariantMaterialKind.Unknown;

        /// <summary>True for files drawn with the team-colour material (most units, flags and many building animations).</summary>
        internal static bool UsesTeamColour(int file) => MaterialOf(file) == LordVariantMaterialKind.TeamColour;

        /// <summary>True for unit body files (group names starting with <c>body_</c>), team-colour or plain.</summary>
        internal static bool IsUnitFile(int file) => UnitFiles.Contains(file);
    }
}
