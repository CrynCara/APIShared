using System;
using System.Collections.Generic;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>One registered package with its sprites indexed for paint-time lookups.</summary>
    internal sealed class LordVariantEntry
    {
        internal readonly string Owner;
        internal readonly LordVariantPackage Package;
        internal readonly Dictionary<long, Sprite> Sprites = new Dictionary<long, Sprite>();
        internal readonly HashSet<int> Files = new HashSet<int>();
        // Unit files this package has sprites for but no mask; checked before any warning is formatted (main thread).
        internal readonly HashSet<int> UnmaskedUnitFiles = new HashSet<int>();
        // Unit materials per file, built on first use on the main thread; a null value records a failure.
        internal readonly Dictionary<int, Material[]> Materials = new Dictionary<int, Material[]>();
        // False while the owner is switched off (LordGraphicVariants.TrySetActive); written under the registration lock.
        internal volatile bool Active = true;
        internal LordVariantEntry(string owner, LordVariantPackage package) { Owner = owner; Package = package; }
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
        private const int VanillaRetryFrames = 30;
        private static readonly LordVariantEntry[] NoPackages = new LordVariantEntry[0];
        private static readonly int[] NoFiles = new int[0];

        private static ManualLogSource log;
        private static LordGraphicVariantService instance;
        private static readonly object InstanceGate = new object();

        private readonly ILordVariantWorld world;
        private readonly LordIdentityReader identity;
        private readonly Func<int> now;
        private readonly Func<int, int, int> buildingOwnerAt;

        // Registration state, under the registration lock.
        private readonly object registration = new object();
        private readonly Dictionary<PaintSite, HashSet<int>> covered = new Dictionary<PaintSite, HashSet<int>>();
        private readonly Dictionary<PaintSite, int> batches = new Dictionary<PaintSite, int>();
        private readonly HashSet<string> inactiveOwners = new HashSet<string>(StringComparer.Ordinal);
        private bool started, unitsObserved, tilePassEnabled;

        // Published by registration, read by paints.
        private volatile LordVariantEntry[] packages = NoPackages;
        private volatile int[] files = NoFiles;
        private volatile int packagesVersion;
        private int generation;
        // Largest owner radius of the active packages: how far the ring search looks at most.
        private volatile int searchRadius;

        // Main-thread paint state.
        private int seenGeneration, seenVersion;
        private readonly Dictionary<Sprite, long> vanilla = new Dictionary<Sprite, long>(LordVariantReferenceComparer<Sprite>.Instance);
        private readonly HashSet<int> vanillaFiles = new HashSet<int>();
        private bool vanillaReady;
        private int vanillaRetryAt = int.MinValue;
        // The loader arrays each indexed file was read from; a mission boundary keeps the index while they stay the same.
        private readonly Dictionary<int, VanillaSource> vanillaSources = new Dictionary<int, VanillaSource>();
        private readonly Dictionary<int, OrderCache> orders = new Dictionary<int, OrderCache>();
        private readonly Dictionary<long, LayerEntry> layerRenderers = new Dictionary<long, LayerEntry>();
        private readonly Dictionary<SpriteRenderer, long> layerByRenderer = new Dictionary<SpriteRenderer, long>(LordVariantReferenceComparer<SpriteRenderer>.Instance);
        private readonly LordVariantUnitBindings units;

        private readonly object warnGate = new object();
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);

        // Order: the player's active packages in selection order; Radius: the largest owner radius among them.
        private struct OrderCache { public LordIdentity Who; public LordVariantEntry[] Order; public int Radius; }
        private struct VanillaSource { public object Main, Alternate; }
        // RetryAt/Version/X/Y cache a resolution without a variant (OnLayer).
        private struct LayerEntry { public SpriteRenderer Renderer; public Sprite Vanilla; public long Key; public int Image, RetryAt, Version, X, Y; }

        internal LordGraphicVariantService(ILordVariantWorld world, LordIdentitySources sources = null, Func<int> now = null)
        {
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            this.now = now ?? (() => Time.frameCount);
            identity = new LordIdentityReader(sources, message => WarnOnce("identity:" + message, message), this.now);
            buildingOwnerAt = world.BuildingOwnerAt;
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

        internal LordVariantUnitBindings Units => units;

        /// <summary>How far the ring search looks at most: the largest owner radius of the active packages.</summary>
        internal int SearchRadius => searchRadius;

        internal static long Key(int file, int image) => ((long)file << 32) | (uint)image;
        internal static int FileOf(long key) => (int)(key >> 32);
        private static long LayerId(PaintLayer layer, int objectId) => ((long)layer << 32) | (uint)objectId;

        internal bool TryRegister(string ownerGuid, LordVariantPackage package, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "Owner GUID is required."; return false; }
            if (package == null) { reason = "A package is required."; return false; }
            lock (registration)
            {
                foreach (LordVariantEntry existing in packages)
                    if (existing.Owner == ownerGuid && existing.Package.Name == package.Name)
                    { reason = "This owner already registered a package named \"" + package.Name + "\"."; return false; }
                LordVariantEntry entry = Index(ownerGuid, package);
                if (entry.Sprites.Count == 0)
                { reason = "Package \"" + package.Name + "\" has no usable sprites."; return false; }
                if (!started)
                {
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
                entry.Active = !inactiveOwners.Contains(ownerGuid);
                if (!unitsObserved && entry.Package.TeamMasks.Count > 0)
                {
                    string visuals = world.ObserveUnitVisuals(units);
                    if (visuals == null) unitsObserved = true;
                    else WarnOnce("unit-visuals", "Unit visual events unavailable; unit sprites stay vanilla: " + visuals);
                }
                var all = new List<LordVariantEntry>(packages) { entry };
                var union = new SortedSet<int>(files);
                union.UnionWith(entry.Files);
                files = new List<int>(union).ToArray();
                packages = all.ToArray();
                searchRadius = ActiveSearchRadius();
                packagesVersion++;
            }
            reason = string.Empty;
            return true;
        }

        /// <summary>Switches all packages of an owner on or off. Inactive packages are skipped by every paint; later
        /// registrations of a switched-off owner start inactive.</summary>
        internal bool TrySetActive(string ownerGuid, bool active, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "Owner GUID is required."; return false; }
            lock (registration)
            {
                bool found = false;
                foreach (LordVariantEntry entry in packages)
                {
                    if (entry.Owner != ownerGuid) continue;
                    found = true;
                    entry.Active = active;
                }
                if (!found) { reason = "No lord variant package is registered for \"" + ownerGuid + "\"."; return false; }
                if (active) inactiveOwners.Remove(ownerGuid);
                else inactiveOwners.Add(ownerGuid);
                searchRadius = ActiveSearchRadius();
                packagesVersion++;
            }
            reason = string.Empty;
            return true;
        }

        // Under the registration lock.
        private int ActiveSearchRadius()
        {
            int radius = 0;
            foreach (LordVariantEntry entry in packages)
                if (entry.Active && entry.Package.OwnerRadius > radius) radius = entry.Package.OwnerRadius;
            return radius;
        }

        private bool HasTileFiles(LordVariantEntry entry)
        {
            foreach (int file in entry.Files)
                if (world.IsTileFile(file)) return true;
            return false;
        }

        // Drops invalid files and unit files without a team-colour mask (one warning per file), and files outside
        // the paint file table (one warning per package).
        private LordVariantEntry Index(string owner, LordVariantPackage package)
        {
            var entry = new LordVariantEntry(owner, package);
            var skippedUnits = new SortedSet<int>();
            bool outOfRange = false;
            foreach (KeyValuePair<(int file, int image), Sprite> sprite in package.Sprites)
            {
                int file = sprite.Key.file;
                if ((uint)file >= PaintRegistry<BodySpritePaint>.FileTableSize) { outOfRange = true; continue; }
                if (!package.TeamMasks.ContainsKey(file) && world.IsUnitFile(file)) { skippedUnits.Add(file); continue; }
                entry.Sprites[Key(file, sprite.Key.image)] = sprite.Value;
                entry.Files.Add(file);
            }
            foreach (int file in skippedUnits)
                WarnOnce("unit-mask:" + entry.Label + ":" + file,
                    "[" + entry.Label + "] unit sprites of file " + file + " skipped: no team-colour mask (atlas_m.png).");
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
            Install(PaintSite.BuildingAnimLayer, entry.Files, problems,
                (string id, int[] f, out string r) => world.RegisterLayer(PaintLayer.BuildingAnim, id, OnLayer, LordGraphicVariants.PaintOrder, f, out r));
            if (entry.Files.Contains(WallFillinSite<GameSlot>.File))
                Install(PaintSite.WallFillinLayer, new[] { WallFillinSite<GameSlot>.File }, problems,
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
                // The vanilla index survives a mission boundary while the loader still holds the same sprite arrays.
                if (!VanillaSourcesUnchanged()) ResetVanilla();
            }
            if (v != seenVersion)
            {
                ResetVanilla();
                seenVersion = v;
            }
            orders.Clear();
        }

        private void ResetVanilla()
        {
            vanilla.Clear();
            vanillaFiles.Clear();
            vanillaSources.Clear();
            vanillaReady = false;
            vanillaRetryAt = int.MinValue;
        }

        private bool VanillaSourcesUnchanged()
        {
            try
            {
                foreach (KeyValuePair<int, VanillaSource> indexed in vanillaSources)
                {
                    world.GetVanillaSources(indexed.Key, out object main, out object alternate);
                    if (!ReferenceEquals(main, indexed.Value.Main) || !ReferenceEquals(alternate, indexed.Value.Alternate)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>The package key of a sprite that is still a vanilla sprite of <paramref name="file"/> with a variant
        /// in some package, or -1.</summary>
        private long VanillaKey(Sprite current, int file)
        {
            if (ReferenceEquals(current, null)) return -1;
            if (!vanillaReady) BuildVanilla();
            return vanilla.TryGetValue(current, out long key) && FileOf(key) == file ? key : -1;
        }

        private void BuildVanilla()
        {
            int frame = now();
            if (frame < vanillaRetryAt) return;
            var wanted = new HashSet<long>();
            foreach (LordVariantEntry entry in packages)
                foreach (long key in entry.Sprites.Keys) wanted.Add(key);
            // Files whose sprites are not loaded yet are retried every VanillaRetryFrames frames; the others are indexed
            // once and serve paints meanwhile.
            bool all = true;
            foreach (int file in files)
            {
                if (vanillaFiles.Contains(file)) continue;
                int f = file;
                bool ready;
                object main, alternate;
                try
                {
                    world.GetVanillaSources(f, out main, out alternate);
                    ready = world.VisitVanillaSprites(f, (sprite, image) =>
                    {
                        long key = Key(f, image);
                        if (!ReferenceEquals(sprite, null) && wanted.Contains(key) && !vanilla.ContainsKey(sprite)) vanilla[sprite] = key;
                    });
                }
                catch (Exception error)
                {
                    // For example the loader's private arrays could not be reflected: nothing is retried before the
                    // retry frame, and the cause is logged once.
                    WarnOnce("vanilla-index", "Vanilla sprites unreadable; graphics stay vanilla until they can be read: " + error.Message);
                    vanillaReady = false;
                    vanillaRetryAt = frame + VanillaRetryFrames;
                    return;
                }
                if (ready)
                {
                    vanillaFiles.Add(f);
                    vanillaSources[f] = new VanillaSource { Main = main, Alternate = alternate };
                }
                else all = false;
            }
            vanillaReady = all;
            if (!all) vanillaRetryAt = frame + VanillaRetryFrames;
        }

        /// <summary>Owner of a game tile: the building on it, otherwise the nearest building owner on rings up to the
        /// largest active owner radius, accepted only when its ring lies within that owner's own radius (the largest
        /// owner radius among the owner's active packages).</summary>
        internal int OwnerAt(int gameX, int gameY)
        {
            int owner = world.BuildingOwnerAt(gameX, gameY);
            if (owner > 0) return owner;
            int radius = searchRadius;
            if (radius <= 0) return -1;
            owner = LordOwnerSearch.Nearest(gameX, gameY, radius, buildingOwnerAt, out int ring);
            if (owner <= 0 || !identity.TryGet(owner, out LordIdentity who)) return -1;
            return ring <= OrderFor(owner, who).Radius ? owner : -1;
        }

        /// <summary>The variant the owner's first matching package has for the key, or null. Unit paints skip packages
        /// without a team-colour mask for the file.</summary>
        private Sprite Pick(int owner, long key, bool unit, out LordVariantEntry chosen)
        {
            chosen = null;
            if (owner <= 0 || !identity.TryGet(owner, out LordIdentity who)) return null;
            LordVariantEntry[] order = OrderFor(owner, who).Order;
            for (int i = 0; i < order.Length; i++)
            {
                if (!order[i].Sprites.TryGetValue(key, out Sprite sprite)) continue;
                if (unit && !order[i].Package.TeamMasks.ContainsKey(FileOf(key)))
                {
                    if (order[i].UnmaskedUnitFiles.Add(FileOf(key)))
                        WarnOnce("unit-mask:" + order[i].Label + ":" + FileOf(key),
                            "[" + order[i].Label + "] unit sprites of file " + FileOf(key) + " skipped: no team-colour mask (atlas_m.png).");
                    continue;
                }
                chosen = order[i];
                return sprite;
            }
            return null;
        }

        // Rebuilt after a mission boundary, a registration or an activation change (Sync clears the cache).
        private OrderCache OrderFor(int owner, LordIdentity who)
        {
            if (orders.TryGetValue(owner, out OrderCache cached) && Same(cached.Who, who)) return cached;
            IReadOnlyList<LordVariantEntry> ordered = LordVariantSelection.Order(packages, e => e.Selector, who);
            var order = new List<LordVariantEntry>(ordered.Count);
            int radius = 0;
            foreach (LordVariantEntry entry in ordered)
            {
                if (!entry.Active) continue;
                order.Add(entry);
                if (entry.Package.OwnerRadius > radius) radius = entry.Package.OwnerRadius;
            }
            cached = new OrderCache { Who = who, Order = order.ToArray(), Radius = radius };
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
                        "[" + entry.Label + "] team-colour material for file " + file + " unavailable; units stay vanilla: " + reason);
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
