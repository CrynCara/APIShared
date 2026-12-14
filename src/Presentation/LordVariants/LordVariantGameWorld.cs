using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using APIShared.Internal;
using BepInEx.Logging;
using HarmonyLib;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Units;
using SHCDESE.Interop;
using UnityEngine;
using ExtenderGM = SHCDESE.Interop.GM;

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
        private static readonly Lazy<AccessTools.FieldRef<spriteLoader, Dictionary<string, string>>> SpriteResourcePaths =
            new Lazy<AccessTools.FieldRef<spriteLoader, Dictionary<string, string>>>(() =>
                AccessTools.FieldRefAccess<spriteLoader, Dictionary<string, string>>("spriteToFileMatch"));
        private static readonly FieldInfo GmMaterials = typeof(spriteLoader)
            .GetField("gmMaterials", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo GmColours = typeof(spriteLoader)
            .GetField("gmColors", BindingFlags.Instance | BindingFlags.NonPublic);
        // Static so the unit visual handlers stay static methods without captures (see OnVisualInterpolate).
        private static LordVariantUnitBindings bindings;
        private static IDisposable spawn, interpolate, remove;

        private sealed class SpriteRepack
        {
            private readonly WeakReference<Sprite[][]> main, alternate;
            internal readonly LordVariantRepackedSprites<Sprite> Origins;

            internal SpriteRepack(Sprite[][] main, Sprite[][] alternate, LordVariantRepackedSprites<Sprite> origins)
            {
                this.main = new WeakReference<Sprite[][]>(main);
                this.alternate = new WeakReference<Sprite[][]>(alternate);
                Origins = origins;
            }

            internal bool Matches(Sprite[][] main, Sprite[][] alternate) =>
                this.main.TryGetTarget(out var originalMain) && ReferenceEquals(originalMain, main) &&
                this.alternate.TryGetTarget(out var originalAlternate) && ReferenceEquals(originalAlternate, alternate);
        }

        // Published and consumed on the Unity thread. Neither the loader nor its previous repacks are kept alive.
        private static readonly ConditionalWeakTable<spriteLoader, SpriteRepack> PublishedRepacks =
            new ConditionalWeakTable<spriteLoader, SpriteRepack>();

        private readonly Func<ManualLogSource> log;
        private NativeWorldReadClient worldReads;
        private readonly object namesGate = new object();
        private Dictionary<string, int> groupFiles;
        private Dictionary<int, List<string>> namesByFile;
        private spriteLoader indexedLoader;
        private Material[][] currentMaterials;
        private Color[][] currentPalettes;
        private LordVariantSpriteIndex<Sprite> spriteIndex;
        private LordVariantSpriteTables<Sprite> indexedTables;
        private SpriteRepack indexedRepack;
        private AccessTools.FieldRef<spriteLoader, Sprite[][]> readMain, readAlternate;
        private bool? hasAuditedSlotMapping;
        private bool warnedSpriteIndex, warnedExtenderRegistry;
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

        public bool TryReadTile(int gameX, int gameY, out WorldTileInfo tile)
        {
            tile = default;
            if (worldReads == null &&
                !ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetNativeWorldReads(out worldReads, out _))
                return false;

            // Only requested frames reach this read. Vanilla can emit a tile only once,
            // so skipping a busy lock here can leave the original sprite on screen.
            lock (worldReads.SyncRoot)
                return worldReads.TryReadTile(gameX, gameY, out tile);
        }

        public bool TryReadWallCorner(int gameX, int gameY, out WorldWallCorner corner)
        {
            corner = default;
            if (worldReads == null &&
                !ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetNativeWorldReads(out worldReads, out _))
                return false;

            // Only requested frames reach this read. Vanilla can emit a tile only once,
            // so skipping a busy lock here can leave the original sprite on screen.
            lock (worldReads.SyncRoot)
                return worldReads.TryReadWallCorner(gameX, gameY, out corner);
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

        public uint UnitGlobalId(int unitId) =>
            UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) ? unit->r_GlobalId : 0;

        public int UnitOwner(int unitId) =>
            UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) ? unit->r_ControllableForPlayerId : -1;

        internal static bool TryRegisterSpriteRepack(string ownerGuid, IReadOnlyDictionary<Sprite, Sprite> replacements,
            out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || MissionLifecycleService.LastAttemptId != 0)
            { reason = "Report sprite repacks on the Unity thread before the first mission attempt."; return false; }
            if (string.IsNullOrWhiteSpace(ownerGuid) || replacements == null)
            { reason = "An owner GUID and sprite replacement map are required."; return false; }
            try
            {
                if (replacements.Count == 0)
                { reason = "At least one sprite replacement is required."; return false; }
                spriteLoader loader = spriteLoader.instance;
                if (loader == null || !loader.spritesLoaded)
                { reason = "The sprite loader has not completed loading."; return false; }
                Sprite[][] main = GmSprites.Value(loader), alternate = GmAltSprites.Value(loader);
                if (main == null || alternate == null)
                { reason = "The current GM tables are unavailable."; return false; }
                var previous = PublishedRepacks.TryGetValue(loader, out var existing) && existing.Matches(main, alternate)
                    ? existing.Origins : null;
                if (!LordVariantRepackedSprites<Sprite>.TryCreate(previous, replacements, out var origins))
                { reason = "Sprite replacement pairs must contain distinct objects and agree on each replacement's source."; return false; }
                PublishedRepacks.Remove(loader);
                PublishedRepacks.Add(loader, new SpriteRepack(main, alternate, origins));
                reason = string.Empty;
                return true;
            }
            catch (Exception error)
            {
                reason = "Sprite repack registration failed: " + error.Message;
                return false;
            }
        }

        // Run from the Unity readiness callback, after the loader and the Extender's override step.
        // Resource membership and the managed Extender register are checked here, off the paint path.
        public bool RefreshSpriteIndex()
        {
            if (!UnityMainThreadDispatch.IsMainThread) return false;
            spriteLoader loader = spriteLoader.instance;
            if (loader == null || !loader.spritesLoaded)
            {
                indexedLoader = null;
                return false;
            }
            try
            {
                var mainAccessor = GmSprites.Value;
                var alternateAccessor = GmAltSprites.Value;
                Sprite[][] main = mainAccessor(loader), alternate = alternateAccessor(loader);
                PublishedRepacks.TryGetValue(loader, out SpriteRepack repack);
                if (repack != null && !repack.Matches(main, alternate))
                {
                    PublishedRepacks.Remove(loader);
                    repack = null;
                }
                if (ReferenceEquals(loader, indexedLoader) && ReferenceEquals(repack, indexedRepack) &&
                    spriteIndex != null && indexedTables.Matches(main, alternate))
                    return true;
                indexedLoader = null; // A failed rebuild must not expose the previous snapshot.
                Dictionary<string, string> paths = SpriteResourcePaths.Value(loader);
                if (main == null || alternate == null || paths == null || paths.Count == 0)
                    return false;
                long resourcesStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var resourcePaths = new HashSet<string>(paths.Values, StringComparer.Ordinal);
                var resources = new HashSet<Sprite>(LordVariantReferenceComparer<Sprite>.Instance);
                foreach (string path in resourcePaths)
                    if (!string.IsNullOrEmpty(path))
                        foreach (Sprite sprite in Resources.LoadAll<Sprite>(path))
                            if (sprite != null) resources.Add(sprite);
                if (resources.Count == 0) return false;

                long indexingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                Func<int, bool> extender = ReadExtenderMaterialRegistry();
                var candidate = new LordVariantSpriteIndex<Sprite>(Math.Max(main.Length, alternate.Length),
                    LordVariantReferenceComparer<Sprite>.Instance);
                bool audited = VerifySlotMapping();
                var tables = new LordVariantSpriteTables<Sprite>(main, alternate);
                IndexTables(candidate, tables, main, resources, repack?.Origins, extender, audited);
                IndexTables(candidate, tables, alternate, resources, repack?.Origins, extender, audited);

                currentMaterials = GmMaterials?.GetValue(loader) as Material[][];
                currentPalettes = GmColours?.GetValue(loader) as Color[][];
                spriteIndex = candidate;
                indexedTables = tables;
                indexedRepack = repack;
                readMain = mainAccessor;
                readAlternate = alternateAccessor;
                indexedLoader = loader;

                long finished = System.Diagnostics.Stopwatch.GetTimestamp();
                double millisecondsPerTick = 1000d / System.Diagnostics.Stopwatch.Frequency;
                NativeApiLog.Info(log(), FormattableString.Invariant(
                    $"LordGraphicVariants: sprite index ready; paths={resourcePaths.Count}; sprites={resources.Count}; resourcesMs={(indexingStarted - resourcesStarted) * millisecondsPerTick:F1}; indexMs={(finished - indexingStarted) * millisecondsPerTick:F1}."));
                return true;
            }
            catch (Exception error)
            {
                indexedLoader = null;
                if (!warnedSpriteIndex)
                {
                    warnedSpriteIndex = true;
                    Warn("LordGraphicVariants: cannot index sprite origins: " + error.Message);
                }
                return false;
            }
        }

        private static void IndexTables(LordVariantSpriteIndex<Sprite> index, LordVariantSpriteTables<Sprite> snapshot,
            Sprite[][] tables, HashSet<Sprite> resources, LordVariantRepackedSprites<Sprite> repacked,
            Func<int, bool> isExtenderOverride, bool audited)
        {
            for (int file = 0; file < tables.Length; file++)
            {
                Sprite[] images = tables[file];
                if (images == null) continue;
                for (int slot = 0; slot < images.Length; slot++)
                {
                    Sprite sprite = images[slot];
                    if (sprite == null) continue;
                    Sprite resource = resources.Contains(sprite) ? sprite : repacked?.FindOriginal(sprite, resources);
                    bool vanilla = !ReferenceEquals(resource, null);
                    bool extender = !vanilla && isExtenderOverride != null && isExtenderOverride(sprite.GetInstanceID());
                    if (!vanilla && !extender) continue;
                    AddKnownSprite(index, snapshot, file, slot, sprite, vanilla ? resource.name : sprite.name, extender, audited);
                }
            }
        }

        internal static void AddKnownSprite(LordVariantSpriteIndex<Sprite> index, LordVariantSpriteTables<Sprite> snapshot,
            int file, int slot, Sprite sprite, string name, bool extenderOverride, bool audited)
        {
            string frame = LordVariantFrameNames.Normalize(name, out string group, out int image);
            var evidence = LordVariantSpriteIndex<Sprite>.SlotEvidence.Unqualified;
            if (audited && LordVariantGmFiles.TryGetCanonicalSlot(file, group, image, out int original))
                evidence = snapshot.Classify(file, slot, original, sprite);
            index.Add(file, slot, sprite, extenderOverride, frame, evidence);
        }

        private bool VerifySlotMapping()
        {
            if (hasAuditedSlotMapping.HasValue) return hasAuditedSlotMapping.Value;
            try
            {
                const string managed = "BC8B6A395F01D48557DB413600C8DD8D1FDFD3ABDF97BFBBB68A3C56B04FD789";
                InstalledAssemblyIdentity.Verify(typeof(SpriteMapping).Assembly,
                    InstalledAssemblyIdentity.GameAssemblyPath(BepInEx.Paths.GameRootPath), managed);
                hasAuditedSlotMapping = true;
            }
            catch (Exception error)
            {
                hasAuditedSlotMapping = false;
                Warn("LordGraphicVariants: exact GM slot mapping unavailable: " + error.Message +
                    ". Ambiguous sprite aliases will be left alone.");
            }
            return hasAuditedSlotMapping.Value;
        }

        private Func<int, bool> ReadExtenderMaterialRegistry()
        {
            // The Extender exposes a public query on an internal type. Bind its exact shape without
            // requiring an ABI reference to that type on older Extenders.
            var assembly = typeof(GameTileManagerAPI).Assembly;
            Type manager = assembly.GetType("SHCDESE.API.GameSpriteManagerAPI");
            Type mode = assembly.GetType("SHCDESE.API.Components.Sprite.SpriteMaterialMode");
            MethodInfo lookup = manager == null || mode == null ? null : manager.GetMethod("TryGetCustomMaterials",
                BindingFlags.Instance | BindingFlags.Public, null,
                new[] { typeof(int), typeof(Material[]).MakeByRefType(), mode.MakeByRefType() }, null);
            if (lookup?.ReturnType == typeof(bool))
            {
                try
                {
                    object instance = manager.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
                    if (instance != null)
                    {
                        object[] arguments = { 0, null, null };
                        bool usable = true;
                        return spriteId =>
                        {
                            if (!usable) return false;
                            try
                            {
                                arguments[0] = spriteId;
                                arguments[1] = null;
                                return lookup.Invoke(instance, arguments) is true &&
                                    arguments[1] is Material[] materials && materials.Length != 0;
                            }
                            catch (Exception error)
                            {
                                usable = false;
                                WarnExtenderRegistry(error.Message);
                                return false;
                            }
                        };
                    }
                }
                catch (Exception error)
                {
                    WarnExtenderRegistry(error.Message);
                    return null;
                }
            }
            WarnExtenderRegistry("The material registry was not found.");
            return null;
        }

        private void WarnExtenderRegistry(string detail)
        {
            if (warnedExtenderRegistry) return;
            warnedExtenderRegistry = true;
            Warn("LordGraphicVariants: Extender override origin unavailable: " + detail);
        }

        private bool HasCurrentIndex =>
            spriteIndex != null && !ReferenceEquals(indexedLoader, null) &&
            ReferenceEquals(indexedLoader, spriteLoader.instance) && indexedLoader.spritesLoaded;

        public bool TryIdentifyPaintSprite(Sprite sprite, PaintSite site, int file, int image,
            out int realSlot, out bool extenderOverride)
        {
            realSlot = -1;
            extenderOverride = false;
            // Read the current roots through accessors captured by readiness. No metadata lookup or table scan.
            if (!HasCurrentIndex || !indexedTables.IsCurrent(readMain(indexedLoader), readAlternate(indexedLoader)))
                return false;
            if (hasAuditedSlotMapping == true && LordVariantPaintSlots.TryGet(site, file, image, out realSlot))
                return indexedTables.Contains(file, realSlot, sprite) &&
                    spriteIndex.TryIdentifyAtSlot(sprite, file, realSlot, out extenderOverride);
            // Until the normal refresh, a replaced row cannot prove a slot-free match.
            return indexedTables.IsIndexedFile(file) && spriteIndex.TryIdentify(sprite, file, out realSlot, out extenderOverride);
        }

        public bool TryResolveSpriteSlot(int file, string frame, out int realSlot)
        {
            if (HasCurrentIndex) return spriteIndex.TryResolve(file, frame, out realSlot);
            realSlot = -1;
            return false;
        }

        public bool TryGetLayerMaterial(int file, out Material material)
        {
            material = null;
            if (!HasCurrentIndex || currentMaterials == null || (uint)file >= (uint)currentMaterials.Length)
                return false;
            var plain = indexedLoader.plainMaterials;
            if (plain == null || plain.Length == 0 || !ReferenceEquals(currentMaterials[file], plain))
                return false;
            material = plain[0];
            return material != null;
        }

        public bool TryGetVariantColour(int file, int colour, int transparency, bool teamColour, out Color result)
        {
            result = Color.white;
            if (teamColour)
            {
                if (!HasCurrentIndex || currentPalettes == null || (uint)file >= (uint)currentPalettes.Length)
                    return false;
                // Use the same remapping as the installed SpriteMapping.SetBodySprite path.
                var gm = (ExtenderGM)file;
                if (gm != ExtenderGM.GM_TREE_BIRCH && gm != ExtenderGM.GM_TREE_PINE &&
                    gm != ExtenderGM.GM_TREE_CHESTNUT && gm != ExtenderGM.GM_TREE_OAK &&
                    gm != ExtenderGM.GM_TREE_SHRUB1 && gm != ExtenderGM.GM_TREE_SHRUB2 &&
                    gm != ExtenderGM.GM_TREE_APPLE && (uint)colour <= 8)
                {
                    int[] remap = SpriteMapping.remapColours;
                    if (remap == null || colour >= remap.Length) return false;
                    colour = remap[colour];
                }
                Color[] palette = currentPalettes[file];
                if (palette == null || (uint)colour >= (uint)palette.Length) return false;
                result = palette[colour];
            }
            result.a = (32 - transparency) / 32f;
            return true;
        }

        public bool IsUnitFile(int file)
        {
            List<string> names = NamesOf(file);
            return names != null && names.Exists(n => n.StartsWith(LordVariantPackageFolder.UnitGroupPrefix, StringComparison.OrdinalIgnoreCase));
        }

        public bool UsesTeamColour(int file) => LordVariantGmFiles.UsesTeamColour(file);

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
        public Material GetMaterial(SpriteRenderer renderer) => renderer == null ? null : renderer.sharedMaterial;
        public Color GetColour(SpriteRenderer renderer) => renderer == null ? Color.white : renderer.color;

        public void SetSprite(SpriteRenderer renderer, Sprite sprite)
        {
            if (renderer != null) renderer.sprite = sprite;
        }

        public void SetMaterial(SpriteRenderer renderer, Material material)
        {
            if (renderer != null && !ReferenceEquals(material, null)) renderer.sharedMaterial = material;
        }

        public void SetColour(SpriteRenderer renderer, Color colour)
        {
            if (renderer != null) renderer.color = colour;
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
