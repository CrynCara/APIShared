using GM = SHCDESE.Interop.GM;

namespace APIShared.Presentation
{
    // Requested draw IDs are not necessarily indices into spriteLoader's GM tables.
    // These are the GM lookup arguments from the audited Assembly-CSharp SpriteMapping overloads.
    internal static class LordVariantPaintSlots
    {
        internal static bool TryGet(PaintSite site, int file, int image, out int slot)
        {
            slot = -1;
            if ((uint)file > ushort.MaxValue) return false;
            switch (site)
            {
                case PaintSite.Chevron:
                    if ((GM)file != GM.GM_PILLARS && (GM)file != GM.GM_CLIFFS && (GM)file != GM.GM_WALLS)
                        return false;
                    slot = image;
                    return true;
                case PaintSite.TileGraphic:
                    return TryGetTileSlot((GM)file, image, out slot);
                case PaintSite.BodySprite:
                    return TryGetBodySlot((GM)file, image, out slot);
                default:
                    return false;
            }
        }

        private static bool TryGetTileSlot(GM file, int image, out int slot)
        {
            slot = image;
            switch (file)
            {
                case GM.GM_SEA:
                    slot = LegacySeaSlot(image);
                    return true;
                case GM.GM_NEW_SEA:
                    if (image >= 1 && image < 1477) slot = (image - 1) % 246 + 1;
                    else if (image >= 2168 && image < 7064) slot = (image - 2168) % 816 + 2168;
                    return true;
                case GM.GM_BUILDINGS1:
                    if (image == 3 || image == 4) slot = 1;
                    else if (image == 7 || image == 8) slot = 5;
                    return true;
                case GM.GM_GOODS:
                case GM.GM_MACRO_LAND:
                case GM.GM_LAND:
                case GM.GM_BUILDINGS2:
                case GM.GM_WORKSHOPS:
                case GM.GM_MISC_LAND:
                case GM.GM_FARMLAND:
                case GM.GM_CHURCHS:
                case GM.GM_CASTLES:
                case GM.GM_ROCKS:
                case GM.GM_LAND_AND_STONES:
                case GM.GM_TILE_FLATTIES:
                case GM.GM_KILLING_PITS:
                case GM.GM_PITCH_DITCHES:
                case GM.GM_TILE_RUINS:
                case GM.GM_WALLS:
                    return true;
                default:
                    // Debug and open tile paths fetch a named sprite instead of a GM slot.
                    slot = -1;
                    return false;
            }
        }

        private static int LegacySeaSlot(int image)
        {
            if (image < 64)
            {
                int first = image >= 33 ? 5 : 1;
                return first + (image - first) % 4;
            }
            if (image < 150) return image >= 65 && image <= 104 ? 9 + (image - 65) / 8 : 1;
            if (image >= 205 && image <= 332) return FourFrameWaterGroup(image, 205);
            if (image >= 333 && image <= 340) return 333;
            if (image >= 533 && image <= 660) return FourFrameWaterGroup(image, 533);
            if (image >= 661 && image <= 668) return 661;
            if (image >= 669 && image <= 732) return 669 + (image - 669) % 8;
            if (image >= 733 && image <= 764) return 733 + (image - 733) % 4;
            return image >= 1805 ? 1805 + (image - 1805) % 60 : image;
        }

        private static int FourFrameWaterGroup(int image, int first)
        {
            int offset = image - first;
            return first + offset / 32 * 32 + offset % 4;
        }

        private static bool TryGetBodySlot(GM file, int image, out int slot)
        {
            slot = image;
            switch (file)
            {
                case GM.GM_FLOATS:
                case GM.GM_BUILDING_ANIMS2:
                case GM.GM_GOODS_ANIMS:
                case GM.GM_CASTLE_ANIMS:
                case GM.GM_ANIM_TUNNELERS_GUILD:
                case GM.GM_BODY_OIL:
                case GM.GM_CRACKS:
                case GM.GM_ROCK_CHIPS:
                case GM.GM_ASSASIN_ROPE:
                case GM.GM_BUILDINGS1:
                case GM.GM_BUILDINGS2:
                case GM.GM_WORKSHOPS:
                case GM.GM_CHURCHS:
                case GM.GM_CASTLES:
                    return true;
                case GM.GM_BODY_SEAGULL:
                    slot = image >= 145 ? 28 : image - 1;
                    return true;
                case GM.GM_BODY_CONDOR:
                    slot = image >= 209 ? 28 : image - 1;
                    return true;
                case GM.GM_FLOAT_POP_CIRC when image <= 101:
                case GM.GM_BODY_PEASANT:
                case GM.GM_BODY_ARCHER:
                case GM.GM_BODY_WOODCUTTER:
                case GM.GM_BODY_FLETCHER:
                case GM.GM_BODY_OXCART:
                case GM.GM_SMOKE_ANIMS:
                case GM.GM_QUARRY_ANIMS:
                case GM.GM_WINDMILL_ANIMS:
                case GM.GM_FLETCHER_ANIMS:
                case GM.GM_BODY_STONEMASON:
                case GM.GM_BODY_FARMER:
                case GM.GM_BODY_MISSILE:
                case GM.GM_BODY_LADDERMAN:
                case GM.GM_BODY_BAKER:
                case GM.GM_BODY_MILLER:
                case GM.GM_BODY_SPEARMAN:
                case GM.GM_BODY_PIKEMAN:
                case GM.GM_BODY_CROSSBOWMAN:
                case GM.GM_BODY_SWORDSMAN:
                case GM.GM_BODY_MACEMAN:
                case GM.GM_BODY_KNIGHT:
                case GM.GM_MINE_ANIMS:
                case GM.GM_WORKSHOP_BREW_ANIMS:
                case GM.GM_BODY_BREWER:
                case GM.GM_WORKSHOP_SMITH_ANIMS:
                case GM.GM_BODY_BLACKSMITH:
                case GM.GM_BODY_IRONMINER:
                case GM.GM_BODY_CATAPULT:
                case GM.GM_BODY_COW:
                case GM.GM_WORKSHOP_POLE_ANIMS:
                case GM.GM_PITCH_ANIMS:
                case GM.GM_WORKSHOP_BAKER_ANIMS:
                case GM.GM_WOODCUTTER_ANIMS:
                case GM.GM_DRAWBRIDGE_ANIMS:
                case GM.GM_WORKSHOP_TANNER_ANIMS:
                case GM.GM_BODY_PITCHWORKER:
                case GM.GM_BODY_POLETURNER:
                case GM.GM_BODY_TANNER:
                case GM.GM_FLAG_ANIMS:
                case GM.GM_BODY_TRADER_HORSE:
                case GM.GM_BODY_TRADER:
                case GM.GM_BODY_DRUNKARD:
                case GM.GM_BODY_TENT:
                case GM.GM_BODY_MANGONEL:
                case GM.GM_BODY_TREBUCHET:
                case GM.GM_BODY_SIEGE_ENGINEER:
                case GM.GM_FARMER_ANIMS:
                case GM.GM_BODY_HUNTER:
                case GM.GM_HUNTER_ANIMS:
                case GM.GM_BODY_DEER:
                case GM.GM_BODY_LION:
                case GM.GM_BODY_RABBIT:
                case GM.GM_BODY_CAMEL:
                case GM.GM_BODY_DOG:
                case GM.GM_BODY_PRIEST:
                case GM.GM_STABLE_ANIMS:
                case GM.GM_BODY_LADY:
                case GM.GM_BODY_LORD:
                case GM.GM_BODY_JESTER:
                case GM.GM_BODY_ARMOURER:
                case GM.GM_ARMOURER_ANIMS:
                case GM.GM_SHEILD_ANIMS:
                case GM.GM_BODY_TUNNELER:
                case GM.GM_CURSORS:
                case GM.GM_BODY_FIGHTING_MONK:
                case GM.GM_OIL_ANIMS:
                case GM.GM_GALLOWS_ANIMS:
                case GM.GM_MAYPOLE_ANIMS:
                case GM.GM_BODY_FIRE:
                case GM.GM_BODY_BURNING_MAN:
                case GM.GM_BODY_BALLISTA:
                case GM.GM_BODY_SHIELD:
                case GM.GM_BODY_MISSILE_2:
                case GM.GM_BODY_BATTERING_RAM:
                case GM.GM_BODY_SIEGE_TOWER:
                case GM.GM_BODY_STEAM:
                case GM.GM_BODY_CHICKEN:
                case GM.GM_BODY_MOTHER:
                case GM.GM_BODY_BOY:
                case GM.GM_BODY_GIRL:
                case GM.GM_ANIM_TUNNELS:
                case GM.GM_BODY_JUGGLER:
                case GM.GM_BODY_FIREEATER:
                case GM.GM_BODY_HEALER:
                case GM.GM_BODY_DISEASE:
                case GM.GM_BODY_MISSILE_COW:
                case GM.GM_BODY_GATE:
                case GM.GM_BODY_BRAZIER:
                case GM.GM_BLAST:
                case GM.GM_BODY_FIRE2:
                case GM.GM_ANIM_MISSILE_FIRE:
                case GM.GM_BODY_INNKEEPER:
                case GM.GM_BODY_CHICKEN_BROWN:
                case GM.GM_ANIM_MARKET:
                case GM.GM_ANIM_DUNKING_STOOL:
                case GM.GM_ANIM_DUNGEON:
                case GM.GM_ANIM_GIBBET:
                case GM.GM_ANIM_HEALER:
                case GM.GM_ANIM_STOCKS:
                case GM.GM_BODY_CROW:
                case GM.GM_PUFF_OF_SMOKE:
                case GM.GM_BODY_SPLASH:
                case GM.GM_ANIM_INN:
                case GM.GM_FLOATS_NEW:
                case GM.GM_ANIM_WHITECAPS:
                case GM.GM_ANIM_STAKE:
                case GM.GM_ANIM_KILLING_PITS:
                case GM.GM_ANIM_RACK:
                case GM.GM_ANIM_DOG_CAGE:
                case GM.GM_ANIM_DANCING_BEAR:
                case GM.GM_ANIM_CHOPPING_BLOCK:
                case GM.GM_BODY_FIREMAN:
                case GM.GM_BODY_ANIMAL_BURNING_BIG:
                case GM.GM_BODY_ANIMAL_BURNING_SMALL:
                case GM.GM_ANIM_HEADS:
                case GM.GM_BODY_GHOST:
                case GM.GM_ANIM_FLAG_SMALL:
                case GM.GM_BODY_ARAB_BOW:
                case GM.GM_BODY_ARAB_SLAVE:
                case GM.GM_BODY_ARAB_SLINGER:
                case GM.GM_BODY_ARAB_ASSASIN:
                case GM.GM_BODY_ARAB_HORSEMAN:
                case GM.GM_BODY_ARAB_SWORDSMAN:
                case GM.GM_BODY_ARAB_GRENADIER:
                case GM.GM_BODY_ARAB_BALLISTA:
                case GM.GM_BODY_ARAB_HORSE:
                case GM.GM_ANIM_CRUSADER_FLAG:
                case GM.GM_BODY_INFO:
                case GM.GM_BODY_WOLF:
                case GM.GM_BODY_ARABIC_LORD:
                case GM.GM_BODY_BEDOUIN_CAMEL_LANCER:
                case GM.GM_BODY_BEDOUIN_HEALER:
                case GM.GM_BODY_BEDOUIN_EUNUCH:
                case GM.GM_BODY_BEDOUIN_AMBUSHER:
                case GM.GM_BODY_BEDOUIN_SKIRMISHER:
                case GM.GM_BODY_BEDOUIN_HEAVY_CAMEL:
                case GM.GM_BODY_BEDOUIN_SAPPER:
                case GM.GM_BODY_BEDOUIN_DEMOLISHER:
                case GM.GM_BODY_MISSILE_FIREPOT:
                case GM.GM_BODY_JAVELIN:
                case GM.GM_BODY_GOAT:
                case GM.GM_BODY_HYENA:
                case GM.GM_BODY_CROCODILE:
                case GM.GM_BODY_IMAM:
                case GM.GM_BODY_BEDOUIN_LORD:
                case GM.GM_BODY_SCRIBE_LORD:
                case GM.GM_BODY_LORD_FEMALE:
                case GM.GM_BODY_TEMPLE_GUARD:
                case GM.GM_BODY_LORD_BESSY:
                case GM.GM_BODY_ARABIC_LORD_FEMALE:
                case GM.GM_BODY_BEDOUIN_LORD_FEMALE:
                case GM.GM_ANIM_ARAB_FLAG:
                case GM.GM_TREE_BIRCH:
                case GM.GM_TREE_PINE:
                case GM.GM_TREE_CHESTNUT:
                case GM.GM_TREE_OAK:
                case GM.GM_TREE_SHRUB1:
                case GM.GM_TREE_SHRUB2:
                case GM.GM_TREE_APPLE:
                case GM.GM_TREE_CACTII:
                    slot = image - 1;
                    return true;
                default:
                    // Named marker art and the cross-file float branch do not provide a slot in this file.
                    slot = -1;
                    return false;
            }
        }
    }
}
