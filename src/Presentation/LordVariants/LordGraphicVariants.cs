using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using UnityEngine;

namespace APIShared.Presentation
{
    // Public entry points of the lord variant service. Kept apart from LordGraphicVariantContracts.cs, which
    // Core.Tests compiles without Unity.

    /// <summary>One graphic variant package: which players it applies to and the sprites it draws instead of
    /// vanilla sprites. Immutable; the dictionaries are copied, entries with a null sprite or mask are dropped.</summary>
    /// <remarks>Sprites and masks stay owned by the caller and must live as long as the process (for example with
    /// <c>HideFlags.HideAndDontSave</c>); the service never destroys them.</remarks>
    public sealed class LordVariantPackage
    {
        /// <summary>Creates a package.</summary>
        /// <param name="name">Package name, unique per owner GUID; used in diagnostics.</param>
        /// <param name="selector">Which players the package applies to.</param>
        /// <param name="sprites">Replacement sprites keyed by GM file and actual table slot.</param>
        /// <param name="teamMasks">Optional team-colour masks per sprite file, laid out like the atlas of that file's
        /// sprites. Needed for every file the game draws with team colour (most units, flags and many building
        /// animations); unit sprites and team-colour animation sprites are used only for files with a mask.</param>
        /// <param name="ownerRadius">Ground colouring radius (0..10). Above 0 and without <paramref name="resolveOwner"/>,
        /// unoccupied ground uses the shared <see cref="GroundOwnerMap"/> of this radius, prepared outside paint.</param>
        /// <param name="priority">Lower values win within the same selector stage.</param>
        /// <param name="replaceExtenderOverrides">Allow replacement of confirmed Script Extender overrides.</param>
        /// <param name="resolveOwner">Optional Unity-thread lookup for an unoccupied tile's prepared area rule.
        /// Return a one-based player ID or 0. No native reads, waiting or neighbourhood scans here.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="selector"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="ownerRadius"/> is outside 0..10.</exception>
        public LordVariantPackage(string name, LordVariantSelector selector,
            IReadOnlyDictionary<(int file, int image), Sprite> sprites,
            IReadOnlyDictionary<int, Texture2D> teamMasks = null, int? ownerRadius = null,
            int priority = 0, bool replaceExtenderOverrides = false, Func<int, int, int> resolveOwner = null)
            : this(name, selector, sprites, null, teamMasks, ownerRadius, priority, replaceExtenderOverrides, resolveOwner)
        {
        }

        internal LordVariantPackage(string name, LordVariantSelector selector,
            IReadOnlyDictionary<(int file, string frame), Sprite> atlasSprites,
            IReadOnlyDictionary<int, Texture2D> teamMasks, int? ownerRadius, int priority, bool replaceExtenderOverrides)
            : this(name, selector, null, atlasSprites, teamMasks, ownerRadius, priority, replaceExtenderOverrides, null)
        {
        }

        private LordVariantPackage(string name, LordVariantSelector selector,
            IReadOnlyDictionary<(int file, int image), Sprite> sprites,
            IReadOnlyDictionary<(int file, string frame), Sprite> atlasSprites,
            IReadOnlyDictionary<int, Texture2D> teamMasks, int? ownerRadius,
            int priority, bool replaceExtenderOverrides, Func<int, int, int> resolveOwner, Func<WorldTileInfo, bool> tileMatches = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Selector = selector ?? throw new ArgumentNullException(nameof(selector));
            if (ownerRadius.HasValue && (ownerRadius.Value < 0 || ownerRadius.Value > LordVariantManifest.MaxOwnerRadius))
                throw new ArgumentOutOfRangeException(nameof(ownerRadius), ownerRadius, "The owner radius must be 0 to " + LordVariantManifest.MaxOwnerRadius + ".");
            Priority = priority;
            ReplaceExtenderOverrides = replaceExtenderOverrides;
            ResolveOwner = resolveOwner;
            TileMatches = tileMatches;
            var copy = new Dictionary<(int file, int image), Sprite>();
            if (sprites != null)
                foreach (KeyValuePair<(int file, int image), Sprite> entry in sprites)
                    if (!ReferenceEquals(entry.Value, null)) copy[entry.Key] = entry.Value;
            var masks = new Dictionary<int, Texture2D>();
            if (teamMasks != null)
                foreach (KeyValuePair<int, Texture2D> entry in teamMasks)
                    if (!ReferenceEquals(entry.Value, null)) masks[entry.Key] = entry.Value;
            Sprites = new ReadOnlyDictionary<(int file, int image), Sprite>(copy);
            TeamMasks = new ReadOnlyDictionary<int, Texture2D>(masks);
            AtlasSprites = atlasSprites;
            OwnerRadius = ownerRadius ?? 0;
        }

        /// <summary>Creates a package selected by game-tile facts, including building type and owner.
        /// The predicate runs on the Unity paint thread and should be a cheap value comparison.</summary>
        /// <remarks>Matching lord packages have precedence. This selector applies to visible tiles,
        /// chevrons and building animation layers with a readable game tile.</remarks>
        public static LordVariantPackage CreateForTiles(string name, Func<WorldTileInfo, bool> matches,
            IReadOnlyDictionary<(int file, int image), Sprite> sprites,
            IReadOnlyDictionary<int, Texture2D> teamMasks = null, int priority = 0,
            bool replaceExtenderOverrides = false)
        {
            if (matches == null) throw new ArgumentNullException(nameof(matches));
            return new LordVariantPackage(name, new LordVariantSelector(), sprites, null, teamMasks, null,
                priority, replaceExtenderOverrides, null, matches);
        }

        /// <summary>Returns a copy of this lord package with a caller-provided wall-corner owner rule.
        /// The rule runs during paint. Return a one-based player ID, or zero to keep the current image.
        /// Passing null selects the default: use the common positive owner of both walls, if present.</summary>
        public LordVariantPackage WithWallCornerOwner(Func<WorldWallCorner, int> selectOwner)
        {
            var copy = (LordVariantPackage)MemberwiseClone();
            copy.WallCornerOwner = selectOwner;
            return copy;
        }

        /// <summary>Returns a copy of this package that draws only units marked as the given troop variant
        /// (<see cref="APIShared.Units.UnitCatalog"/>), whoever owns them. Lord selection no longer applies to the copy.</summary>
        /// <remarks>Variant packages win over lord packages for the units they match. Only unit body sprites are drawn;
        /// unit files need team-colour masks as usual.</remarks>
        public LordVariantPackage WithUnitVariant(string ownerGuid, string variantId)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) throw new ArgumentException("An owner GUID is required.", nameof(ownerGuid));
            if (string.IsNullOrWhiteSpace(variantId)) throw new ArgumentException("A variant ID is required.", nameof(variantId));
            var copy = (LordVariantPackage)MemberwiseClone();
            copy.UnitVariantOwner = ownerGuid; copy.UnitVariantId = variantId;
            return copy;
        }

        /// <summary>Owner GUID of the troop variant this package is bound to, or null for a lord or tile package.</summary>
        public string UnitVariantOwner { get; private set; }
        /// <summary>Variant ID of the troop variant this package is bound to, or null.</summary>
        public string UnitVariantId { get; private set; }
        internal bool IsUnitVariant => UnitVariantOwner != null;

        internal Func<WorldWallCorner, int> WallCornerOwner { get; private set; }
        internal Func<WorldTileInfo, bool> TileMatches { get; }

        internal IReadOnlyDictionary<(int file, string frame), Sprite> AtlasSprites { get; }

        /// <summary>Package name, unique per owner GUID.</summary>
        public string Name { get; }
        /// <summary>Which players the package applies to.</summary>
        public LordVariantSelector Selector { get; }
        /// <summary>Replacement sprites keyed by sprite file (GM number) and the actual image slot.</summary>
        public IReadOnlyDictionary<(int file, int image), Sprite> Sprites { get; }
        /// <summary>Team-colour masks per sprite file; required for unit sprites and team-colour animation sprites.</summary>
        public IReadOnlyDictionary<int, Texture2D> TeamMasks { get; }
        /// <summary>Ground colouring radius; above 0 the package reads the shared <see cref="GroundOwnerMap"/> of this
        /// radius unless it supplies <see cref="ResolveOwner"/>. Painting itself performs no area search.</summary>
        public int OwnerRadius { get; }
        /// <summary>Ascending priority within the same selector stage.</summary>
        public int Priority { get; }
        /// <summary>Whether confirmed Script Extender overrides may be replaced.</summary>
        public bool ReplaceExtenderOverrides { get; }
        /// <summary>Optional prepared area lookup for unoccupied tile backgrounds. Runs synchronously while painting.</summary>
        public Func<int, int, int> ResolveOwner { get; }
    }

    /// <summary>
    /// Replaces building, wall, ground, animation and unit graphics per lord through <see cref="PaintEvents"/>, without
    /// hooks of its own: register packages and the service draws their sprites for the players their selectors pick.
    /// </summary>
    /// <remarks>
    /// <para><b>Selection.</b> Per player, matching packages are tried in this order: custom lord name; AI lord (only
    /// without a custom name); lord graphics type (AI only); culture; all AI players (humans only with
    /// <see cref="LordVariantSelector.IncludeHumans"/>). Within a stage packages sort by priority, then ordinal owner GUID and package name.
    /// The first eligible package with a variant for the frame wins.</para>
    /// <para><b>Owners.</b> Uses recorded building and wall owners and unit controllers. Consumers can return
    /// a previously prepared area owner for unoccupied tiles.</para>
    /// <para><b>Paint rules.</b> Vanilla and explicitly allowed Script Extender overrides may be replaced when the
    /// paint is unclaimed. The service leaves construction previews and simulation state untouched.</para>
    /// <para><b>Lifetime.</b> Register during plugin startup on the Unity main thread. Registrations last for the
    /// process; there is no unregistration, but <see cref="TrySetActive"/> switches an owner's packages off and on.</para>
    /// </remarks>
    public static class LordGraphicVariants
    {
        /// <summary>Dispatch order of the service's paint registrations: after exact-identity art at the default
        /// order 0, before file-wide themes with larger orders.</summary>
        public const int PaintOrder = 100;

        /// <summary>Reports exact sprite replacements made by an equivalent atlas repack during startup.
        /// Call on the Unity main thread after replacing the sprites and their matching materials in the
        /// current loader, before the first mission attempt. Copy the original art, frame placement and
        /// palette behaviour. Use the actual source and replacement objects, in that order. The mapping is
        /// copied and applies to this loader and its current GM tables. A replacement qualifies for lord
        /// variants only where it is present in those tables and its source is an original game resource.</summary>
        /// <param name="ownerGuid">The reporting plugin's GUID.</param>
        /// <param name="replacements">A map from source sprites to their equivalent replacements.</param>
        /// <param name="reason">Empty on success; otherwise why the registration was refused.</param>
        /// <returns>False for invalid arguments, conflicting mappings or an unavailable startup loader.</returns>
        public static bool TryRegisterSpriteRepack(string ownerGuid, IReadOnlyDictionary<Sprite, Sprite> replacements, out string reason)
        {
            if (!LordVariantGameWorld.TryRegisterSpriteRepack(ownerGuid, replacements, out reason)) return false;
            LordGraphicVariantService.RefreshAfterSpriteRepack();
            return true;
        }

        /// <summary>
        /// Loads and registers lord variant packages from a folder: the folder itself when it contains
        /// <c>package.json</c>, otherwise each subfolder that does. A package holds
        /// one subfolder per graphics group, named like the Script Extender's groups (e.g. <c>tile_churches</c>), with
        /// <c>atlas.png</c>, <c>atlas.json</c> and optionally the team-colour mask <c>atlas_m.png</c>. Each image may
        /// instead be a block-compressed DDS (<c>atlas.dds</c>, <c>atlas_m.dds</c>: BC1, BC3 or BC7, rows stored
        /// bottom-up, straight alpha, size divisible by 4) loaded through the Script Extender. The DDS wins when both
        /// exist, per slot; atlas and mask are chosen together, so when no mask fits the preferred atlas the PNG atlas
        /// beside it is tried next and the first combination of the same size wins; see docs/LORD_GRAPHIC_VARIANTS.md. Unit groups
        /// (<c>body_*</c>) without a mask are skipped with a warning; other groups whose file the game draws with team
        /// colour (for example <c>anim_windmill</c>) need the mask too and are noted without one, and a mask beside a
        /// group drawn without team colour is ignored with a note. Unity main thread only.
        /// </summary>
        /// <param name="ownerGuid">Your plugin GUID.</param>
        /// <param name="folder">Absolute folder path.</param>
        /// <param name="reason">Empty on full success; otherwise what was skipped, or why nothing was registered.</param>
        /// <returns>True when at least one package was registered.</returns>
        public static bool TryRegisterPackageFolder(string ownerGuid, string folder, out string reason) =>
            LordGraphicVariantService.Instance.TryRegisterFolder(ownerGuid, folder, out reason);

        /// <summary>Registers a package built in code. Unity main thread only.</summary>
        /// <param name="ownerGuid">Your plugin GUID.</param>
        /// <param name="package">The package; its name must be unique for <paramref name="ownerGuid"/>.</param>
        /// <param name="reason">Empty on success; otherwise why the package was rejected.</param>
        /// <returns>False for missing arguments, a duplicate name, a package without usable sprites, an unavailable
        /// mission lifecycle, or when no paint site could be installed.</returns>
        public static bool TryRegister(string ownerGuid, LordVariantPackage package, out string reason) =>
            LordGraphicVariantService.Instance.TryRegister(ownerGuid, package, out reason);

        /// <summary>Switches all packages registered by <paramref name="ownerGuid"/> off or on. Inactive packages are
        /// skipped by every paint (sprites already replaced change back on their next repaint); packages the owner
        /// registers later start in the owner's current state. Registrations, sites and sprites stay in place.</summary>
        /// <param name="ownerGuid">The plugin GUID the packages were registered with.</param>
        /// <param name="active">False to switch the packages off, true to switch them on again.</param>
        /// <param name="reason">Empty on success; otherwise why nothing changed.</param>
        /// <returns>False for a missing GUID or an owner without registered packages.</returns>
        public static bool TrySetActive(string ownerGuid, bool active, out string reason) =>
            LordGraphicVariantService.Instance.TrySetActive(ownerGuid, active, out reason);
    }
}
