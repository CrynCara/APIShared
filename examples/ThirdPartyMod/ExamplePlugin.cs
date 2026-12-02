using System;
using System.Threading;
using APIShared;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using SHCDESE.API;
using SHCDESE.API.LowLevel;

namespace ThirdPartyMod
{
    [BepInPlugin(Guid, "APIShared Example", "1.0.0")]
    [BepInDependency("000shcdese", "2.14.0")]
    [BepInDependency("APIShared_Serp", "0.47.0")]
    public sealed class ExamplePlugin : BaseUnityPlugin
    {
        public const string Guid = "Example.Author.APISharedDemo";
        private static readonly ModApiClient Api = ApiShared.ForMod(Guid);
        private static readonly ExampleSettings Settings = new ExampleSettings();
        private static ManualLogSource log;
        private static SynchronizationContext unityContext;
        private static ConfigEntry<bool> runSpriteProbe;

        private void Awake()
        {
            log = Logger;
            // Awake is a Unity-thread entry point. Retain its persistent context, not
            // a dispatcher MonoBehaviour that SHCDE destroys during startup cleanup.
            unityContext = SynchronizationContext.Current
                ?? throw new InvalidOperationException("A Unity synchronization context is required.");
            // Development opt-in only; an ordinary installation never starts a test run.
            runSpriteProbe = Config.Bind("Automation", "RunSpriteProbeExample", false,
                "Development only: after the next mission starts, log the tile sprite at the origin tile of the local keep and save a screenshot.");
            MissionExample.Register(Api, Log);
            InterceptionExample.Register(Log);
            BuildingTooltipExample.Register(Log);
            TooltipExample.Register(Guid, context => "Example information", context => null, Log);
            SaveDataExample.Register(Guid, Log);
            PaintExample.Register(Guid, (int)Enums.GM.GM_BODY_PIKEMAN, Log);
            LordGraphicVariantExample.Register(Guid, System.IO.Path.GetDirectoryName(Info.Location), Log);
            // Also opts this page into the explicit search catalog and local result navigation.
            APIShared.ModSettings.LobbyModSettingsPresetRegistration.Register(
                this, log, "APIShared Example", Settings, "ScriptExtenderUI/APISharedExample.xaml");
            HudExample.RegisterSideButtons(Api, Log);
            Api.WhenReady(OnReady);
            CrusaderLibrary.Instance.LibraryLoaded += _ => {
                AllyGoodsExample.Register(Guid, Log);
                AiMarketSellExample.Register(Log);
                HealthExample.Register(Log);
            };
        }

        private static void OnReady(ModApiClient client)
        {
            // Readiness does not dispatch to Unity. This also handles late registration
            // from a worker thread; the queued delegate and static runtime retain state.
            unityContext.Post(_ =>
            {
                // WhenReady isolates its callback, not work posted by that callback.
                try
                {
                    PathfindingReplacementExample.Inspect(Log);
                    NativeSiteExample.Inspect(Log);
                    UnitIdentityExample.Register(client, Log);
                    if (client.TryGetUnitHudPresentation(out var hud, out var diagnostic))
                        HudExample.Register(hud, Log);
                    else Log(diagnostic.Reason);
                    if (runSpriteProbe.Value)
                    {
                        try { AutomationExample.Start(client, log, Log); }
                        catch (Exception error) { Log("Sprite probe example could not start: " + error); }
                    }
                }
                catch (Exception error) { Log("HUD example registration failed: " + error); }
            }, null);
        }

        internal static void Log(string message) =>
            log?.LogInfo($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}");
    }
}
