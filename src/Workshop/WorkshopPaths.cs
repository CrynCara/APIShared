using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using APIShared.Steam;

namespace APIShared.Workshop
{
    internal static class WorkshopPaths
    {
        internal static string Relative(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(c => c < 32 || c == 127)) throw new InvalidDataException("Control character or empty path.");
            foreach (string part in value.Split('/')) WorkshopInventory.CheckGuid(part);
            if (value.Contains("\\") || value.Contains(":")) throw new InvalidDataException("Use relative forward-slash paths.");
            return value;
        }
        internal static string PluginRoot(string root)
        {
            Relative(root);
            string[] segments = root.Split('/');
            if (segments.Length != 3 || segments[0] != "BepInEx" || segments[1] != "plugins" ||
                segments[2].Equals("APIShared_Serp", StringComparison.OrdinalIgnoreCase) || segments[2].Equals("000shcdese", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A root must be a non-infrastructure BepInEx/plugins/<folder>.");
            return root;
        }
        internal static string ContainingPluginRoot(string path)
        {
            string[] parts = path.Split('/');
            if (parts.Length < 4) throw new InvalidDataException("Expected a path inside a plugin root: " + path);
            return PluginRoot(string.Join("/", parts.Take(3)));
        }
        internal static string DeliveredPath(string path)
        {
            Relative(path); string[] parts = path.Split('/');
            if (parts.Length < 4) throw new InvalidDataException("Expected a plugin file.");
            PluginRoot(string.Join("/", parts.Take(3)));
            if (parts.Skip(3).Any(x => x.Equals("config", StringComparison.OrdinalIgnoreCase) || x.Equals("LobbyModSettings", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Mutable settings must not be delivered.");
            return path;
        }
        internal static string Inside(string root, string relative)
        {
            Relative(relative);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Escaping path.");
            CheckLinks(fullRoot); CheckLinks(target); return target;
        }
        internal static void CheckLinks(string path)
        {
            for (string current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                try {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) {
                        var exception = new InvalidDataException("Linked path: " + current + ". Use the canonical installation path or update manually.");
                        WorkshopDiagnostics.MarkBlocked(exception);
                        throw exception;
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        internal static IEnumerable<string> Enumerate(string root)
        {
            CheckLinks(root);
            foreach (string file in Directory.EnumerateFiles(root)) { CheckLinks(file); yield return file; }
            foreach (string directory in Directory.EnumerateDirectories(root))
                foreach (string file in Enumerate(directory)) yield return file;
        }
        // Previously published packages can establish ownership even when they use
        // the pre-0.84 Steam asset layout. New installation and publishing stay strict.
        internal static void VerifyPublishedInventory(WorkshopPackage package, string source) =>
            Verify(package, source, allowLegacySteamLayout: WorkshopPackageCodec.Version(package.MinimumAPISharedVersion) < new Version(0, 84, 0, 0));

        internal static void Verify(WorkshopPackage package, string source) => Verify(package, source, allowLegacySteamLayout: false);

        private static void Verify(WorkshopPackage package, string source, bool allowLegacySteamLayout)
        {
            string payload = Inside(source, "Payload");
            var actual = Enumerate(payload).Select(f => f.Substring(payload.Length + 1).Replace('\\', '/')).ToArray();
            var actualPaths = new HashSet<string>(actual, StringComparer.Ordinal);
            if (actual.Length != package.Files.Count) throw new InvalidDataException("Payload differs from complete file inventory.");
            foreach (var file in package.Files)
            {
                string path = Inside(payload, file.Path);
                if (!actualPaths.Contains(file.Path) || new FileInfo(path).Length != file.Size || WorkshopInventory.Hash(path) != file.Sha256)
                    throw new InvalidDataException("Payload hash/size mismatch: " + file.Path);
            }
            var versions = ReadModVersions(package, payload, false, allowLegacySteamLayout);
            foreach (var migration in package.NestedRootMigrations)
            {
                var info = WorkshopPackageCodec.Object(APIShared.Internal.DependencyFreeJson.Parse(File.ReadAllText(Inside(payload, migration.Target + "/info.json"))));
                if (WorkshopPackageCodec.Text(info, "GUID") != migration.Target.Substring(migration.Target.LastIndexOf('/') + 1))
                    throw new InvalidDataException("A nested migration target must be named after the delivered mod GUID: " + migration.Target);
            }
            package.ModGuids = versions.Keys.OrderBy(g => g, StringComparer.Ordinal).ToList().AsReadOnly();
            package.ModVersions = new System.Collections.ObjectModel.ReadOnlyDictionary<string, Version>(versions);
            string[] maps = Directory.GetFiles(source).Where(f => Path.GetExtension(f).Equals(".map", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (package.Bootstrap == null && maps.Length != 0 || package.Bootstrap != null && (maps.Length != 1 || Path.GetFileName(maps[0]) != package.Bootstrap.MapFile))
                throw new InvalidDataException("Mixed packages require exactly their declared bootstrap map.");
        }

        // Read only hash-verified identities for a preview without a previous receipt.
        internal static IReadOnlyList<string> ReadDeclaredGuids(WorkshopPackage package, string source) =>
            ReadModVersions(package, Inside(source, "Payload"), true).Keys.OrderBy(guid => guid, StringComparer.Ordinal).ToArray();

        private static Dictionary<string, Version> ReadModVersions(WorkshopPackage package, string payload, bool verifyMetadata, bool allowLegacySteamLayout = false)
        {
            var versions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
            var steamPayloads = new HashSet<string>(StringComparer.Ordinal);
            var steamManifests = new List<string>();
            foreach (var file in package.Files.Where(f => Path.GetFileName(f.Path).Equals("info.json", StringComparison.OrdinalIgnoreCase))) {
                string path = MetadataPath(payload, file, verifyMetadata);
                var info = WorkshopPackageCodec.Object(APIShared.Internal.DependencyFreeJson.Parse(File.ReadAllText(path)));
                string guid = WorkshopPackageCodec.Text(info, "GUID");
                WorkshopInventory.CheckGuid(guid);
                AddModVersion(package, versions, guid, WorkshopPackageCodec.Text(info, "Version"));
                string root = string.Join("/", file.Path.Split('/').Take(3));
                bool topLevel = file.Path.Equals(root + "/info.json", StringComparison.Ordinal);
                if (topLevel && info.TryGetValue("APISharedExtractMods", out object extract) &&
                    (!(extract is System.Collections.IList paths) || paths.Count != 0))
                    throw new InvalidDataException("Run Prepare-WorkshopPackage.ps1 on the staging tree to extract opted-in mods: " + file.Path);
                if (info.TryGetValue(SteamAssetPackage.AppsProperty, out object requiredApps) &&
                    (!(requiredApps is System.Collections.IList ids) || ids.Count != 0))
                    steamManifests.Add(file.Path);
                if (info.ContainsKey(SteamAssetPackage.PayloadProperty))
                {
                    if (!topLevel || WorkshopPackageCodec.Version(package.MinimumAPISharedVersion) < new Version(0, 84, 0, 0))
                        throw new InvalidDataException("Steam asset wrappers require a top-level root and APIShared 0.84.0 or later.");
                    string child = Relative(WorkshopPackageCodec.Text(info, SteamAssetPackage.PayloadProperty));
                    string[] parts = child.Split('/');
                    if (parts.Length != 2 || parts[0] != "SteamAssets")
                        throw new InvalidDataException("Invalid Steam asset wrapper payload: " + file.Path);
                    string gatedPath = root + "/" + child;
                    bool packed = child.EndsWith(".semod", StringComparison.OrdinalIgnoreCase) &&
                        package.Files.Any(f => f.Path.Equals(gatedPath, StringComparison.Ordinal));
                    string metadataPath = packed ? gatedPath : gatedPath + "/info.json";
                    var metadata = package.Files.SingleOrDefault(f => f.Path.Equals(metadataPath, StringComparison.Ordinal));
                    if (metadata == null) throw new InvalidDataException("Missing Steam asset payload metadata: " + metadataPath);
                    MetadataPath(payload, metadata, verifyMetadata);
                    var wrapper = SteamAssetPackage.Read(Inside(payload, root), _ => { });
                    if (wrapper == null || wrapper.WrapperGuid != guid)
                        throw new InvalidDataException("Invalid Steam asset wrapper: " + file.Path);
                    if (packed)
                        AddModVersion(package, versions, wrapper.Guid, wrapper.Version);
                    else
                        steamPayloads.Add(metadataPath);
                }
            }
            if (!allowLegacySteamLayout && !steamPayloads.SetEquals(steamManifests))
                throw new InvalidDataException("Run Prepare-WorkshopPackage.ps1 to prepare SteamAppDependencies as an asset wrapper.");
            return versions;
        }

        private static string MetadataPath(string payload, WorkshopFile file, bool verify)
        {
            string path = Inside(payload, file.Path);
            if (verify && (!File.Exists(path) || new FileInfo(path).Length != file.Size || WorkshopInventory.Hash(path) != file.Sha256))
                throw new InvalidDataException("Payload hash/size mismatch: " + file.Path);
            return path;
        }

        private static void AddModVersion(WorkshopPackage package, Dictionary<string, Version> versions, string guid, string version)
        {
            if (guid.Equals("APIShared_Serp", StringComparison.OrdinalIgnoreCase) || guid.Equals("000shcdese", StringComparison.OrdinalIgnoreCase) ||
                versions.ContainsKey(guid) || guid.Equals(package.Bootstrap?.Guid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Reserved or duplicate mod GUID: " + guid);
            versions.Add(guid, WorkshopPackageCodec.Version(version));
        }
    }
}
