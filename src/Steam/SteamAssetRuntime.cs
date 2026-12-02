using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Internal;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using R3;
using SHCDESE.API.Components.ModManager;
using SHCDESE.EventAPI;

namespace APIShared.Steam
{
    // Both initialization routes run on Unity's main thread. The Extender's static
    // Steam publisher survives the startup destruction of the APIShared component.
    internal static class SteamAssetRuntime
    {
        private static readonly SteamClient Steam = new SteamClient();
        private static IDisposable subscription;
        private static ManualLogSource logger;
        private static List<SteamAssetPackage> pending;

        internal static void Initialize(ManualLogSource log)
        {
            logger = log;
            try
            {
                var packages = new List<SteamAssetPackage>();
                foreach (string directory in Directory.GetDirectories(Paths.PluginPath))
                {
                    try
                    {
                        SteamAssetPackage package = SteamAssetPackage.Read(directory, path =>
                            NativeApiLog.Warning(logger, "SteamAppDependencies is inactive in the directly discoverable package [" + path + "]. Install the wrapped version."));
                        if (package != null) packages.Add(package);
                    }
                    catch (Exception ex)
                    {
                        NativeApiLog.Warning(logger, "Steam asset scan rejected [" + directory + "]: " + ex.Message);
                    }
                }

                pending = SteamAssetPackage.SelectRegistered(packages, RegisteredDirectory, WarnInactiveWrapper,
                    guid => NativeApiLog.Warning(logger, "SteamAppDependencies skipped [" + guid + "]: multiple active wrappers declare this payload GUID."));

                // SE offers early Steam initialization before APIShared Awake. Query now if it
                // succeeded, and retry unavailable results only on the ordinary Steam event.
                LoadPending(onSteamInitialized: false);
                if (pending.Count != 0)
                    subscription = SteamworksR3EventHooks.OnSteamworksInitialized.Observable.Subscribe(e =>
                    {
                        if (e.Phase == EventHookPhase.Post) LoadPending(onSteamInitialized: true);
                    });
            }
            catch (Exception ex)
            {
                NativeApiLog.Error(logger, "Steam asset initialization failed: " + ex);
            }
        }

        private static void LoadPending(bool onSteamInitialized)
        {
            if (!UnityMainThreadDispatch.IsMainThread) return;
            var retry = new List<SteamAssetPackage>();
            foreach (SteamAssetPackage package in pending)
            {
                try
                {
                    if (Load(package, onSteamInitialized)) retry.Add(package);
                }
                catch (Exception ex)
                {
                    NativeApiLog.Error(logger, "Steam asset registration failed [" + package.Guid + "]: " + ex);
                }
            }
            pending = retry;
        }

        private static bool Load(SteamAssetPackage package, bool onSteamInitialized)
        {
            var manager = GameAssetModManager.Instance;
            string context = "SteamAppDependencies skipped [" + package.Guid + "]: ";
            if (!package.MatchesRegisteredWrapper(RegisteredDirectory(package.WrapperGuid)))
            {
                WarnInactiveWrapper(package);
                return false;
            }
            if (manager.IsRegistered(package.Guid) || Chainloader.PluginInfos.ContainsKey(package.Guid))
            {
                NativeApiLog.Warning(logger, context + "the payload GUID is already active. Remove the other installation.");
                return false;
            }

            SteamAppAccess access = package.CheckAccess(Steam.GetAppAccess, out uint appId);
            if (access == SteamAppAccess.NotAvailable)
            {
                NativeApiLog.Info(logger, context + "Steam reports no access to app " + appId + ".");
                return false;
            }
            if (access != SteamAppAccess.Available)
            {
                if (!onSteamInitialized)
                {
                    NativeApiLog.Info(logger, "SteamAppDependencies waiting for Steam initialization [" + package.Guid + "].");
                    return true;
                }
                NativeApiLog.Warning(logger, context + "Steam access could not be checked for app " + appId + ". Restart after Steam is available.");
                return false;
            }

            manager.RegisterAssetMod(package.Path);
            if (!manager.TryGetRegisteredDirectory(package.Guid, out string loaded) || !SteamAssetPackage.PathsEqual(loaded, package.Path))
                NativeApiLog.Warning(logger, context + "the Extender did not register the declared payload at " + package.Path + ".");
            else
                NativeApiLog.Info(logger, "SteamAppDependencies registered [" + package.Guid + "] from " + package.Path + ".");
            return false;
        }

        private static string RegisteredDirectory(string guid) =>
            GameAssetModManager.Instance.TryGetRegisteredDirectory(guid, out string directory) ? directory : null;

        private static void WarnInactiveWrapper(SteamAssetPackage package) =>
            NativeApiLog.Warning(logger, "SteamAppDependencies skipped [" + package.Guid + "]: the Extender did not register the declared wrapper at " + package.WrapperPath + ".");
    }
}
