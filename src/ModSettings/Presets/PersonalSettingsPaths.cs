using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace APIShared.ModSettings
{
    /// <summary>Resolves user-owned storage independently of the plugin installation directory.</summary>
    internal sealed class PersonalSettingsPaths
    {
        /// <summary>Optional absolute folder that replaces <c>Documents/SHCDE/APIShared</c> for this process.</summary>
        /// <remarks>Launchers set it to keep parallel game copies of one Windows user apart. Unset or
        /// blank keeps the Documents location. A relative value fails instead of falling back.</remarks>
        internal const string RootVariable = "SHCDE_APISHARED_SETTINGS_ROOT";

        // Per-user fallback used when the launcher has no override.
        internal static Func<string, string> TestDocumentsDirectory;
        // Internal fixture seam for the per-user folder candidates, in order of preference.
        internal static Func<IEnumerable<string>> PlatformFolders = DefaultFolders;
        // Each game process chooses one launcher root for both the lobby and the restart journal.
#if API_SHARED_PRESET_TESTS
        internal static Lazy<string> TestLauncherRoot;
#else
        private static readonly Lazy<string> LauncherRoot =
            CaptureLauncherRoot(() => Environment.GetEnvironmentVariable(RootVariable));
#endif

        internal PersonalSettingsPaths(string assemblyPath, string targetGuid)
        {
            string apiShared = OverrideRoot();
            if (apiShared != null)
            {
                StorageRoot = apiShared;
            }
            else
            {
                string documents = TestDocumentsDirectory != null
                    ? TestDocumentsDirectory(assemblyPath)
                    : PlatformFolders().FirstOrDefault(IsUsable);
                if (!IsUsable(documents))
                    throw new IOException("Cannot resolve an absolute per-user directory for APIShared personal settings.");
                StorageRoot = Path.GetFullPath(documents);
                apiShared = Path.Combine(StorageRoot, "SHCDE", "APIShared");
            }
            Root = Path.Combine(apiShared, targetGuid);
            SettingsFile = Path.Combine(Root, "settings.msgpack");
            Presets = Path.Combine(Root, "Presets");
        }

        /// <summary>Outermost folder that personal writes are validated against: Documents, or the override.</summary>
        internal string StorageRoot { get; }
        internal string Root { get; }
        internal string SettingsFile { get; }
        internal string Presets { get; }

        /// <summary>The APIShared personal folder for process-wide data that has no mod GUID.</summary>
        internal static string ApiSharedRoot(Func<string> documents) =>
            OverrideRoot() ?? Path.Combine(documents(), "SHCDE", "APIShared");

        /// <summary>The full override path, or null when <see cref="RootVariable"/> is unset or blank.</summary>
        private static string OverrideRoot()
        {
#if API_SHARED_PRESET_TESTS
            return TestLauncherRoot?.Value;
#else
            return LauncherRoot.Value;
#endif
        }

        internal static Lazy<string> CaptureLauncherRoot(Func<string> readRoot) =>
            new Lazy<string>(() => ResolveLauncherRoot(readRoot()));

        private static string ResolveLauncherRoot(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (!IsFullyQualified(value))
                throw new IOException(RootVariable + " must be an absolute path: " + value);
            return Path.GetFullPath(value);
        }

        private static bool IsUsable(string folder) => !string.IsNullOrWhiteSpace(folder) && Path.IsPathRooted(folder);

        // Path.IsPathRooted also accepts "\folder" and "C:folder", which depend on the current directory.
        private static bool IsFullyQualified(string path)
        {
            if (!Path.IsPathRooted(path)) return false;
            if (Path.DirectorySeparatorChar == '/') return path[0] == '/';
            if (path.Length >= 3 && path[1] == ':') return path[2] == '\\' || path[2] == '/';
            return path.Length >= 2 && (path[0] == '\\' || path[0] == '/') && (path[1] == '\\' || path[1] == '/');
        }

        // Some Wine/Proton prefixes report no Documents folder. The settings then use the
        // next per-user folder in this fixed order, never the game installation, so the
        // chosen location stays the same on every start of that prefix.
        private static IEnumerable<string> DefaultFolders()
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (IsUsable(profile)) yield return Path.Combine(profile, "Documents");
            yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }
    }
}
