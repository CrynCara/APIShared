using System;
using System.Collections.Generic;
using System.Reflection;
using APIShared.Internal;
using UnityEngine;

namespace APIShared.Automation
{
    // Reads the game's renderers without hooks or writes. Tiles: GameMap converts the game tile to the
    // tilemap cell of the current rotation, and the cell's row tilemap reports the sprite Unity last took
    // from gameTile.GetTileData (z 0 = tile image, z 1 = chevron). Units: GameMap keeps one Chimp per drawn
    // object, keyed by the object ID that the game also hands back to the engine as the unit (chimp) ID for
    // troop selection; its body renderer is the one SpriteMapping.SetBodySprite paints.
    // Vanilla: the game fills its GM tables from Resources.LoadAll<Sprite> of the paths it records in
    // spriteToFileMatch. Other mods may extend those tables or overwrite slots (Script Extender's sprite and
    // atlas overrides do so in the same load step), so the tables alone cannot tell. Loading the same resource
    // paths again returns the game's own asset objects, which no mod can replace; they are cached per loader.
    internal sealed class GameDrawnSpriteScene : IDrawnSpriteScene<Sprite>
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo PrimarySprites = typeof(spriteLoader).GetField("gmSprites", Private);
        private static readonly FieldInfo AlternateSprites = typeof(spriteLoader).GetField("gmAltSprites", Private);
        private static readonly FieldInfo DrawnChimps = typeof(GameMap).GetField("chimps", Private);
        private static readonly FieldInfo ResourcePaths = typeof(spriteLoader).GetField("spriteToFileMatch", Private);
        private static spriteLoader cachedLoader;
        private static HashSet<Sprite> cachedGameSprites;

        private readonly Func<bool> hasMission;

        internal GameDrawnSpriteScene(Func<bool> hasMission) => this.hasMission = hasMission;

        public string CheckReady()
        {
            if (!UnityMainThreadDispatch.IsMainThread) return "Sprite queries require the Unity main thread.";
            if (!hasMission()) return "No current mission.";
            if (GameMap.instance == null) return "The game map is unavailable.";
            return null;
        }

        public bool TryGetTileSprite(int gameX, int gameY, DrawnSpriteLayer layer, out Sprite sprite, out string reason)
        {
            sprite = null;
            GameMap map = GameMap.instance;
            map.mapGameTileToTilemapCoord(gameX, gameY, out int x, out int y);
            GameMapTile tile = map.getMapTile(x, y);
            string where = "Game tile (" + gameX + ", " + gameY + ")";
            if (tile == null) { reason = where + " is outside the current map."; return false; }
            if (tile.tilemapRef == null) { reason = where + " has no tilemap."; return false; }
            sprite = tile.tilemapRef.GetSprite(new Vector3Int(x, y, layer == DrawnSpriteLayer.Chevron ? 1 : 0));
            if (sprite == null) { reason = "No sprite is drawn on the " + layer + " layer of " + where + "."; return false; }
            reason = string.Empty;
            return true;
        }

        public bool TryGetUnitSprite(int unitId, out Sprite sprite, out string reason)
        {
            sprite = null;
            if (!(DrawnChimps?.GetValue(GameMap.instance) is Dictionary<int, Chimp> chimps))
            {
                reason = "The game's unit renderer table is unavailable.";
                return false;
            }
            if (!chimps.TryGetValue(unitId, out Chimp chimp) || chimp == null)
            {
                reason = "Unit " + unitId + " is not drawn now (not yet painted, outside the drawn area, removed or not a unit).";
                return false;
            }
            SpriteRenderer body = chimp.sprRenderer;
            if (body == null || !body.enabled || !body.gameObject.activeInHierarchy)
            {
                reason = "Unit " + unitId + " has no active body renderer.";
                return false;
            }
            sprite = body.sprite;
            if (sprite == null) { reason = "Unit " + unitId + " has no body sprite."; return false; }
            reason = string.Empty;
            return true;
        }

        public bool TryGetVanillaSprites(out Sprite[][] primary, out Sprite[][] alternate,
            out ICollection<Sprite> gameSprites, out string reason)
        {
            gameSprites = null;
            spriteLoader loader = spriteLoader.instance;
            primary = loader == null ? null : PrimarySprites?.GetValue(loader) as Sprite[][];
            alternate = loader == null ? null : AlternateSprites?.GetValue(loader) as Sprite[][];
            if (primary == null || alternate == null)
            {
                reason = loader == null ? "The game's sprite loader is unavailable." : "The sprite loader's GM tables were not found.";
                return false;
            }
            if (!loader.spritesLoaded) { reason = "The game has not finished loading its sprites."; return false; }
            if (!ReferenceEquals(cachedLoader, loader) || cachedGameSprites == null)
            {
                if (!(ResourcePaths?.GetValue(loader) is Dictionary<string, string> paths) || paths.Count == 0)
                {
                    reason = "The game's sprite resource paths were not found, so Vanilla sprites cannot be told apart.";
                    return false;
                }
                var loaded = new HashSet<Sprite>();
                foreach (string path in new HashSet<string>(paths.Values, StringComparer.Ordinal))
                    if (!string.IsNullOrEmpty(path))
                        foreach (Sprite sprite in Resources.LoadAll<Sprite>(path))
                            if (sprite != null) loaded.Add(sprite);
                if (loaded.Count == 0) { reason = "The game's own sprite resources could not be loaded."; return false; }
                cachedGameSprites = loaded;
                cachedLoader = loader;
            }
            gameSprites = cachedGameSprites;
            reason = string.Empty;
            return true;
        }

        public string SpriteName(Sprite sprite) => sprite.name;

        public string TextureName(Sprite sprite)
        {
            Texture2D texture = sprite.texture;
            return texture == null ? string.Empty : texture.name;
        }
    }
}
