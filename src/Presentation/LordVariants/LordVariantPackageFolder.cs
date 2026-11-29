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
        internal int File;
        internal bool IsUnit;
    }

    /// <summary>A package folder whose manifest was read and whose usable group folders were found.</summary>
    internal sealed class LordVariantPackagePlan
    {
        internal string Name, Folder;
        internal LordVariantSelector Selector;
        internal int OwnerRadius = LordVariantManifest.DefaultOwnerRadius;
        internal readonly List<LordVariantGroupPlan> Groups = new List<LordVariantGroupPlan>();
    }

    /// <summary>
    /// Package folder discovery (files only, testable without Unity) and atlas loading (Unity main thread).
    /// Layout: <c>&lt;package&gt;/package.json</c> (or legacy <c>gebaeude.json</c>) and
    /// <c>&lt;package&gt;/&lt;group&gt;/atlas.png + atlas.json [+ atlas_m.png]</c>.
    /// </summary>
    internal static class LordVariantPackageFolder
    {
        internal const string Manifest = "package.json", LegacyManifest = "gebaeude.json";
        internal const string Atlas = "atlas.png", AtlasManifest = "atlas.json", TeamMask = "atlas_m.png";
        internal const string UnitGroupPrefix = "body_";

        /// <summary>Finds the packages of <paramref name="folder"/> in ordinal folder order. Unknown groups, groups with
        /// missing atlas files and unit groups without a team-colour mask are skipped with a note.</summary>
        internal static List<LordVariantPackagePlan> Plan(string folder, IReadOnlyDictionary<string, int> groupFiles, Action<string> note)
        {
            var plans = new List<LordVariantPackagePlan>();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) { note("Folder not found: " + folder); return plans; }
            var candidates = new List<string>();
            if (ManifestPath(folder) != null) candidates.Add(folder);
            else
            {
                string[] children = Directory.GetDirectories(folder);
                Array.Sort(children, StringComparer.Ordinal);
                foreach (string child in children)
                    if (ManifestPath(child) != null) candidates.Add(child);
            }
            if (candidates.Count == 0) { note("No " + Manifest + " or " + LegacyManifest + " in " + folder + " or its subfolders."); return plans; }

            foreach (string packageFolder in candidates)
            {
                string name = Path.GetFileName(packageFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string json;
                try { json = File.ReadAllText(ManifestPath(packageFolder)); }
                catch (Exception error) { note("[" + name + "] manifest unreadable: " + error.Message); continue; }
                if (!LordVariantManifest.TryReadPackage(json, out LordVariantSelector selector, out _, out int ownerRadius, out string error2))
                { note("[" + name + "] " + error2); continue; }
                var plan = new LordVariantPackagePlan { Name = name, Folder = packageFolder, Selector = selector, OwnerRadius = ownerRadius };
                string[] groups = Directory.GetDirectories(packageFolder);
                Array.Sort(groups, StringComparer.Ordinal);
                foreach (string groupFolder in groups)
                {
                    string group = Path.GetFileName(groupFolder);
                    if (groupFiles == null || !groupFiles.TryGetValue(group, out int file))
                    { note("[" + name + "] unknown graphics group \"" + group + "\" skipped."); continue; }
                    string png = Path.Combine(groupFolder, Atlas), atlas = Path.Combine(groupFolder, AtlasManifest);
                    if (!File.Exists(png) || !File.Exists(atlas))
                    { note("[" + name + "] " + group + ": " + Atlas + " or " + AtlasManifest + " missing, skipped."); continue; }
                    string mask = Path.Combine(groupFolder, TeamMask);
                    bool unit = group.StartsWith(UnitGroupPrefix, StringComparison.OrdinalIgnoreCase);
                    if (!File.Exists(mask))
                    {
                        mask = null;
                        if (unit) { note("[" + name + "] " + group + ": unit group without team-colour mask " + TeamMask + " skipped."); continue; }
                    }
                    plan.Groups.Add(new LordVariantGroupPlan { Name = group, File = file, AtlasPng = png, AtlasJson = atlas, Mask = mask, IsUnit = unit });
                }
                if (plan.Groups.Count == 0) { note("[" + name + "] no usable graphics groups."); continue; }
                plans.Add(plan);
            }
            return plans;
        }

        private static string ManifestPath(string folder)
        {
            string path = Path.Combine(folder, Manifest);
            if (File.Exists(path)) return path;
            path = Path.Combine(folder, LegacyManifest);
            return File.Exists(path) ? path : null;
        }

        /// <summary>Loads the atlases of a plan; null when no sprite could be loaded. Unity main thread only.</summary>
        internal static LordVariantPackage Load(LordVariantPackagePlan plan, Action<string> note)
        {
            var sprites = new Dictionary<(int file, int image), Sprite>();
            var masks = new Dictionary<int, Texture2D>();
            foreach (LordVariantGroupPlan group in plan.Groups)
            {
                string json;
                try { json = File.ReadAllText(group.AtlasJson); }
                catch (Exception error) { note("[" + plan.Name + "] " + group.Name + ": " + error.Message); continue; }
                IReadOnlyList<LordVariantFrame> frames = LordVariantManifest.ReadAtlas(json, plan.Name + "/" + group.Name, note);
                IReadOnlyDictionary<int, Sprite> loaded = LordVariantAtlas.Load(group.AtlasPng, frames);
                if (loaded.Count == 0) { note("[" + plan.Name + "] " + group.Name + ": no sprite could be loaded."); continue; }
                Texture2D atlas = null;
                foreach (KeyValuePair<int, Sprite> sprite in loaded)
                {
                    atlas = atlas ?? sprite.Value.texture;
                    if (!sprites.ContainsKey((group.File, sprite.Key))) sprites[(group.File, sprite.Key)] = sprite.Value;
                }
                if (group.Mask == null || masks.ContainsKey(group.File)) continue;
                Texture2D mask = LordVariantAtlas.LoadTexture(group.Mask);
                if (ReferenceEquals(mask, null)) note("[" + plan.Name + "] " + group.Name + ": " + TeamMask + " unreadable.");
                else if (!ReferenceEquals(atlas, null) && (mask.width != atlas.width || mask.height != atlas.height))
                {
                    note("[" + plan.Name + "] " + group.Name + ": " + TeamMask + " size differs from " + Atlas + ", mask ignored.");
                    UnityEngine.Object.Destroy(mask);
                }
                else masks[group.File] = mask;
            }
            return sprites.Count == 0 ? null : new LordVariantPackage(plan.Name, plan.Selector, sprites, masks, plan.OwnerRadius);
        }

        /// <summary>Destroys the sprites, atlas textures and masks of a package created by <see cref="Load"/> that was
        /// not registered. Unity main thread only.</summary>
        internal static void Release(LordVariantPackage package)
        {
            var textures = new HashSet<Texture2D>(LordVariantReferenceComparer<Texture2D>.Instance);
            foreach (Sprite sprite in package.Sprites.Values)
            {
                try
                {
                    Texture2D texture = sprite.texture;
                    if (!ReferenceEquals(texture, null)) textures.Add(texture);
                    UnityEngine.Object.Destroy(sprite);
                }
                catch { }
            }
            foreach (Texture2D mask in package.TeamMasks.Values) textures.Add(mask);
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
            foreach (LordVariantPackagePlan plan in LordVariantPackageFolder.Plan(folder, groups, notes.Add))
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
