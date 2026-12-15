using BepInEx.Configuration;
using System;

namespace APIShared
{
    // Local startup preferences, deliberately outside mission presets and savegame settings.
    // The immutable startup value is captured before LibraryLoaded. UI edits only persist
    // the next launch's choice: no live hook removal, reinstallation or consumer override.
    internal sealed class StartupFixSettings
    {
        private readonly ConfigFile config;
        private readonly ConfigEntry<bool> regionSearch;
        internal static StartupFixSettings Current { get; private set; }
        internal bool RegionSearchProtectionAtStartup { get; }
        internal bool RegionSearchProtection
        {
            get => regionSearch.Value;
            set
            {
                regionSearch.Value = value;
                config.Save();
            }
        }
        internal bool RestartPending => RegionSearchProtection != RegionSearchProtectionAtStartup;

        internal StartupFixSettings(ConfigFile config)
        {
            this.config = config ?? throw new ArgumentNullException(nameof(config));
            regionSearch = config.Bind("NativeFixes", "EnableRegionSearchCapacityProtection", true,
                "Prevent native region-search buffer overflow with many connections. Keep enabled except when diagnosing faulty mod code. Changes apply after restarting the game.");
            RegionSearchProtectionAtStartup = regionSearch.Value;
        }
        internal static void Initialize(ConfigFile config)
        {
            if (Current == null) Current = new StartupFixSettings(config);
        }
        // Both the plugin and tests use this boundary. A disabled startup never enters
        // the installer, claims no native spans and cannot publish either capacity hook.
        internal void InstallRegionSearchProtection(Action install, Action skipped)
        {
            if (RegionSearchProtectionAtStartup) install();
            else skipped();
        }
    }
}
