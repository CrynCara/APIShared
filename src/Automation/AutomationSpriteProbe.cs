namespace APIShared.Automation
{
    public sealed partial class AutomationRun
    {
        /// <summary>Reports the sprite currently drawn as the tile image of a game tile.</summary>
        /// <remarks>Same as the overload with <see cref="DrawnSpriteLayer.Tile"/>.</remarks>
        public bool TryGetDrawnTileSprite(int gameX, int gameY, out DrawnSpriteInfo info, out string reason) =>
            TryGetDrawnTileSprite(gameX, gameY, DrawnSpriteLayer.Tile, out info, out reason);

        /// <summary>Reports the sprite currently drawn on one layer of a game tile.</summary>
        /// <remarks>Read-only and Unity-thread only, with a current mission. The game tile is converted to the
        /// tilemap cell of the current view rotation with the game's own conversion, and the sprite is read from
        /// that cell's tilemap as Unity last refreshed it, so wait a frame after a change. A tile without a
        /// building reports its ground sprite. Returns false with a reason, without throwing, outside the map,
        /// without a mission or map, off the Unity thread, when no sprite is drawn on that layer, or when
        /// <paramref name="layer"/> is not <see cref="DrawnSpriteLayer.Tile"/> or
        /// <see cref="DrawnSpriteLayer.Chevron"/>. Each call scans the game's sprite tables once.</remarks>
        public bool TryGetDrawnTileSprite(int gameX, int gameY, DrawnSpriteLayer layer,
            out DrawnSpriteInfo info, out string reason) =>
            DrawnSpriteQuery.TryTile(new GameDrawnSpriteScene(() => CurrentMission != null), gameX, gameY, layer, out info, out reason);

        /// <summary>Reports the sprite currently drawn by the body renderer of a unit.</summary>
        /// <remarks>Read-only and Unity-thread only, with a current mission. Uses the game's renderer for the
        /// unit's (chimp) ID, which exists only while the unit is in the drawn area of the map. Flags, health
        /// bars and other attached renderers are not reported. Returns false with a reason, without throwing,
        /// when the unit is not drawn, without a mission or map, or off the Unity thread.</remarks>
        public bool TryGetDrawnUnitSprite(int unitId, out DrawnSpriteInfo info, out string reason) =>
            DrawnSpriteQuery.TryUnit(new GameDrawnSpriteScene(() => CurrentMission != null), unitId, out info, out reason);
    }
}
