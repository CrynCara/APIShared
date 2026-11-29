using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Units;
using SHCDESE.Interop;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>The live game behind <see cref="ILordVariantWorld"/>: PaintEvents, the mission lifecycle, Script Extender
    /// tiles, buildings, units and graphics group names, and the sprite loader's arrays.</summary>
    internal sealed unsafe class LordVariantGameWorld : ILordVariantWorld
    {
        private const string LifecycleId = "lord-graphic-variants";
        // spriteLoader keeps its per-file sprite arrays private (decompiled spriteLoader: gmSprites/gmAltSprites[234][]).
        private static readonly Lazy<AccessTools.FieldRef<spriteLoader, Sprite[][]>> GmSprites =
            new Lazy<AccessTools.FieldRef<spriteLoader, Sprite[][]>>(() => AccessTools.FieldRefAccess<spriteLoader, Sprite[][]>("gmSprites"));
        private static readonly Lazy<AccessTools.FieldRef<spriteLoader, Sprite[][]>> GmAltSprites =
            new Lazy<AccessTools.FieldRef<spriteLoader, Sprite[][]>>(() => AccessTools.FieldRefAccess<spriteLoader, Sprite[][]>("gmAltSprites"));
        // Static so the unit visual handlers stay static methods without captures (see OnVisualInterpolate).
        private static LordVariantUnitBindings bindings;
        private static IDisposable spawn, interpolate, remove;

        private readonly Func<ManualLogSource> log;
        private readonly object namesGate = new object();
        private Dictionary<string, int> groupFiles;
        private Dictionary<int, List<string>> namesByFile;
        private readonly HashSet<int> unnamedFiles = new HashSet<int>();
        private bool namesAttempted, namesFailureLogged, namesEmptyLogged;
        private int namesAttemptTick;

        internal LordVariantGameWorld(Func<ManualLogSource> log) { this.log = log; }

        public string PaintOwner => APISharedPlugin.PluginGuid;

        public bool RegisterTileGraphic(string id, PaintHandler<TileGraphicPaint> handler, int order, int[] files, out string reason) =>
            PaintEvents.TryRegisterTileGraphic(PaintOwner, id, handler, out reason, order, files);
        public bool EnableTileGraphicPass(out string reason) => PaintEvents.TryEnableTileGraphicPass(out reason);
        public bool RegisterChevron(string id, PaintHandler<ChevronPaint> handler, int order, int[] files, out string reason) =>
            PaintEvents.TryRegisterChevron(PaintOwner, id, handler, out reason, order, files);
        public bool RegisterBodySprite(string id, PaintHandler<BodySpritePaint> handler, int order, int[] files, out string reason) =>
            PaintEvents.TryRegisterBodySprite(PaintOwner, id, handler, out reason, order, files);
        public bool RegisterLayer(PaintLayer layer, string id, PaintHandler<LayerPaint> handler, int order, int[] files, out string reason) =>
            PaintEvents.TryRegisterLayer(layer, PaintOwner, id, handler, out reason, order, files);

        public string ObserveMissions(Action boundary)
        {
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic))
                return diagnostic?.Reason ?? "mission lifecycle unavailable";
            return lifecycle.TryRegisterObserver(LifecycleId, _ => boundary(), _ => boundary(), null, out diagnostic)
                ? null : diagnostic?.Reason ?? "observer registration failed";
        }

        // The subscriptions are process roots and are never disposed. No handler may throw into the Extender.
        public string ObserveUnitVisuals(LordVariantUnitBindings target)
        {
            try
            {
                bindings = target;
                if (spawn == null) spawn = UnitR3EventHooks.OnUnitUnityVisualSpawn.Observable.Subscribe(OnVisualSpawn);
                if (interpolate == null) interpolate = UnitR3EventHooks.OnUnitUnityVisualInterpolate.Observable.Subscribe(OnVisualInterpolate);
                if (remove == null) remove = UnitR3EventHooks.OnUnitUnityVisualRemove.Observable.Subscribe(OnVisualRemove);
                return null;
            }
            catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
        }

        private static void OnVisualSpawn(UnitUnityVisualSpawnEventArgs args)
        {
            if (args == null) return;
            SpriteRenderer renderer = args.SpriteRenderer;
            int unitId = args.UnitId;
            try { bindings?.Bind(renderer, unitId); } catch { }
        }

        // Runs for every visible unit each frame. The args object is only read through get_Chimp, so APIShared's
        // interpolate-event reuse can keep passing its pooled instance (TransientHandlerAnalysis).
        private static void OnVisualInterpolate(UnitUnityVisualInterpolateEventArgs args)
        {
            Chimp chimp = args?.Chimp;
            if (ReferenceEquals(chimp, null)) return;
            try { bindings?.Bind(chimp.sprRenderer, chimp.objectID); } catch { }
        }

        private static void OnVisualRemove(UnitUnityVisualRemoveEventArgs args)
        {
            Chimp chimp = args?.Chimp;
            if (ReferenceEquals(chimp, null)) return;
            try { bindings?.Unbind(chimp.sprRenderer); } catch { }
        }

        public int BuildingOwnerAt(int gameX, int gameY)
        {
            GameTileManagerAPI tiles = GameTileManagerAPI.Instance;
            if (tiles == null || !tiles.IsTileInsideMapBounds(gameX, gameY)) return -1;
            int tileId = tiles.GetTileId(gameX, gameY);
            if (!tiles.IsValidTileId(tileId)) return -1;
            int buildingId = tiles.GetTileBuildingId(tileId);
            // BuildingAccess instead of GameBuildingManagerAPI.GetOwner: the latter logs an error for stale IDs.
            return buildingId > 0 && BuildingAccess.TryGetById(buildingId, out GameBuilding* building, out _) ? building->r_PlayerIdOwner : -1;
        }

        public bool TryGetTilemapView(out int tilemapSize, out int quarterTurns)
        {
            tilemapSize = GameMap.tilemapSize;
            quarterTurns = -1;
            GameMap map = GameMap.instance;
            if (map == null) return false;
            switch (map.CurrentRotation())
            {
                case Enums.Dircs.North: quarterTurns = 0; break;
                case Enums.Dircs.East: quarterTurns = 1; break;
                case Enums.Dircs.South: quarterTurns = 2; break;
                case Enums.Dircs.West: quarterTurns = 3; break;
                default: return false;
            }
            return tilemapSize > 0;
        }

        public int UnitOwner(int unitId) =>
            UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) ? unit->r_ControllableForPlayerId : -1;

        // Vanilla sprites carry their image in the name ("tile_churches 676", "body_archer-12x"). The array index can
        // differ from that number by a per-group offset (which hard-coded tables would have to know); reading the name avoids
        // guessing it. A group whose sprites match none of its names falls back, best effort, to index = image; the
        // loader actually stores name number + ID_Offset (spriteLoader.addGMFile), so this fallback can be off by that offset.
        // A file whose array is not loaded yet (null) reports false so the caller retries instead of latching an empty index.
        public bool VisitVanillaSprites(int file, Action<Sprite, int> visit)
        {
            spriteLoader loader = spriteLoader.instance;
            if (loader == null) return false;
            Sprite[][] main = GmSprites.Value(loader), alternate = GmAltSprites.Value(loader);
            if (main == null || (uint)file >= (uint)main.Length || main[file] == null) return false;
            List<string> names = NamesOf(file);
            bool matched = Visit(main[file], names, visit);
            if (alternate != null && (uint)file < (uint)alternate.Length) matched |= Visit(alternate[file], names, visit);
            if (!matched)
            {
                bool first;
                lock (namesGate) first = unnamedFiles.Add(file);
                if (first) Warn("LordGraphicVariants: sprite names of file " + file + " do not match its group names; using array indexes.");
                for (int i = 0; i < main[file].Length; i++)
                    if (!ReferenceEquals(main[file][i], null)) visit(main[file][i], i);
            }
            return true;
        }

        public void GetVanillaSources(int file, out object main, out object alternate)
        {
            main = alternate = null;
            spriteLoader loader = spriteLoader.instance;
            if (loader == null) return;
            Sprite[][] sprites = GmSprites.Value(loader), alt = GmAltSprites.Value(loader);
            if (sprites != null && (uint)file < (uint)sprites.Length) main = sprites[file];
            if (alt != null && (uint)file < (uint)alt.Length) alternate = alt[file];
        }

        private static bool Visit(Sprite[] sprites, List<string> names, Action<Sprite, int> visit)
        {
            if (sprites == null) return false;
            bool matched = false;
            foreach (Sprite sprite in sprites)
            {
                if (ReferenceEquals(sprite, null)) continue;
                string name = sprite.name;
                int split = name == null ? -1 : name.LastIndexOfAny(Separators);
                if (split <= 0 || !int.TryParse(name.Substring(split + 1).TrimEnd('x'), out int image)) continue;
                if (names != null && !HasPrefix(names, name, split)) continue;
                matched = true;
                visit(sprite, image);
            }
            return matched;
        }

        private static readonly char[] Separators = { ' ', '-' };

        private static bool HasPrefix(List<string> names, string name, int length)
        {
            foreach (string candidate in names)
                if (candidate.Length == length && string.Compare(candidate, 0, name, 0, length, StringComparison.OrdinalIgnoreCase) == 0) return true;
            return false;
        }

        public bool IsUnitFile(int file)
        {
            List<string> names = NamesOf(file);
            return names != null && names.Exists(n => n.StartsWith(LordVariantPackageFolder.UnitGroupPrefix, StringComparison.OrdinalIgnoreCase));
        }

        public bool IsTileFile(int file)
        {
            LoadNames();
            if (namesByFile == null) return true;
            return namesByFile.TryGetValue(file, out List<string> names) && names.Exists(n => n.StartsWith("tile_", StringComparison.OrdinalIgnoreCase));
        }

        public IReadOnlyDictionary<string, int> GroupFiles()
        {
            LoadNames();
            return groupFiles;
        }

        private List<string> NamesOf(int file)
        {
            LoadNames();
            return namesByFile != null && namesByFile.TryGetValue(file, out List<string> names) ? names : null;
        }

        // GameAtlasManagerAPI._gmFileNameToEnum: group name -> (GM FileID, bool DashFormat). A failed or empty read
        // leaves groupFiles null, so a later call retries (at most once per second); each cause is logged once.
        private void LoadNames()
        {
            lock (namesGate)
            {
                if (groupFiles != null) return;
                int tick = Environment.TickCount;
                if (namesAttempted && unchecked(tick - namesAttemptTick) < 1000) return;
                namesAttempted = true;
                namesAttemptTick = tick;
                var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var byFile = new Dictionary<int, List<string>>();
                try
                {
                    FieldInfo field = typeof(GameTileManagerAPI).Assembly.GetType("SHCDESE.API.GameAtlasManagerAPI")
                        ?.GetField("_gmFileNameToEnum", BindingFlags.NonPublic | BindingFlags.Static);
                    if (field?.GetValue(null) is IDictionary table)
                        foreach (DictionaryEntry entry in table)
                        {
                            object pair = entry.Value;
                            int file = Convert.ToInt32(pair.GetType().GetField("Item1").GetValue(pair));
                            string name = (string)entry.Key;
                            byName[name] = file;
                            if (!byFile.TryGetValue(file, out List<string> names)) byFile[file] = names = new List<string>();
                            names.Add(name);
                        }
                }
                catch (Exception error)
                {
                    if (!namesFailureLogged) Warn("LordGraphicVariants: graphics group names unavailable: " + error.Message);
                    namesFailureLogged = true;
                    return;
                }
                if (byName.Count == 0)
                {
                    if (!namesEmptyLogged) Warn("LordGraphicVariants: the Script Extender's graphics group table is empty or missing.");
                    namesEmptyLogged = true;
                    return;
                }
                namesByFile = byFile;
                groupFiles = byName;
            }
        }

        public Sprite GetSprite(SpriteRenderer renderer) => renderer == null ? null : renderer.sprite;

        public void SetSprite(SpriteRenderer renderer, Sprite sprite)
        {
            if (renderer != null) renderer.sprite = sprite;
        }

        public void SetMaterial(SpriteRenderer renderer, Material material)
        {
            if (renderer != null && !ReferenceEquals(material, null)) renderer.sharedMaterial = material;
        }

        // As SkinTest builds its swordsman materials: the game's team-colour shader with the package mask, one
        // material per chop-feet cutoff (0 and 5/20 .. 10/20). Colour and transparency stay from the vanilla paint.
        public Material[] BuildTeamMaterials(Texture2D mask, out string reason)
        {
            Shader shader = Shader.Find("Unlit/TeamColour");
            if (shader == null) { reason = "shader Unlit/TeamColour not found"; return null; }
            var materials = new Material[7];
            for (int index = 0; index < materials.Length; index++)
            {
                var material = new Material(shader) { name = "LordVariant_TeamColour_Chop" + index, hideFlags = HideFlags.HideAndDontSave };
                material.SetTexture("_TeamMask", mask);
                material.SetFloat("_SpriteCutoff", index == 0 ? 0f : (index + 4f) / 20f);
                materials[index] = material;
            }
            reason = string.Empty;
            return materials;
        }

        public void Warn(string message) => NativeApiLog.Warning(log(), message);
    }
}
