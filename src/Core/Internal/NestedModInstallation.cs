using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Internal
{
    // A snapshot supplied by the caller. This detector only reads loose manifests along loaded DLL paths.
    internal static class NestedModInstallation
    {
        internal static IReadOnlyList<(string Guid, string Name, string Directory)> Find(
            string pluginRoot, IEnumerable<(string Guid, string Name, string DllPath)> plugins,
            IEnumerable<string> registeredGuids)
        {
            string root = Path.GetFullPath(pluginRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = root + Path.DirectorySeparatorChar;
            bool windows = Path.DirectorySeparatorChar == '\\';
            var pathComparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var pathComparer = windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var registered = new HashSet<string>(registeredGuids, StringComparer.OrdinalIgnoreCase);
            var manifests = new Dictionary<string, string>(pathComparer);
            var found = new HashSet<string>(pathComparer);
            var result = new List<(string Guid, string Name, string Directory)>();
            foreach (var plugin in plugins)
            {
                if (string.IsNullOrWhiteSpace(plugin.Guid) || registered.Contains(plugin.Guid) ||
                    string.IsNullOrWhiteSpace(plugin.DllPath) || !Path.IsPathRooted(plugin.DllPath))
                    continue;

                string directory;
                try { directory = Path.GetDirectoryName(Path.GetFullPath(plugin.DllPath)); }
                catch (ArgumentException) { continue; }
                catch (NotSupportedException) { continue; }
                catch (PathTooLongException) { continue; }

                string nestedRoot = null;
                while (directory != null && directory.StartsWith(prefix, pathComparison))
                {
                    if (!manifests.TryGetValue(directory, out string guid))
                        manifests[directory] = guid = ReadGuid(directory);
                    string parent = Path.GetDirectoryName(directory);
                    if (string.Equals(guid, plugin.Guid, StringComparison.OrdinalIgnoreCase))
                    {
                        // A matching manifest at a direct root accounts for DLLs in its subdirectories.
                        // The outermost matching manifest owns the whole mod folder.
                        nestedRoot = string.Equals(parent, root, pathComparison) ? null : directory;
                    }
                    directory = parent;
                }
                if (nestedRoot != null && found.Add(nestedRoot))
                    result.Add((plugin.Guid, string.IsNullOrWhiteSpace(plugin.Name) ? plugin.Guid : plugin.Name, nestedRoot));
            }
            return result.AsReadOnly();
        }

        private static string ReadGuid(string directory)
        {
            try
            {
                string path = Path.Combine(directory, "info.json");
                if (File.Exists(path) &&
                    DependencyFreeJson.Parse(File.ReadAllText(path)) is Dictionary<string, object> fields &&
                    fields.TryGetValue("GUID", out object guid))
                    return guid as string;
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }
}
