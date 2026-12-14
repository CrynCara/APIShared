using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using BepInEx.Logging;
using UnityEngine;

namespace APIShared.Presentation
{
    internal delegate bool GroundOwnerMapProvider(int radius, out GroundOwnerMap map, out string reason);

    /// <summary>One registered package with its sprites indexed for paint-time lookups.</summary>
    internal sealed class LordVariantEntry
    {
        internal readonly string Owner;
        internal readonly LordVariantPackage Package;
        internal readonly Dictionary<long, Sprite> Sprites = new Dictionary<long, Sprite>();
        internal readonly HashSet<int> Files = new HashSet<int>();
        // Unit files this package has sprites for but no mask; checked before any warning is formatted (main thread).
        // Unit materials per file, built on first use on the main thread; a null value records a failure.
        internal readonly Dictionary<int, Material[]> Materials = new Dictionary<int, Material[]>();
        internal readonly HashSet<int> UnmaskedUnitFiles = new HashSet<int>();
        // False while the owner is switched off (LordGraphicVariants.TrySetActive); written under the registration lock.
        internal volatile bool Active = true;
        // Prepared owner of unoccupied ground: the package's resolveOwner, else the shared map for its ownerRadius.
        internal readonly Func<int, int, int> AreaOwner;
        internal GroundOwnerMap GroundOwners;
        internal LordVariantEntry(string owner, LordVariantPackage package)
        {
            Owner = owner;
            Package = package;
            AreaOwner = package.ResolveOwner;
        }
        internal LordVariantSelector Selector => Package.Selector;
        internal string Label => Owner + "/" + Package.Name;
    }

    /// <summary>
    /// The lord graphic variant service behind <see cref="LordGraphicVariants"/>: package registration, per-player
    /// selection, owner resolution and the paint callbacks (LordGraphicVariantService.Paints.cs). State touched by
    /// paints is owned by the Unity main thread; mission boundaries (any thread) only bump a generation that the
    /// main thread applies on its next access.
    /// </summary>
    /// <remarks>Threading assumptions: package registration (including folder loading, which creates textures), the
    /// first registration's lifecycle and paint-site setup, and every paint-time resolution (vanilla index, owner and
    /// identity lookup, layer and unit bindings, materials) run on the Unity main thread. Only the mission lifecycle
    /// callback may arrive on another thread; it touches nothing but the generation counter and the thread-safe
    /// identity reader.</remarks>
    internal sealed partial class LordGraphicVariantService
    {
        internal const int MaxLayerEntries = 65536;
        private static readonly TimeSpan SpriteReadRetry = TimeSpan.FromMilliseconds(500);
        private static readonly LordVariantEntry[] NoPackages = new LordVariantEntry[0];

        private static ManualLogSource log;
        private static LordGraphicVariantService instance;
        private static readonly object InstanceGate = new object();

        private readonly ILordVariantWorld world;
        private readonly GroundOwnerMapProvider groundMaps;
        private readonly LordIdentityReader identity;
        private readonly Func<int> now;
        private readonly bool live;
        private IUiFrameWorkRegistration refreshWork;
        private bool spriteIndexReady;
        private bool activePackages;
        // True while an active package is bound to a troop variant (checked per unit paint before the identity lookup).
        private bool unitVariantPackages;

        // Registration state, under the registration lock.
        private readonly object registration = new object();
        private readonly Dictionary<PaintSite, HashSet<int>> covered = new Dictionary<PaintSite, HashSet<int>>();
        private readonly Dictionary<PaintSite, int> batches = new Dictionary<PaintSite, int>();
        private readonly HashSet<string> inactiveOwners = new HashSet<string>(StringComparer.Ordinal);
        private bool started, unitsObserved, tilePassEnabled;

        // Published by registration, read by paints.
        private volatile LordVariantEntry[] packages = NoPackages;
        private volatile int packagesVersion;
        private int generation;

        // Main-thread paint state.
        private int seenGeneration, seenVersion;
        private readonly HashSet<long> wantedFrames = new HashSet<long>();
        private readonly Dictionary<int, OrderCache> orders = new Dictionary<int, OrderCache>();
        private readonly Dictionary<long, LayerEntry> layerRenderers = new Dictionary<long, LayerEntry>();
        private readonly Dictionary<SpriteRenderer, long> layerByRenderer = new Dictionary<SpriteRenderer, long>(LordVariantReferenceComparer<SpriteRenderer>.Instance);
        private readonly LordVariantUnitBindings units;

        private readonly object warnGate = new object();
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);

        private struct OrderCache { public LordIdentity Who; public LordVariantEntry[] Order; }
        private struct LayerEntry
        {
            public SpriteRenderer Renderer;
            public Sprite Source, Applied;
            public Material SourceMaterial, AppliedMaterial;
            public Color SourceColour, AppliedColour;
            public long Key;
            public bool ExtenderOverride, HasAppliedColour, Blocked;
            public int Image, RetryAt, Version, X, Y;
        }

        internal LordGraphicVariantService(ILordVariantWorld world, LordIdentitySources sources = null, Func<int> now = null,
            GroundOwnerMapProvider groundMaps = null)
        {
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            live = world is LordVariantGameWorld;
            this.groundMaps = groundMaps ?? (live ? (GroundOwnerMapProvider)GroundOwnerMap.TryAcquire : NoGroundMaps);
            this.now = now ?? (() => Time.frameCount);
            identity = new LordIdentityReader(sources, message => WarnOnce("identity:" + message, message), this.now);
            units = new LordVariantUnitBindings(Sync);
        }

        /// <summary>The process service with the game world; created on first use.</summary>
        internal static LordGraphicVariantService Instance
        {
            get
            {
                LordGraphicVariantService current = Volatile.Read(ref instance);
                if (current != null) return current;
                lock (InstanceGate)
                {
                    if (instance == null) Volatile.Write(ref instance, new LordGraphicVariantService(new LordVariantGameWorld(() => log)));
                    return instance;
                }
            }
        }

        // APISharedPlugin.Awake: logging only; nothing is registered or hooked here.
        internal static void Initialize(ManualLogSource logger) => log = logger;

        internal static void RefreshAfterSpriteRepack()
        {
            // A publisher may run before any graphic package. Until one registers, there is no index to refresh.
            LordGraphicVariantService current = Volatile.Read(ref instance);
            if (current != null && current.packages.Length != 0) current.RefreshSprites();
        }

        internal LordVariantUnitBindings Units => units;

        private static bool NoGroundMaps(int radius, out GroundOwnerMap map, out string reason)
        {
            map = null;
            reason = "No ground owner maps outside the game.";
            return false;
        }

        internal static long Key(int file, int image) => ((long)file << 32) | (uint)image;
        internal static int FileOf(long key) => (int)(key >> 32);
        private static long LayerId(PaintLayer layer, int objectId) => ((long)layer << 32) | (uint)objectId;

        internal bool TryRegister(string ownerGuid, LordVariantPackage package, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "Owner GUID is required."; return false; }
            if (live && !UnityMainThreadDispatch.IsMainThread) { reason = "Register graphics packages on Unity."; return false; }
            if (package == null) { reason = "A package is required."; return false; }
            lock (registration)
            {
                foreach (LordVariantEntry existing in packages)
                    if (existing.Owner == ownerGuid && existing.Package.Name == package.Name)
                    { reason = "This owner already registered a package named \"" + package.Name + "\"."; return false; }
                LordVariantEntry entry = Index(ownerGuid, package);
                if (entry.Files.Count == 0)
                { reason = "Package \"" + package.Name + "\" has no usable sprites."; return false; }
                if (!started)
                {
                    if (live && refreshWork == null &&
                        !ApiShared.ForMod(APISharedPlugin.PluginGuid).Ui.TryRegisterBeforeRender(
                            "lord-variant-sprite-index", RefreshSprites, out refreshWork, out reason))
                        return false;
                    string lifecycle = world.ObserveMissions(OnMissionBoundary);
                    if (lifecycle != null) { reason = "Lord graphic variants need the mission lifecycle: " + lifecycle; return false; }
                    started = true;
                }
                if (!InstallPaints(entry, out string failures))
                { reason = "No paint site is available for package \"" + package.Name + "\": " + failures; return false; }
                // The shared tile-pass edit is needed only for building and ground tiles, not for unit or animation files.
                if (!tilePassEnabled && HasTileFiles(entry))
                {
                    if (world.EnableTileGraphicPass(out string pass)) tilePassEnabled = true;
                    else WarnOnce("tile-pass", "Tile paint passes unavailable; building tiles stay vanilla: " + pass);
                }
                SetEntryActive(entry, !inactiveOwners.Contains(ownerGuid));
                if (!unitsObserved && entry.Package.TeamMasks.Count > 0)
                {
                    string visuals = world.ObserveUnitVisuals(units);
                    if (visuals == null) unitsObserved = true;
                    else WarnOnce("unit-visuals", "Unit visual events unavailable; unit sprites stay vanilla: " + visuals);
                }
                var all = new List<LordVariantEntry>(packages) { entry };
                all.Sort(Compare);
                packages = all.ToArray();
                RefreshActivation();
                packagesVersion++;
            }
            RefreshSprites();
            reason = string.Empty;
            return true;
        }

        /// <summary>Switches all packages of an owner on or off. Inactive packages are skipped by every paint; later
        /// registrations of a switched-off owner start inactive.</summary>
        internal bool TrySetActive(string ownerGuid, bool active, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "Owner GUID is required."; return false; }
            if (live && !UnityMainThreadDispatch.IsMainThread) { reason = "Register graphics packages on Unity."; return false; }
            lock (registration)
            {
                bool found = false;
                foreach (LordVariantEntry entry in packages)
                {
                    if (entry.Owner != ownerGuid) continue;
                    found = true;
                    SetEntryActive(entry, active);
                }
                if (!found) { reason = "No lord variant package is registered for \"" + ownerGuid + "\"."; return false; }
                if (active) inactiveOwners.Remove(ownerGuid);
                else inactiveOwners.Add(ownerGuid);
                RefreshActivation();
                packagesVersion++;
            }
            reason = string.Empty;
            return true;
        }

        private void SetEntryActive(LordVariantEntry entry, bool active)
        {
            entry.Active = active;
            if (!active)
            {
                Interlocked.Exchange(ref entry.GroundOwners, null)?.Dispose();
                return;
            }
            if (entry.GroundOwners != null || entry.AreaOwner != null || entry.Package.TileMatches != null ||
                entry.Package.OwnerRadius <= 0 || !HasTileFiles(entry)) return;

            if (groundMaps(entry.Package.OwnerRadius, out GroundOwnerMap map, out string why))
                Volatile.Write(ref entry.GroundOwners, map);
            else
                WarnOnce("ground-map:" + entry.Label, "[" + entry.Label + "] ownerRadius " + entry.Package.OwnerRadius +
                    " unavailable, ground stays vanilla: " + why);
        }

        private static int Compare(LordVariantEntry left, LordVariantEntry right)
        {
            int result = left.Package.Priority.CompareTo(right.Package.Priority);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Owner, right.Owner);
            return result != 0 ? result : StringComparer.Ordinal.Compare(left.Package.Name, right.Package.Name);
        }

        // Under the registration lock.
        private void RefreshActivation()
        {
            activePackages = false; unitVariantPackages = false;
            foreach (LordVariantEntry entry in packages)
            {
                if (!entry.Active) continue;
                activePackages = true;
                if (entry.Package.IsUnitVariant) unitVariantPackages = true;
            }
        }

        private bool HasTileFiles(LordVariantEntry entry)
        {
            foreach (int file in entry.Files)
                if (world.IsTileFile(file)) return true;
            return false;
        }

        // Drops invalid files and unit files without a team-colour mask (one warning per file), and files outside
        // the paint file table (one warning per package). Other team-colour files without a mask stay indexed (the
        // layer paint skips them while the game draws them with team colour) but are reported once per package and
        // file; folder packages report them per group while planning instead.
        private LordVariantEntry Index(string owner, LordVariantPackage package)
        {
            var entry = new LordVariantEntry(owner, package);
            var skippedUnits = new SortedSet<int>();
            var unmasked = new SortedSet<int>();
            bool outOfRange = false;
            void AddFile(int file)
            {
                if ((uint)file >= PaintRegistry<BodySpritePaint>.FileTableSize) { outOfRange = true; return; }
                if (!package.TeamMasks.ContainsKey(file))
                {
                    if (world.IsUnitFile(file)) { skippedUnits.Add(file); return; }
                    if (package.AtlasSprites == null && world.UsesTeamColour(file)) unmasked.Add(file);
                }
                entry.Files.Add(file);
            }
            foreach (var sprite in package.Sprites) AddFile(sprite.Key.file);
            if (package.AtlasSprites != null)
                foreach (var sprite in package.AtlasSprites) AddFile(sprite.Key.file);
            foreach (int file in skippedUnits)
                WarnOnce("unit-mask:" + entry.Label + ":" + file,
                    "[" + entry.Label + "] unit sprites of file " + file + " skipped: no team-colour mask (atlas_m.png).");
            foreach (int file in unmasked)
                WarnOnce("team-mask:" + entry.Label + ":" + file,
                    "[" + entry.Label + "] file " + file + " uses team colour; add a team-colour mask (atlas_m.png) or the images are skipped.");
            if (outOfRange)
                WarnOnce("file-range:" + entry.Label,
                    "[" + entry.Label + "] sprites of files outside 0.." + (PaintRegistry<BodySpritePaint>.FileTableSize - 1) + " ignored.");
            return entry;
        }

        // Registers the files no earlier registration covers, per site, in batches with their own IDs. True when at
        // least one site covers at least one of the package's files.
        private bool InstallPaints(LordVariantEntry entry, out string failures)
        {
            var problems = new List<string>();
            bool drawable = false;
            drawable |= Install(PaintSite.TileGraphic, entry.Files, problems,
                (string id, int[] f, out string r) => world.RegisterTileGraphic(id, OnTile, LordGraphicVariants.PaintOrder, f, out r));
            drawable |= Install(PaintSite.Chevron, entry.Files, problems,
                (string id, int[] f, out string r) => world.RegisterChevron(id, OnChevron, LordGraphicVariants.PaintOrder, f, out r));
            drawable |= Install(PaintSite.BodySprite, entry.Files, problems,
                (string id, int[] f, out string r) => world.RegisterBodySprite(id, OnBody, LordGraphicVariants.PaintOrder, f, out r));
            drawable |= Install(PaintSite.BuildingAnimLayer, entry.Files, problems,
                (string id, int[] f, out string r) => world.RegisterLayer(PaintLayer.BuildingAnim, id, OnLayer, LordGraphicVariants.PaintOrder, f, out r));
            if (entry.Files.Contains(WallFillinSite<GameSlot>.File))
                drawable |= Install(PaintSite.WallFillinLayer, new[] { WallFillinSite<GameSlot>.File }, problems,
                    (string id, int[] f, out string r) => world.RegisterLayer(PaintLayer.WallFillin, id, OnLayer, LordGraphicVariants.PaintOrder, f, out r));
            failures = string.Join("; ", problems.ToArray());
            return drawable;
        }

        private delegate bool Registration(string id, int[] files, out string reason);

        private bool Install(PaintSite site, IEnumerable<int> wanted, List<string> problems, Registration register)
        {
            if (!covered.TryGetValue(site, out HashSet<int> done)) covered[site] = done = new HashSet<int>();
            var missing = new SortedSet<int>();
            bool any = false;
            foreach (int file in wanted)
            {
                if (done.Contains(file)) any = true;
                else missing.Add(file);
            }
            if (missing.Count == 0) return any;
            batches.TryGetValue(site, out int batch);
            string id = "lord-variants/" + (batch + 1);
            if (!register(id, new List<int>(missing).ToArray(), out string reason))
            {
                problems.Add(site + ": " + reason);
                WarnOnce("site:" + site + ":" + reason, "Paint site " + site + " unavailable for lord variants: " + reason);
                return any;
            }
            batches[site] = batch + 1;
            done.UnionWith(missing);
            return true;
        }

        internal void OnMissionBoundary()
        {
            Interlocked.Increment(ref generation);
            identity.Clear();
            if (live) refreshWork?.Request();
            else RefreshSprites();
        }

        // Applies mission boundaries and new registrations to the main-thread caches.
        private void Sync()
        {
            int g = Volatile.Read(ref generation), v = packagesVersion;
            if (g == seenGeneration && v == seenVersion) return;
            if (g != seenGeneration)
            {
                layerRenderers.Clear();
                layerByRenderer.Clear();
                units.Clear();
                seenGeneration = g;
            }
            seenVersion = v;
            orders.Clear();
        }

        // Called from startup registration or the dormant Unity frame scheduler.
        // The paint callbacks only read the prebuilt index.
        internal void RefreshSprites()
        {
            try
            {
                spriteIndexReady = world.RefreshSpriteIndex();
                if (spriteIndexReady)
                {
                    wantedFrames.Clear();
                    foreach (LordVariantEntry entry in packages)
                    {
                        entry.Sprites.Clear();
                        foreach (var pair in entry.Package.Sprites)
                            if (entry.Files.Contains(pair.Key.file))
                                entry.Sprites[Key(pair.Key.file, pair.Key.image)] = pair.Value;
                        if (entry.Package.AtlasSprites != null)
                            foreach (var pair in entry.Package.AtlasSprites)
                            {
                                if (!entry.Files.Contains(pair.Key.file)) continue;
                                if (world.TryResolveSpriteSlot(pair.Key.file, pair.Key.frame, out int slot))
                                    entry.Sprites[Key(pair.Key.file, slot)] = pair.Value;
                                else WarnOnce("atlas-frame:" + entry.Label + ":" + pair.Key.file,
                                    "[" + entry.Label + "] unresolved atlas frames for GM " + pair.Key.file + " (first: " + pair.Key.frame + ").");
                            }
                        foreach (long key in entry.Sprites.Keys) wantedFrames.Add(key);
                    }
                }
                else refreshWork?.RequestAfter(SpriteReadRetry);
            }
            catch (Exception error)
            {
                spriteIndexReady = false;
                WarnOnce("sprite-index", "Sprite index unavailable: " + error.Message);
                refreshWork?.RequestAfter(SpriteReadRetry);
            }
        }

        private bool TryGetFrame(Sprite current, PaintSite site, int file, int image, out long key, out bool extenderOverride)
        {
            key = -1;
            extenderOverride = false;
            if (!spriteIndexReady || ReferenceEquals(current, null) ||
                !world.TryIdentifyPaintSprite(current, site, file, image, out int slot, out extenderOverride)) return false;
            key = Key(file, slot);
            return wantedFrames.Contains(key);
        }

        private bool HasActiveTileVariant(long key, bool extenderOverride, bool corner, bool requireMask = false)
        {
            foreach (LordVariantEntry entry in packages)
                if (entry.Active && (!corner || entry.Package.TileMatches == null) &&
                    TryVariant(entry, key, requireMask, extenderOverride, out _)) return true;
            return false;
        }

        private Sprite PickAt(int gameX, int gameY, long key, bool extenderOverride, bool allowAreaOwner,
            out LordVariantEntry chosen, bool requireMask = false)
        {
            chosen = null;
            if (!HasActiveTileVariant(key, extenderOverride, corner: false, requireMask: requireMask) ||
                !world.TryReadTile(gameX, gameY, out WorldTileInfo tile)) return null;

            Sprite direct = Pick(tile.OwnerPlayerId, key, requireMask, extenderOverride, out chosen);
            if (!ReferenceEquals(direct, null)) return direct;

            Sprite result = null;
            int bestRank = int.MaxValue;
            bool mayResolveArea = allowAreaOwner && tile.OwnerPlayerId <= 0 && tile.RegisteredBuildingId == 0 &&
                (tile.Flags & (SHCDESE.Interop.Enums.TilePropertyFlag.IsWall | SHCDESE.Interop.Enums.TilePropertyFlag.IsBuilding |
                    SHCDESE.Interop.Enums.TilePropertyFlag.GoodsyardRelated)) == 0;
            foreach (LordVariantEntry entry in packages)
            {
                GroundOwnerMap ground = Volatile.Read(ref entry.GroundOwners);
                if (!entry.Active || (entry.Package.TileMatches == null &&
                    (!mayResolveArea || entry.AreaOwner == null && ground == null))) continue;
                if (!TryVariant(entry, key, requireMask, extenderOverride, out Sprite sprite)) continue;

                int rank;
                try
                {
                    if (entry.Package.TileMatches != null)
                    {
                        if (!entry.Package.TileMatches(tile)) continue;
                        rank = 5;
                    }
                    else
                    {
                        int owner = entry.AreaOwner != null ? entry.AreaOwner(gameX, gameY) : ground.OwnerAt(gameX, gameY);
                        if (!identity.TryGet(owner, out LordIdentity who)) continue;
                        rank = LordVariantSelection.Rank(entry.Selector, who);
                    }
                }
                catch (Exception error)
                {
                    WarnOnce("tile-selector:" + entry.Label, "[" + entry.Label + "] tile selector failed: " + error.Message);
                    continue;
                }
                if (rank >= bestRank) continue;
                bestRank = rank;
                chosen = entry;
                result = sprite;
                if (rank == 0) break;
            }
            return result;
        }

        private Sprite PickWallCorner(int x, int y, int frame, int quarterTurns, long key, bool extenderOverride,
            out LordVariantEntry chosen)
        {
            chosen = null;
            if (!HasActiveTileVariant(key, extenderOverride, corner: true) ||
                !world.TryReadWallCorner(x, y, out WorldWallCorner corner) || !corner.MatchesFrame(frame, quarterTurns))
                return null;

            int defaultOwner = corner.First.OwnerPlayerId == corner.Second.OwnerPlayerId ? corner.First.OwnerPlayerId : 0;
            int bestRank = int.MaxValue;
            Sprite result = null;
            foreach (LordVariantEntry entry in packages)
            {
                if (!entry.Active || entry.Package.TileMatches != null ||
                    !TryVariant(entry, key, false, extenderOverride, out Sprite sprite)) continue;

                int owner = defaultOwner;
                try
                {
                    if (entry.Package.WallCornerOwner != null) owner = entry.Package.WallCornerOwner(corner);
                }
                catch (Exception error)
                {
                    WarnOnce("corner-selector:" + entry.Label, "[" + entry.Label + "] wall corner selector failed: " + error.Message);
                    continue;
                }
                if (!identity.TryGet(owner, out LordIdentity who)) continue;
                int rank = LordVariantSelection.Rank(entry.Selector, who);
                if (rank >= bestRank) continue;
                bestRank = rank;
                chosen = entry;
                result = sprite;
                if (rank == 0) break;
            }
            return result;
        }

        private Sprite Pick(int owner, long key, bool requireMask, bool extenderOverride, out LordVariantEntry chosen,
            bool warnIfUnmasked = false)
        {
            chosen = null;
            if (!identity.TryGet(owner, out LordIdentity who)) return null;
            foreach (LordVariantEntry entry in OrderFor(owner, who).Order)
                if (TryVariant(entry, key, requireMask, extenderOverride, out Sprite sprite, warnIfUnmasked))
                { chosen = entry; return sprite; }
            return null;
        }

        private bool TryVariant(LordVariantEntry entry, long key, bool requireMask, bool extenderOverride, out Sprite sprite,
            bool warnIfUnmasked = false, bool unitVariantPass = false)
        {
            sprite = null;
            // Variant packages draw only the units of their troop variant; lord, tile and layer selection skip them.
            if (entry.Package.IsUnitVariant != unitVariantPass) return false;
            if (extenderOverride && !entry.Package.ReplaceExtenderOverrides) return false;
            if (!entry.Sprites.TryGetValue(key, out sprite)) return false;
            if (!requireMask || entry.Package.TeamMasks.ContainsKey(FileOf(key))) return true;
            if (warnIfUnmasked && entry.UnmaskedUnitFiles.Add(FileOf(key)))
                WarnOnce("unit-mask:" + entry.Label + ":" + FileOf(key),
                    "[" + entry.Label + "] unit sprites of file " + FileOf(key) + " skipped: no team-colour mask.");
            return false;
        }

        // Troop-variant packages for an exact unit: its published identity (any owner's mark) picks the package.
        private Sprite PickUnitVariant(int unitId, long key, bool extenderOverride, out LordVariantEntry chosen)
        {
            chosen = null;
            uint globalId = world.UnitGlobalId(unitId);
            if (globalId == 0 || !APIShared.Units.UnitIdentityRuntime.Instance.TryGetAny(unitId, globalId,
                out APIShared.Units.UnitIdentitySnapshot identity)) return null;
            Sprite best = null;
            foreach (LordVariantEntry entry in packages)
            {
                if (!entry.Active || !entry.Package.IsUnitVariant ||
                    !string.Equals(entry.Package.UnitVariantOwner, identity.OwnerGuid, StringComparison.Ordinal) ||
                    !string.Equals(entry.Package.UnitVariantId, identity.VariantId, StringComparison.Ordinal)) continue;
                // packages are kept in ascending priority: a later match wins
                if (TryVariant(entry, key, true, extenderOverride, out Sprite sprite, true, unitVariantPass: true))
                { best = sprite; chosen = entry; }
            }
            return best;
        }

        private OrderCache OrderFor(int owner, LordIdentity who)
        {
            if (orders.TryGetValue(owner, out OrderCache cached) && Same(cached.Who, who)) return cached;
            IReadOnlyList<LordVariantEntry> ordered = LordVariantSelection.Order(packages, e => e.Selector, who);
            var order = new List<LordVariantEntry>(ordered.Count);
            foreach (LordVariantEntry entry in ordered)
                if (entry.Active) order.Add(entry);
            cached = new OrderCache { Who = who, Order = order.ToArray() };
            orders[owner] = cached;
            return cached;
        }

        private static bool Same(LordIdentity a, LordIdentity b) =>
            a.IsAi == b.IsAi && a.GraphicsType == b.GraphicsType && a.Culture == b.Culture &&
            string.Equals(a.CustomLord, b.CustomLord, StringComparison.Ordinal) && string.Equals(a.AiLord, b.AiLord, StringComparison.Ordinal);

        private Material[] MaterialsFor(LordVariantEntry entry, int file)
        {
            if (entry.Materials.TryGetValue(file, out Material[] materials)) return materials;
            materials = null;
            if (entry.Package.TeamMasks.TryGetValue(file, out Texture2D mask))
            {
                materials = world.BuildTeamMaterials(mask, out string reason);
                if (materials == null || materials.Length == 0)
                {
                    materials = null;
                    WarnOnce("materials:" + entry.Label + ":" + file,
                        "[" + entry.Label + "] team-colour material for file " + file + " unavailable; its images stay vanilla: " + reason);
                }
            }
            entry.Materials[file] = materials;
            return materials;
        }

        internal static int ChopIndex(int chopFeet)
        {
            if (chopFeet <= 0) return 0;
            int index = chopFeet / 4;
            return index > 6 ? 6 : index;
        }

        internal void WarnOnce(string key, string message)
        {
            bool first;
            lock (warnGate) first = warned.Count < 1024 && warned.Add(key);
            if (!first) return;
            try { world.Warn("LordGraphicVariants: " + message); } catch { }
        }
    }
}
