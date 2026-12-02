using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using APIShared.Internal;
using APIShared.Workshop;
using ICSharpCode.SharpZipLib.Zip;

namespace APIShared.Steam
{
    // The top-level directory is a neutral SE mod. Its child never participates in stock discovery.
    internal sealed class SteamAssetPackage
    {
        internal const string PayloadProperty = "APISharedSteamAssets";
        internal const string AppsProperty = "SteamAppDependencies";
        private const long MaximumManifestSize = 1024 * 1024;

        private SteamAssetPackage(string wrapperGuid, string wrapperPath, string guid, string version, string path, uint[] appIds)
        {
            WrapperGuid = wrapperGuid;
            WrapperPath = wrapperPath;
            Guid = guid;
            Version = version;
            Path = path;
            AppIds = appIds;
        }

        internal string WrapperGuid { get; }
        internal string WrapperPath { get; }
        internal string Guid { get; }
        internal string Version { get; }
        internal string Path { get; }
        private uint[] AppIds { get; }

        internal static SteamAssetPackage Read(string wrapper, Action<string> warnLegacy)
        {
            string info = System.IO.Path.Combine(wrapper, "info.json");
            if (!File.Exists(info) || (File.GetAttributes(wrapper) & FileAttributes.ReparsePoint) != 0)
                return null;

            string json = ReadFile(info);
            if (!DependencyFreeJson.TryReadTopLevelProperty(json, PayloadProperty, out object marker))
            {
                if (DependencyFreeJson.TryReadTopLevelProperty(json, AppsProperty, out object apps) &&
                    (!(apps is List<object> ids) || ids.Count != 0))
                    warnLegacy(wrapper);
                return null;
            }

            var outer = ReadClientAsset(json);
            string outerGuid = ReadGuid(outer);
            if (outer.ContainsKey(AppsProperty))
                throw new InvalidDataException(AppsProperty + " belongs in the nested asset manifest.");
            if (!(marker is string relative) || !relative.StartsWith("SteamAssets/", StringComparison.Ordinal) || relative.Count(c => c == '/') != 1)
                throw new InvalidDataException(PayloadProperty + " must identify a direct child of SteamAssets/.");

            foreach (string entry in Directory.EnumerateFileSystemEntries(wrapper))
            {
                WorkshopPaths.CheckLinks(entry);
                string name = System.IO.Path.GetFileName(entry);
                bool directory = Directory.Exists(entry);
                if (directory ? name != "SteamAssets" : IsAssembly(name))
                    throw new InvalidDataException("The Steam asset wrapper may only contain passive files and the SteamAssets directory.");
            }

            string path = WorkshopPaths.Inside(wrapper, relative);
            string[] children = Directory.GetFileSystemEntries(System.IO.Path.GetDirectoryName(path));
            if (children.Length != 1 || !PathsEqual(children[0], path))
                throw new InvalidDataException("SteamAssets must contain only the declared payload.");

            bool archive = !Directory.Exists(path) && System.IO.Path.GetExtension(path).Equals(".semod", StringComparison.OrdinalIgnoreCase);
            var inner = ReadClientAsset(archive ? ReadArchive(path) : ReadDirectory(path));
            string guid = ReadGuid(inner);
            if (guid.Equals(outerGuid, StringComparison.OrdinalIgnoreCase) ||
                !PathsEqual(path, System.IO.Path.Combine(wrapper, "SteamAssets", guid + (archive ? ".semod" : string.Empty))))
                throw new InvalidDataException("The nested payload must have its own GUID matching its directory or archive basename.");
            if (inner.ContainsKey(PayloadProperty))
                throw new InvalidDataException("Steam asset wrappers cannot be nested.");

            if (!inner.TryGetValue(AppsProperty, out object declaration) || !(declaration is List<object> entries) || entries.Count == 0)
                throw new InvalidDataException(AppsProperty + " must be a nonempty array of Steam app IDs in the nested manifest.");
            var seen = new HashSet<uint>();
            var idsToCheck = new List<uint>();
            foreach (object entry in entries)
            {
                long id = entry is int small ? small : entry is long wide ? wide : 0;
                if (id <= 0 || id > uint.MaxValue)
                    throw new InvalidDataException(AppsProperty + " requires positive integer Steam app IDs in the UInt32 range.");
                if (seen.Add((uint)id)) idsToCheck.Add((uint)id);
            }
            return new SteamAssetPackage(outerGuid, wrapper, guid, WorkshopPackageCodec.Text(inner, "Version"), path, idsToCheck.ToArray());
        }

        internal static List<SteamAssetPackage> SelectRegistered(
            IEnumerable<SteamAssetPackage> candidates, Func<string, string> registeredDirectory,
            Action<SteamAssetPackage> inactive, Action<string> ambiguous)
        {
            // The Extender has already selected one physical copy of each wrapper GUID.
            var registered = new List<SteamAssetPackage>();
            foreach (SteamAssetPackage candidate in candidates)
            {
                if (candidate.MatchesRegisteredWrapper(registeredDirectory(candidate.WrapperGuid))) registered.Add(candidate);
                else inactive(candidate);
            }

            var result = new List<SteamAssetPackage>();
            foreach (var group in registered.GroupBy(package => package.Guid, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                if (group.Count() == 1) result.Add(group.First());
                else ambiguous(group.Key);
            }
            return result;
        }

        internal bool MatchesRegisteredWrapper(string directory) =>
            !string.IsNullOrEmpty(directory) && PathsEqual(directory, WrapperPath);

        internal SteamAppAccess CheckAccess(Func<uint, SteamAppAccess> query, out uint appId)
        {
            appId = 0;
            foreach (uint id in AppIds)
            {
                SteamAppAccess access = query(id);
                if (access != SteamAppAccess.Available)
                {
                    appId = id;
                    return access;
                }
            }
            return SteamAppAccess.Available;
        }

        internal static bool PathsEqual(string left, string right) =>
            string.Equals(System.IO.Path.GetFullPath(left), System.IO.Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

        private static Dictionary<string, object> ReadClientAsset(string json)
        {
            if (!(DependencyFreeJson.Parse(json) is Dictionary<string, object> manifest) ||
                !IsDefaultMode(manifest, "Manifest") || !IsDefaultMode(manifest, "NetworkMode"))
                throw new InvalidDataException("Steam app gating requires a client-side asset mod.");
            WorkshopPackageCodec.Text(manifest, "Version");
            return manifest;
        }

        private static bool IsDefaultMode(Dictionary<string, object> manifest, string property) =>
            !manifest.TryGetValue(property, out object mode) || mode is int number && number == 0;

        private static string ReadGuid(Dictionary<string, object> manifest)
        {
            string guid = manifest.TryGetValue("GUID", out object value) ? value as string : null;
            WorkshopInventory.CheckGuid(guid);
            if (guid.Equals("000shcdese", StringComparison.OrdinalIgnoreCase) || guid.Equals("APIShared_Serp", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Reserved Steam asset GUID: " + guid);
            return guid;
        }

        private static string ReadDirectory(string path)
        {
            string info = System.IO.Path.Combine(path, "info.json");
            foreach (string file in WorkshopPaths.Enumerate(path))
                if (IsAssembly(file)) throw new InvalidDataException("Steam asset payloads cannot contain DLLs.");
            return ReadFile(info);
        }

        private static string ReadArchive(string path)
        {
            using (var archive = new ZipFile(path))
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ZipEntry info = null;
                foreach (ZipEntry entry in archive)
                {
                    string name = WorkshopPaths.Relative(entry.Name.TrimEnd('/'));
                    if (!paths.Add(name) || entry.IsCrypted || ((entry.ExternalFileAttributes >> 16) & 0xF000) == 0xA000 || IsAssembly(name))
                        throw new InvalidDataException("Duplicate, linked, encrypted or executable Steam asset archive entry: " + name);
                    if (entry.IsFile && name.Equals("info.json", StringComparison.OrdinalIgnoreCase)) info = entry;
                }
                if (info == null) throw new InvalidDataException("No root info.json in Steam asset archive.");
                using (Stream manifest = archive.GetInputStream(info)) return ReadManifest(manifest, info.Size);
            }
        }

        private static bool IsAssembly(string name) =>
            System.IO.Path.GetExtension(name).Equals(".dll", StringComparison.OrdinalIgnoreCase);

        private static string ReadFile(string path)
        {
            WorkshopPaths.CheckLinks(path);
            using (FileStream stream = File.OpenRead(path)) return ReadManifest(stream, stream.Length);
        }

        private static string ReadManifest(Stream stream, long length)
        {
            if (length < 0 || length > MaximumManifestSize) throw new InvalidDataException("Steam asset manifest is too large.");
            var text = new char[checked((int)length + 1)];
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
            {
                int count = reader.ReadBlock(text, 0, text.Length);
                if (count > length) throw new InvalidDataException("Steam asset manifest exceeds its declared size.");
                return new string(text, 0, count);
            }
        }
    }
}
