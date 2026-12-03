namespace APIShared.Automation
{
    /// <summary>Where a sprite returned by the automation sprite queries is drawn.</summary>
    public enum DrawnSpriteLayer
    {
        /// <summary>The tile image of a map cell (tilemap cell layer 0): ground, a building part or another
        /// tile graphic, including debug tile images the game currently shows instead.</summary>
        Tile,
        /// <summary>The overlay of a map cell (tilemap cell layer 1), which the game uses for the chevron
        /// (raised-edge) image. It is empty where the game draws no chevron.</summary>
        Chevron,
        /// <summary>The body renderer of a unit, animal or other moving object.</summary>
        UnitBody
    }

    /// <summary>A read-only description of one currently drawn sprite.</summary>
    /// <remarks>A Vanilla sprite is one of the game's own sprite objects, loaded from its resources, in a slot of a
    /// sprite file (GM) table, including alternate frames. Art that other mods append to those tables or swap into
    /// existing slots is not Vanilla, even with the game's name or file and image number.</remarks>
    public sealed class DrawnSpriteInfo
    {
        internal DrawnSpriteInfo(string spriteName, string textureName, bool isVanilla, int file, int image,
            DrawnSpriteLayer layer)
        {
            SpriteName = spriteName ?? string.Empty;
            TextureName = textureName ?? string.Empty;
            IsVanilla = isVanilla;
            File = isVanilla ? file : -1;
            Image = isVanilla ? image : -1;
            Layer = layer;
        }

        /// <summary>The drawn sprite's name, or an empty string.</summary>
        public string SpriteName { get; }
        /// <summary>The name of the drawn sprite's texture, or an empty string.</summary>
        public string TextureName { get; }
        /// <summary>True when the drawn sprite is one of the game's own sprites in the table of <see cref="File"/>;
        /// art appended or swapped into the game's tables by other mods is not Vanilla.</summary>
        /// <remarks>False does not necessarily mean mod art: the game's own sprites outside its GM tables, such as
        /// the open-tile fallback ("XXXSH1 Big Tile"), "Debug Logic" images and debug tile overlays, are not Vanilla
        /// in this sense either.</remarks>
        public bool IsVanilla { get; }
        /// <summary>The sprite file (GM number) of a Vanilla sprite; -1 otherwise.</summary>
        public int File { get; }
        /// <summary>The zero-based GM table slot of a Vanilla sprite, or -1 otherwise. If the same sprite
        /// occupies several slots, the first match in file and slot order is returned, checking the primary
        /// table before the alternate table. Paint callbacks can receive a different, requested image number.</summary>
        public int Image { get; }
        /// <summary>Where the sprite is drawn.</summary>
        public DrawnSpriteLayer Layer { get; }
    }
}
