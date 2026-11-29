using System;
using System.Collections.Generic;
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
        /// <param name="sprites">Replacement sprites keyed by sprite file (GM number) and vanilla image. The image is the
        /// number in the vanilla sprite's name (as in Script Extender atlas frame names such as
        /// <c>tile_churches 676</c>), not necessarily the index passed to <c>spriteLoader.GetGMSprite</c>; the service
        /// maps names to the game's sprites. The normal and the alternate vanilla frame of an image both receive the sprite.</param>
        /// <param name="teamMasks">Optional team-colour masks per sprite file, laid out like the atlas of that file's
        /// sprites. Unit sprites are used only for files with a mask.</param>
        /// <param name="ownerRadius">Ring radius in tiles, 0..10, within which a tile without a building of its own
        /// (walls, fill-ins, ground) still belongs to the nearest building owner; 0 disables that fallback.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="selector"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="ownerRadius"/> is outside 0..10.</exception>
        public LordVariantPackage(string name, LordVariantSelector selector,
            IReadOnlyDictionary<(int file, int image), Sprite> sprites,
            IReadOnlyDictionary<int, Texture2D> teamMasks = null, int ownerRadius = 3)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Selector = selector ?? throw new ArgumentNullException(nameof(selector));
            if (ownerRadius < 0 || ownerRadius > LordVariantManifest.MaxOwnerRadius)
                throw new ArgumentOutOfRangeException(nameof(ownerRadius), ownerRadius, "The owner radius must be 0 to " + LordVariantManifest.MaxOwnerRadius + ".");
            OwnerRadius = ownerRadius;
            var copy = new Dictionary<(int file, int image), Sprite>();
            if (sprites != null)
                foreach (KeyValuePair<(int file, int image), Sprite> entry in sprites)
                    if (!ReferenceEquals(entry.Value, null)) copy[entry.Key] = entry.Value;
            var masks = new Dictionary<int, Texture2D>();
            if (teamMasks != null)
                foreach (KeyValuePair<int, Texture2D> entry in teamMasks)
                    if (!ReferenceEquals(entry.Value, null)) masks[entry.Key] = entry.Value;
            Sprites = copy;
            TeamMasks = masks;
        }

        /// <summary>Package name, unique per owner GUID.</summary>
        public string Name { get; }
        /// <summary>Which players the package applies to.</summary>
        public LordVariantSelector Selector { get; }
        /// <summary>Replacement sprites keyed by sprite file (GM number) and the vanilla image number in the sprite's name.</summary>
        public IReadOnlyDictionary<(int file, int image), Sprite> Sprites { get; }
        /// <summary>Team-colour masks per sprite file; required for unit sprites.</summary>
        public IReadOnlyDictionary<int, Texture2D> TeamMasks { get; }
        /// <summary>Ring radius in tiles (0..10, default 3) of the owner fallback for tiles without a building.</summary>
        public int OwnerRadius { get; }
    }

    /// <summary>
    /// Replaces building, wall, ground, animation and unit graphics per lord through <see cref="PaintEvents"/>, without
    /// hooks of its own: register packages and the service draws their sprites for the players their selectors pick.
    /// </summary>
    /// <remarks>
    /// <para><b>Selection.</b> Per player, matching packages are tried in this order: custom lord name; AI lord (only
    /// without a custom name); lord graphics type (AI only); culture; all AI players (humans only with
    /// <see cref="LordVariantSelector.IncludeHumans"/>). Within a stage, registration order counts. For each painted
    /// image the first package with a variant wins. Choices are cached per mission.</para>
    /// <para><b>Owners.</b> Tiles, chevrons, building animations and wall fill-ins belong to the owner of the building
    /// on their game tile; without one, to the nearest building owner on rings 1..r around it, where r is the largest
    /// <see cref="LordVariantPackage.OwnerRadius"/> among that owner's active packages. Units belong to their
    /// controlling player.</para>
    /// <para><b>Paint rules.</b> The service replaces only what is still a vanilla sprite (an earlier change wins),
    /// claims first, registers at <see cref="PaintOrder"/>, leaves construction reference tiles alone and never changes
    /// simulation state. Unit sprites are drawn with a team-colour material built from the package's mask; unit
    /// files without a mask are skipped with one warning. Failures leave the vanilla image and are logged once per site.</para>
    /// <para><b>Lifetime.</b> Register during plugin startup on the Unity main thread. Registrations last for the
    /// process; there is no unregistration, but <see cref="TrySetActive"/> switches an owner's packages off and on.</para>
    /// </remarks>
    public static class LordGraphicVariants
    {
        /// <summary>Dispatch order of the service's paint registrations: after exact-identity art at the default
        /// order 0, before file-wide themes with larger orders.</summary>
        public const int PaintOrder = 100;

        /// <summary>
        /// Loads and registers lord variant packages from a folder: the folder itself when it contains
        /// <c>package.json</c> (or the legacy <c>gebaeude.json</c>), otherwise each subfolder that does. A package holds
        /// one subfolder per graphics group, named like the Script Extender's groups (e.g. <c>tile_churches</c>), with
        /// <c>atlas.png</c>, <c>atlas.json</c> and optionally the team-colour mask <c>atlas_m.png</c>. Unit groups
        /// (<c>body_*</c>) without a mask are skipped with a warning. Unity main thread only.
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
