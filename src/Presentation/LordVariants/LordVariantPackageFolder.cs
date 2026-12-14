using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace APIShared.Presentation
{
    /// <summary>One graphics group folder of a package: atlas files and the sprite file (GM number) it replaces.</summary>
    internal sealed class LordVariantGroupPlan
    {
        internal string Name, AtlasPng, AtlasJson, Mask;
        // The PNG beside a chosen DDS, loaded when the DDS cannot be (unsupported format, unreadable, wrong size).
        internal string AtlasFallback, MaskFallback;
        internal int File;
        internal bool IsUnit;
    }

    /// <summary>A package folder whose manifest was read and whose usable group folders were found.</summary>
    internal sealed class LordVariantPackagePlan
    {
        internal string Name;
        internal LordVariantSelector Selector;
        // Legacy draft metadata. Drawing performs no radius search.
        internal int? OwnerRadius;
        internal int Priority;
        internal bool ReplaceExtenderOverrides;
        // Troop variant the package is bound to ("unitVariant" in package.json), else null.
        internal string UnitVariantOwner, UnitVariantId;
        internal readonly List<LordVariantGroupPlan> Groups = new List<LordVariantGroupPlan>();
    }

    /// <summary>
    /// Package folder discovery (files only, testable without Unity) and atlas loading (Unity main thread).
    /// Layout: <c>&lt;package&gt;/package.json</c> and
    /// <c>&lt;package&gt;/&lt;group&gt;/atlas.png + atlas.json [+ atlas_m.png]</c>. Each image slot (colour atlas, team mask) reads its
    /// block-compressed DDS (atlas.dds, atlas_m.dds) when present: nobody writes a DDS by accident, so shipping one is the explicit
    /// choice. A PNG beside it is the fallback when the DDS cannot be loaded or does not fit.
    /// </summary>
    internal static class LordVariantPackageFolder
    {
        internal const string Manifest = "package.json", LegacyManifest = "gebaeude.json";
        internal const string Atlas = "atlas.png", AtlasManifest = "atlas.json", TeamMask = "atlas_m.png";
        // Block-compressed alternatives (BC1, BC3 or BC7, see LordVariantAtlas.LoadTexture); preferred per slot, the PNG is the fallback.
        internal const string AtlasDds = "atlas.dds", TeamMaskDds = "atlas_m.dds";
        internal const string UnitGroupPrefix = "body_";

        /// <summary>Finds the packages of <paramref name="folder"/> in ordinal folder order. Unknown groups, groups with
        /// missing atlas files and unit groups without a team-colour mask are skipped with a note. Other groups read
        /// <c>atlas_m.png</c> when <paramref name="teamColour"/> says the game draws their file with team colour (a
        /// missing mask is noted: those images are skipped at paint time) and ignore it with a note otherwise.
        /// Manifest warnings (legacy field names, no selected player) and folders that still hold only a
        /// gebaeude.json are noted as well.</summary>
        internal static List<LordVariantPackagePlan> Plan(string folder, IReadOnlyDictionary<string, int> groupFiles, Action<string> note,
            Func<int, bool> teamColour = null)
        {
            var plans = new List<LordVariantPackagePlan>();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) { note("Folder not found: " + folder); return plans; }
            var candidates = new List<string>();
            bool legacy = false;
            void Classify(string candidate)
            {
                if (File.Exists(Path.Combine(candidate, Manifest))) candidates.Add(candidate);
                else if (File.Exists(Path.Combine(candidate, LegacyManifest)))
                {
                    legacy = true;
                    note("[" + NameOf(candidate) + "] " + LegacyManifest + " is no longer read; rename it to " + Manifest +
                        " and rename its fields (lord/lords -> aiLords, customLord -> customLords, lordTypen -> lordGraphicsTypes, " +
                        "alleSpieler -> includeHumans, beschreibung -> description); package skipped.");
                }
            }
            Classify(folder);
            if (candidates.Count == 0 && !legacy)
            {
                string[] children = Directory.GetDirectories(folder);
                Array.Sort(children, StringComparer.Ordinal);
                foreach (string child in children) Classify(child);
            }
            if (candidates.Count == 0)
            {
                if (!legacy) note("No " + Manifest + " in " + folder + " or its subfolders.");
                return plans;
            }

            foreach (string packageFolder in candidates)
            {
                string name = NameOf(packageFolder);
                string json;
                try { json = File.ReadAllText(Path.Combine(packageFolder, Manifest)); }
                catch (Exception error) { note("[" + name + "] manifest unreadable: " + error.Message); continue; }
                if (!LordVariantManifest.TryReadPackage(json, out LordVariantSelector selector, out _, out int? ownerRadius,
                    out int priority, out bool replaceExtenderOverrides, out string error2, message => note("[" + name + "] " + message)))
                { note("[" + name + "] " + error2); continue; }
                if (!LordVariantManifest.TryReadUnitVariant(json, out string variantOwner, out string variantId, out string error3))
                { note("[" + name + "] " + error3); continue; }
                var plan = new LordVariantPackagePlan
                {
                    UnitVariantOwner = variantOwner,
                    UnitVariantId = variantId,
                    Name = name,
                    Selector = selector,
                    OwnerRadius = ownerRadius,
                    Priority = priority,
                    ReplaceExtenderOverrides = replaceExtenderOverrides
                };
                string[] groups = Directory.GetDirectories(packageFolder);
                Array.Sort(groups, StringComparer.Ordinal);
                var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string groupFolder in groups)
                {
                    string group = Path.GetFileName(groupFolder);
                    if (groupFiles == null || !groupFiles.TryGetValue(group, out int file))
                    { note("[" + name + "] unknown graphics group \"" + group + "\" skipped."); continue; }
                    string png = Choose(groupFolder, AtlasDds, Atlas, out string pngFallback), atlas = Path.Combine(groupFolder, AtlasManifest);
                    if (png == null || !File.Exists(atlas))
                    { note("[" + name + "] " + group + ": " + Atlas + " (or " + AtlasDds + ") or " + AtlasManifest + " missing, skipped."); continue; }
                    bool unit = group.StartsWith(UnitGroupPrefix, StringComparison.OrdinalIgnoreCase);
                    string mask = Choose(groupFolder, TeamMaskDds, TeamMask, out string maskFallback);
                    bool hasMask = mask != null;
                    if (unit && !hasMask)
                    { note("[" + name + "] " + group + ": unit group without team-colour mask " + TeamMask + " (or " + TeamMaskDds + ") skipped."); continue; }
                    if (!groupNames.Add(group))
                    { note("[" + name + "] duplicate graphics group \"" + group + "\" skipped."); continue; }
                    if (!unit)
                    {
                        // Unit groups keep their mask unconditionally (the body paint always uses team materials).
                        bool team = teamColour != null && teamColour(file);
                        if (team && !hasMask)
                            note("[" + name + "] " + group + " uses team colour; add " + TeamMask + " (or " + TeamMaskDds + ") or the images are skipped.");
                        else if (!team && hasMask)
                            note("[" + name + "] " + group + ": " + Path.GetFileName(mask) + " ignored, the game draws this group without team colour.");
                        if (!team || !hasMask) mask = maskFallback = null;
                    }
                    plan.Groups.Add(new LordVariantGroupPlan { Name = group, File = file, AtlasPng = png, AtlasJson = atlas, Mask = mask, IsUnit = unit,
                        AtlasFallback = pngFallback, MaskFallback = maskFallback });
                }
                if (plan.Groups.Count == 0) { note("[" + name + "] no usable graphics groups."); continue; }
                plans.Add(plan);
            }
            return plans;
        }

        /// <summary>The slot's DDS when present, otherwise its PNG, otherwise null; <paramref name="fallback"/> is the PNG
        /// beside a chosen DDS. Decided per slot, so a DDS colour atlas can go with a PNG mask and vice versa.</summary>
        private static string Choose(string folder, string dds, string png, out string fallback)
        {
            string ddsPath = Path.Combine(folder, dds), pngPath = Path.Combine(folder, png);
            bool hasPng = File.Exists(pngPath);
            if (File.Exists(ddsPath)) { fallback = hasPng ? pngPath : null; return ddsPath; }
            fallback = null;
            return hasPng ? pngPath : null;
        }

        /// <summary>Loader hint for a DDS that yielded no texture; empty for PNGs.</summary>
        internal static string Unreadable(string path) =>
            path != null && path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
                ? " (a DDS must be BC1, BC3 or BC7; see the Script Extender log for the reason)"
                : "";

        private sealed class LoadedAtlas
        {
            internal IReadOnlyDictionary<string, Sprite> Sprites;
            internal Texture2D Texture;
        }

        /// <summary>
        /// Picks the first usable colour atlas and team-colour mask of a group. Atlases are tried in order (preferred DDS, then
        /// the PNG beside it); for each readable atlas the masks are tried in order (preferred DDS, then PNG) and the first one
        /// of the same size is taken. When no mask fits an atlas, that atlas is released and the next one is tried, so a
        /// readable but larger atlas.dds does not block a matching atlas.png + atlas_m.png pair. Without masks the first
        /// readable atlas wins. Each mask is loaded at most once; every candidate that is not returned is released.
        /// Free of Unity types so the choice can be tested without the engine.
        /// </summary>
        /// <param name="loadAtlas">Loads an atlas with its sprites; null when no sprite could be created.</param>
        /// <param name="loadMask">Loads a mask; null when unreadable.</param>
        /// <param name="fits">Whether a loaded mask (possibly null) can go with a loaded atlas.</param>
        internal static bool PickPair<TAtlas, TMask>(IReadOnlyList<string> atlasPaths, IReadOnlyList<string> maskPaths,
            Func<string, TAtlas> loadAtlas, Func<string, TMask> loadMask, Func<TMask, TAtlas, bool> fits,
            Func<TMask, TAtlas, string> maskSize, Func<TAtlas, string> atlasSize,
            Action<TAtlas> releaseAtlas, Action<TMask> releaseMask, Action<string> note,
            out TAtlas atlas, out TMask mask, out string atlasPath, out string maskPath)
            where TAtlas : class where TMask : class
        {
            atlas = null; mask = null; atlasPath = null; maskPath = null;
            var loadedMasks = new TMask[maskPaths.Count];
            var tried = new bool[maskPaths.Count];
            int chosenMask = -1;
            try
            {
                for (int a = 0; a < atlasPaths.Count && atlas == null; a++)
                {
                    string path = atlasPaths[a];
                    string next = a + 1 < atlasPaths.Count ? "; trying " + Path.GetFileName(atlasPaths[a + 1]) + " instead." : "; group skipped.";
                    TAtlas candidate = loadAtlas(path);
                    if (candidate == null)
                    {
                        note("no sprite could be loaded from " + Path.GetFileName(path) + Unreadable(path) + next);
                        continue;
                    }
                    if (maskPaths.Count == 0) { atlas = candidate; atlasPath = path; break; }
                    for (int m = 0; m < maskPaths.Count; m++)
                    {
                        if (!tried[m]) { tried[m] = true; loadedMasks[m] = loadMask(maskPaths[m]); }
                        if (fits(loadedMasks[m], candidate)) { chosenMask = m; break; }
                        string mask2 = Path.GetFileName(maskPaths[m]);
                        note(mask2 + " must be readable and match the atlas size (" + Path.GetFileName(path) + " is " + atlasSize(candidate) +
                            (loadedMasks[m] == null ? ")" + Unreadable(maskPaths[m]) : ", the mask " + maskSize(loadedMasks[m], candidate) + ")") +
                            (m + 1 < maskPaths.Count ? "; trying " + Path.GetFileName(maskPaths[m + 1]) + "." : next));
                    }
                    if (chosenMask < 0) { releaseAtlas(candidate); continue; }
                    atlas = candidate; atlasPath = path;
                    mask = loadedMasks[chosenMask]; maskPath = maskPaths[chosenMask];
                }
                return atlas != null;
            }
            finally
            {
                for (int m = 0; m < loadedMasks.Length; m++)
                    if (m != chosenMask && loadedMasks[m] != null) releaseMask(loadedMasks[m]);
            }
        }

        private static string NameOf(string folder) =>
            Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        /// <summary>Loads the atlases of a plan; null when no sprite could be loaded. Unity main thread only.</summary>
        internal static LordVariantPackage Load(LordVariantPackagePlan plan, Action<string> note)
        {
            var sprites = new Dictionary<(int file, string frame), Sprite>();
            var masks = new Dictionary<int, Texture2D>();
            foreach (LordVariantGroupPlan group in plan.Groups)
            {
                string label = "[" + plan.Name + "] " + group.Name + ": ";
                // The public package binds team-colour masks per GM file. Keep one masked atlas per such file so
                // another graphics group's frames can never use a mask with unrelated texture coordinates.
                if (group.Mask != null && masks.ContainsKey(group.File))
                {
                    note(label + "another masked group in this package already supplies this GM file; group skipped.");
                    continue;
                }
                LoadedAtlas chosen = null;
                Texture2D mask = null;
                bool retained = false;
                try
                {
                    string json = File.ReadAllText(group.AtlasJson);
                    IReadOnlyList<LordVariantFrame> frames = LordVariantManifest.ReadAtlas(json, group.Name, message => note(label + message));
                    var atlasPaths = new List<string> { group.AtlasPng };
                    if (group.AtlasFallback != null) atlasPaths.Add(group.AtlasFallback);
                    var maskPaths = new List<string>();
                    if (group.Mask != null) maskPaths.Add(group.Mask);
                    if (group.MaskFallback != null) maskPaths.Add(group.MaskFallback);
                    if (!PickPair(atlasPaths, maskPaths,
                        path =>
                        {
                            IReadOnlyDictionary<string, Sprite> cut = LordVariantAtlas.Load(path, frames, out Texture2D texture);
                            return cut.Count == 0 ? null : new LoadedAtlas { Sprites = cut, Texture = texture };
                        },
                        LordVariantAtlas.LoadTexture,
                        (candidate, atlas) => candidate != null && candidate.width == atlas.Texture.width && candidate.height == atlas.Texture.height,
                        (candidate, atlas) => candidate == null ? "unreadable" : candidate.width + "x" + candidate.height,
                        atlas => atlas.Texture.width + "x" + atlas.Texture.height,
                        atlas => ReleaseSprites(atlas.Sprites.Values),
                        candidate => UnityEngine.Object.Destroy(candidate),
                        message => note(label + message),
                        out chosen, out mask, out _, out _))
                        continue;
                    if (mask != null) masks.Add(group.File, mask);
                    foreach (KeyValuePair<string, Sprite> sprite in chosen.Sprites)
                        sprites.Add((group.File, sprite.Key), sprite.Value);
                    retained = true;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is UnityException)
                {
                    note(label + error.Message);
                }
                finally
                {
                    if (!retained)
                    {
                        if (chosen != null) ReleaseSprites(chosen.Sprites.Values);
                        if (mask != null) UnityEngine.Object.Destroy(mask);
                    }
                }
            }
            if (sprites.Count == 0) return null;
            var package = new LordVariantPackage(plan.Name, plan.Selector, sprites,
                masks, plan.OwnerRadius, plan.Priority, plan.ReplaceExtenderOverrides);
            return plan.UnitVariantOwner == null ? package : package.WithUnitVariant(plan.UnitVariantOwner, plan.UnitVariantId);
        }

        /// <summary>Destroys the sprites, atlas textures and masks of a package created by <see cref="Load"/> that was
        /// not registered. Unity main thread only.</summary>
        internal static void Release(LordVariantPackage package)
        {
            ReleaseSprites(package.AtlasSprites.Values);
            foreach (Texture2D mask in package.TeamMasks.Values) UnityEngine.Object.Destroy(mask);
        }

        private static void ReleaseSprites(IEnumerable<Sprite> sprites)
        {
            var textures = new HashSet<Texture2D>(LordVariantReferenceComparer<Texture2D>.Instance);
            foreach (Sprite sprite in sprites)
            {
                try
                {
                    Texture2D texture = sprite.texture;
                    if (!ReferenceEquals(texture, null)) textures.Add(texture);
                    UnityEngine.Object.Destroy(sprite);
                }
                catch { }
            }
            foreach (Texture2D texture in textures)
            {
                try { UnityEngine.Object.Destroy(texture); }
                catch { }
            }
        }
    }

    internal sealed partial class LordGraphicVariantService
    {
        internal bool TryRegisterFolder(string ownerGuid, string folder, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid)) { reason = "Owner GUID is required."; return false; }
            IReadOnlyDictionary<string, int> groups = world.GroupFiles();
            if (groups == null || groups.Count == 0)
            { reason = "The Script Extender's graphics group names are unavailable."; return false; }
            var notes = new List<string>();
            int registered = 0;
            foreach (LordVariantPackagePlan plan in LordVariantPackageFolder.Plan(folder, groups, notes.Add, world.UsesTeamColour))
            {
                LordVariantPackage package;
                try { package = LordVariantPackageFolder.Load(plan, notes.Add); }
                catch (Exception error) { notes.Add("[" + plan.Name + "] loading failed: " + error.Message); continue; }
                if (package == null) { notes.Add("[" + plan.Name + "] no sprites loaded."); continue; }
                if (TryRegister(ownerGuid, package, out string refused)) registered++;
                else
                {
                    notes.Add("[" + plan.Name + "] " + refused);
                    // The service keeps no reference to a refused package: free what the folder loader created.
                    LordVariantPackageFolder.Release(package);
                }
            }
            foreach (string note in notes) WarnOnce("folder:" + ownerGuid + ":" + note, ownerGuid + ": " + note);
            reason = string.Join("; ", notes.ToArray());
            return registered > 0;
        }
    }
}
