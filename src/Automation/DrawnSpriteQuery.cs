using System;
using System.Collections.Generic;

namespace APIShared.Automation
{
    // Read-only access to what the game currently draws. The game adapter implements it on Unity; tests use
    // stand-ins. Members may throw; DrawnSpriteQuery turns every failure into a refusal.
    internal interface IDrawnSpriteScene<TSprite> where TSprite : class
    {
        // Null when sprites can be queried (Unity thread, current mission, game map), otherwise the reason.
        string CheckReady();
        // The sprite drawn in the tilemap cell of a game tile in the current view rotation.
        bool TryGetTileSprite(int gameX, int gameY, DrawnSpriteLayer layer, out TSprite sprite, out string reason);
        // The current sprite of the unit's body renderer.
        bool TryGetUnitSprite(int unitId, out TSprite sprite, out string reason);
        // The current sprite tables per sprite file (GM) and image (primary and alternate frames), which other
        // mods may extend or overwrite, and the set of sprite objects the game itself loaded from its resources.
        bool TryGetVanillaSprites(out TSprite[][] primary, out TSprite[][] alternate,
            out ICollection<TSprite> gameSprites, out string reason);
        string SpriteName(TSprite sprite);
        string TextureName(TSprite sprite);
    }

    // Validation, Vanilla identification and failure handling shared by the tile and unit queries.
    internal static class DrawnSpriteQuery
    {
        // Game tile coordinates span the raw 800x800 map; smaller maps occupy its centre.
        internal const int RawMapSize = 800;

        internal static bool TryTile<TSprite>(IDrawnSpriteScene<TSprite> scene, int gameX, int gameY,
            DrawnSpriteLayer layer, out DrawnSpriteInfo info, out string reason) where TSprite : class
        {
            info = null;
            if (layer != DrawnSpriteLayer.Tile && layer != DrawnSpriteLayer.Chevron)
            {
                reason = "Tile queries accept the Tile or Chevron layer, not " + layer + ".";
                return false;
            }
            if (gameX < 0 || gameY < 0 || gameX >= RawMapSize || gameY >= RawMapSize)
            {
                reason = "Game tile (" + gameX + ", " + gameY + ") is outside the " + RawMapSize + "x" + RawMapSize + " map.";
                return false;
            }
            return Run(scene, layer, out info, out reason, (out TSprite sprite, out string why) =>
                scene.TryGetTileSprite(gameX, gameY, layer, out sprite, out why));
        }

        internal static bool TryUnit<TSprite>(IDrawnSpriteScene<TSprite> scene, int unitId,
            out DrawnSpriteInfo info, out string reason) where TSprite : class
        {
            info = null;
            if (unitId <= 0)
            {
                reason = "Unit ID " + unitId + " is not a valid unit ID.";
                return false;
            }
            return Run(scene, DrawnSpriteLayer.UnitBody, out info, out reason, (out TSprite sprite, out string why) =>
                scene.TryGetUnitSprite(unitId, out sprite, out why));
        }

        // Vanilla needs both: the sprite object itself (never an equal name) is in a GM table slot, and it is one
        // of the game's own loaded sprites. Art that mods append to the tables or put into existing slots is a
        // different object and therefore not Vanilla, whenever and however it was inserted.
        internal static bool TryFindVanilla<TSprite>(TSprite sprite, TSprite[][] primary, TSprite[][] alternate,
            ICollection<TSprite> gameSprites, out int file, out int image) where TSprite : class
        {
            if (sprite != null && gameSprites != null && gameSprites.Contains(sprite) &&
                (Find(sprite, primary, out file, out image) || Find(sprite, alternate, out file, out image)))
                return true;
            file = image = -1;
            return false;
        }

        private delegate bool Lookup<TSprite>(out TSprite sprite, out string reason);

        private static bool Run<TSprite>(IDrawnSpriteScene<TSprite> scene, DrawnSpriteLayer layer,
            out DrawnSpriteInfo info, out string reason, Lookup<TSprite> lookup) where TSprite : class
        {
            info = null;
            if (scene == null) { reason = "Sprite queries are unavailable."; return false; }
            try
            {
                reason = scene.CheckReady();
                if (reason != null) return false;
                if (!lookup(out TSprite sprite, out reason)) { reason = Explain(reason); return false; }
                if (sprite == null) { reason = "No sprite is drawn there."; return false; }
                if (!scene.TryGetVanillaSprites(out TSprite[][] primary, out TSprite[][] alternate,
                    out ICollection<TSprite> gameSprites, out reason) || gameSprites == null || gameSprites.Count == 0)
                {
                    reason = "The game's sprite tables are unavailable: " + Explain(reason);
                    return false;
                }
                bool vanilla = TryFindVanilla(sprite, primary, alternate, gameSprites, out int file, out int image);
                info = new DrawnSpriteInfo(scene.SpriteName(sprite), scene.TextureName(sprite), vanilla, file, image, layer);
                reason = string.Empty;
                return true;
            }
            catch (Exception error)
            {
                info = null;
                reason = "The sprite query failed: " + error.GetType().Name + ": " + error.Message;
                return false;
            }
        }

        private static bool Find<TSprite>(TSprite sprite, TSprite[][] files, out int file, out int image) where TSprite : class
        {
            if (files != null)
                for (file = 0; file < files.Length; file++)
                {
                    TSprite[] images = files[file];
                    if (images == null) continue;
                    for (image = 0; image < images.Length; image++)
                        if (ReferenceEquals(images[image], sprite)) return true;
                }
            file = image = -1;
            return false;
        }

        private static string Explain(string reason) => string.IsNullOrEmpty(reason) ? "No reason was given." : reason;
    }
}
