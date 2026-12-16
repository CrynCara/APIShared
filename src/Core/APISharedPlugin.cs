using BepInEx;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using System;
using System.IO;

namespace APIShared
{
    /// <summary>BepInEx host for the process-wide APIShared.</summary>
    [BepInDependency(ScriptExtenderGuid, "2.14.0")]
    [BepInDependency("scde.sc2-fog-of-war", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("fixes", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class APISharedPlugin : BaseUnityPlugin
    {
        private const string ScriptExtenderGuid = "000shcdese";
        /// <summary>Stable BepInEx plugin GUID.</summary>
        public const string PluginGuid = "APIShared_Serp";
        /// <summary>Display name of the API plugin.</summary>
        public const string PluginName = "APIShared";
        /// <summary>Current API plugin version.</summary>
        public const string PluginVersion = "0.93.0";

        // Services retain this forwarding logger after startup cleanup (failures via RuntimeHealth; Debug only with diagnostics).
        private BepInEx.Logging.ManualLogSource RuntimeLogger => Internal.DebugLogHelper.ForExternalCode(Logger);

        private void Awake()
        {
            Internal.DebugLogHelper.InitializeDiagnostics(Config, Logger);
            StartupFixSettings.Initialize(Config);
            // Before any mod can install a suspending RedBird detour (deadlock safety net; never throws).
            RedBirdThreadPatchPrelink.EnsureBound(RuntimeLogger);
            ModSettings.ModSettingsApplication.InitializeJournalStorage(RuntimeLogger);
            var migrationLog = RuntimeLogger;
            ModSettings.ModSettingsMigration.ReportProblem = text => NativeApiLog.Error(migrationLog, text);
            Localization.GameLocale.Initialize();
            var localizationLog = RuntimeLogger;
            Localization.UiText.Configure(Localization.GameLocale.Current,
                message => NativeApiLog.Warning(localizationLog, "APIShared localization: " + message));
            Compatibility.FixesWheatStartup.Initialize(RuntimeLogger);
            Workshop.WorkshopCleanupRuntime.Initialize(RuntimeLogger);
            ScriptExtenderFixes.ScriptExtenderFixesRuntime.Initialize(Config, RuntimeLogger);
            ScriptExtenderFixes.LordMediaResolverRuntime.Initialize(RuntimeLogger);
            APIShared.Internal.UnityMainThreadDispatch.InitializeForCurrentThread();
            Steam.SteamAssetRuntime.Initialize(RuntimeLogger);
            try { Units.AiMilitary.AiRaidAdmission.RegisterAgreement(RuntimeLogger); }
            catch (Exception error) { NativeApiLog.Error(RuntimeLogger, "AI raid agreement registration failed: " + error); }
            // A frame-service failure must not prevent independent managed/native publication.
            try { Presentation.UiWorkRuntime.Initialize(RuntimeLogger); }
            catch (Exception error) { NativeApiLog.Error(RuntimeLogger, "Shared Unity work initialization failed: " + error); }
            ScriptExtenderFixes.LobbyMismatchRuntime.Initialize(RuntimeLogger);
            ScriptExtenderFixes.NestedModWarning.Initialize(RuntimeLogger);
            Presentation.BuildingTooltipPresentation.Initialize(RuntimeLogger);
            // Logging only: unit-settled SE subscriptions start with the first consumer registration.
            Units.UnitSettledEvents.Initialize(RuntimeLogger);
            // Logging only: each paint site hooks at its first consumer registration.
            Presentation.PaintEvents.Initialize(RuntimeLogger);
            // Logging only: lord graphic variants register their paints with the first package.
            Presentation.LordGraphicVariantService.Initialize(RuntimeLogger);
            Workshop.WorkshopRuntime.Initialize(this, RuntimeLogger);
            ApiSharedRuntime.ProcessInstance.InitializeManaged(RuntimeLogger);
            Audio.UnitVoiceRuntime.InitializeManaged(RuntimeLogger);
            ModSettings.LobbySettingsReceiveRuntime.Initialize(RuntimeLogger);
            ModSettings.ModSettingsStartLogRuntime.Initialize(RuntimeLogger);
            ModSettings.PersonalSettingsWriteRuntime.Initialize(RuntimeLogger);
            ScriptExtenderFixes.LordScriptDiagnosticsRuntime.Initialize(RuntimeLogger);
            ScriptExtenderFixes.LordMediaRegistrationRuntime.Initialize(RuntimeLogger);
            Presentation.LordMessageRuntime.Initialize(RuntimeLogger);
            // The Script Extender event roots this plugin's native initialization after BepInEx
            // destroys its short-lived manager object. Native process state is never torn down here.
            CrusaderLibrary.Instance.LibraryLoaded += OnLibraryLoaded;
        }

        // Each step is an independent error boundary (ApiSharedRuntime.RunNativeInitialization): a
        // throw is logged and the next step still runs, so one failing service cannot keep the API
        // Pending. The "native API publication" step publishes the terminal state; if it cannot, the
        // boundary publishes Unavailable. WhenReady callbacks therefore always complete.
        private void OnLibraryLoaded(CrusaderLibraryLoadContext context)
        {
            // Startup detours of APIShared and of consumers in this synchronous run skip RedBird's
            // per-patch thread suspension (NativeStartupPatchWindow). Opening never throws.
            NativeStartupPatchWindow.OpenForStartupRun();
            ApiSharedRuntime runtime = ApiSharedRuntime.ProcessInstance;
            string hash = string.Empty;
            try
            {
            runtime.RunNativeInitialization(RuntimeLogger,
                // The Script Extender's unpatched load snapshot, before APIShared's first native patch:
                // every APIShared span is compared with it before it is written (NativeForeignPatchGuard).
                new NativeInitializationStep("native foreign-patch guard", () => NativeForeignPatchGuard.Bind(context.Region, RuntimeLogger)),
                // Binds the image for site registrations before any APIShared or consumer hook claims it.
                new NativeInitializationStep("native site registry", () => runtime.NativeOwnership.BindModule(
                    context.ModuleHandle.ToInt64(), context.Memory.Length, new ProcessNativeMemory().ReadByte)),
                new NativeInitializationStep("stable packet carrier", Networking.StablePacketRuntime.Initialize),
                // MainHUD loads before a consumer may request the on-demand repair capability.
                new NativeInitializationStep("repair tooltip binding", () => GameXAMLManagerAPI.Instance.RegisterBinding(
                    "APISharedRepairExtrasHost", runtime.RepairTooltip), runtime.FaultBuildingRepair),
                new NativeInitializationStep("building tooltip bindings", Presentation.BuildingTooltipPresentation.Bind),
                new NativeInitializationStep("APIShared Mod Options", () => Workshop.WorkshopOptionsViewModel.Register(this)),
                new NativeInitializationStep("Extender archive contexts", () => ScriptExtenderFixes.SaveContextRuntime.InitializeManaged(RuntimeLogger)),
                new NativeInitializationStep("Extender move failure context", () => ScriptExtenderFixes.MoveCommandFailureRuntime.Initialize(RuntimeLogger)),
                new NativeInitializationStep("savegame settings handler", () => SavegameModSettings.Initialize(RuntimeLogger)),
                new NativeInitializationStep("map record readiness", () => MapRecordLoadCoordinator.Initialize(RuntimeLogger)),
                new NativeInitializationStep("Extender lobby start packets", () => ScriptExtenderFixes.LobbyStartPacketRuntime.Initialize(RuntimeLogger)),
                new NativeInitializationStep("savegame load dialog", () => Savegames.SaveLoadDialogEvents.Initialize(Config, RuntimeLogger)),
                new NativeInitializationStep("multiplayer map lookup", () => Maps.MultiplayerMapLookup.Initialize(RuntimeLogger)),
                new NativeInitializationStep("lobby system messages", () => Lobby.LobbyChatPresentation.Initialize(RuntimeLogger)),
                new NativeInitializationStep("lobby launch status", () => Lobby.LobbyLaunchStatus.Initialize(RuntimeLogger)),
                // An unreadable CrusaderDE.dll leaves the hash empty, so hash-bound services report it unsupported.
                new NativeInitializationStep("CrusaderDE.dll hash", () => hash = ComputeInstalledHash()),
                new NativeInitializationStep("Vanilla AutoTrade option", () => Economy.AutoTrade.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("map filename policy", () => Maps.MapLoadPolicy.Initialize(hash, RuntimeLogger)),
                new NativeInitializationStep("typed construction costs", () => Buildings.ConstructionCosts.Initialize(context.ModuleHandle, context.Memory, hash, RuntimeLogger)),
                new NativeInitializationStep("effective placement arguments", () => Buildings.PlacementValidationRuntime.Initialize(RuntimeLogger)),
                new NativeInitializationStep("AI building access exemptions", () =>
                {
                    Buildings.AiBuildingAccessNativeRuntime.Initialize(context, hash, RuntimeLogger);
                    Buildings.AiBuildingAccessExemptions.SubscribeNativeRecheck();
                }),
                new NativeInitializationStep("quarry pile placement", () => Buildings.QuarryPilePlacement.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("path-component refresh", () => Pathfinding.PathComponentRefresh.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("shared player command entries", () => Units.NativePlayerCommands.Initialize(context, hash)),
                new NativeInitializationStep("shared route build entries", () => Pathfinding.NativeRouteBuilds.Initialize(context, hash)),
                new NativeInitializationStep("gate topology entries", () => Pathfinding.NativeGateTopology.Initialize(context, hash)),
                new NativeInitializationStep("ladder lifecycle entries", () => Pathfinding.NativeLadderLifecycle.Initialize(context, hash)),
                new NativeInitializationStep("rally placement context", () => Units.RallyPointPlacement.Initialize(context, hash)),
                new NativeInitializationStep("tile-refresh observations", () => Pathfinding.TileRefreshNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("region-search capacity protection", () => StartupFixSettings.Current.InstallRegionSearchProtection(
                    () => Pathfinding.RegionSearchCapacityNative.Initialize(context, hash, RuntimeLogger),
                    () => NativeApiLog.Info(RuntimeLogger, "Region-search capacity protection disabled by startup configuration; Vanilla search retained until restart."))),
                new NativeInitializationStep("path-component result transformations", () => Pathfinding.PclReachabilityNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("ground portal queries", () => Pathfinding.GroundPortalNative.Initialize(context, hash)),
                new NativeInitializationStep("dry ladder continuations", () => Pathfinding.GroundPortalMixedNative.Initialize(context, hash)),
                new NativeInitializationStep("human construction transactions", () => Buildings.HumanConstructionRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("Vanilla Lord message references", () => Presentation.VanillaLordMessages.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("Lord message presentation protocol", () => Presentation.LordMessageRuntime.InitializeNative(hash)),
                new NativeInitializationStep("worker production world safety", () => Economy.WorkerProductionWorldSafety.Initialize(RuntimeLogger)),
                new NativeInitializationStep("worker production yield context", () => Economy.WorkerProductionYieldContext.InitializeManaged(RuntimeLogger)),
                new NativeInitializationStep("native Chore issuer context and submission", () =>
                    Networking.NativeChoreRuntime.InitializeSubmission(context, hash, RuntimeLogger)),
                new NativeInitializationStep("shared player-view identity", () =>
                    PlayerViewIdentityRuntime.Instance.Initialize(context, hash, RuntimeLogger)),
                // Required simulation records use the same protected52B0 owner even when
                // the optional production-state cohort cannot initialize.
                new NativeInitializationStep("atomic simulation saves", () =>
                    Economy.WorkerProductionCriticalSaveRuntime.Initialize(context, hash, RuntimeLogger)),
                // Validation only: the input hooks are installed on a consumer's registration.
                new NativeInitializationStep("spectator input control", () =>
                    PlayerControl.ControlInputNative.Prepare(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native Chore dispatch scope", () =>
                    Networking.NativeChoreRuntime.InitializeDispatch(RuntimeLogger)),
                new NativeInitializationStep("native field knowledge", () => NativeKnowledge.NativeFieldReader.InitializeCurrent(hash)),
                new NativeInitializationStep("synchronized save context", () => ScriptExtenderFixes.SynchronizedSaveRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("atomic save route support", () => Savegames.PreCaptureSaveSupport.ReportStartup(RuntimeLogger)),
                new NativeInitializationStep("pathfinding tables", () => ScriptExtenderReplacements.PathfindingTables.Initialize(
                    context.ModuleHandle, context.Memory.Length, hash, RuntimeLogger)),
                new NativeInitializationStep("group-move exclusion mark", () => Commands.GroupMoveExclusion.Initialize(hash, RuntimeLogger)),
                new NativeInitializationStep("Assassin path", () => AssassinPathAPI.Initialize(
                    context.ModuleHandle, context.Memory, context.Region, hash, RuntimeLogger)),
                new NativeInitializationStep("Assassin attack control", () => AssassinAttackControlAPI.Initialize(
                    context.ModuleHandle, context.Region, hash, RuntimeLogger)),
                new NativeInitializationStep("visible map rendering", () => Presentation.VisibleMapRenderEvents.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("radar presentation", () => Presentation.RadarPresentation.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("mapper selection camera", () => Presentation.MapperSelectionCameraEvents.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("worker production bonus", () => Economy.WorkerProductionBonusNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("worker production output roles", () => Economy.WorkerProductionOutputNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("market prices", () => Economy.MarketPriceNativeRuntime.Initialize(
                    context.ModuleHandle, context.Region, hash, RuntimeLogger)),
                new NativeInitializationStep("AI sell policies", () => Economy.AiMarketSellNativeRuntime.Initialize(
                    context.ModuleHandle, context.Region, context.Memory, hash, RuntimeLogger)),
                new NativeInitializationStep("AI market entry observations", () => Economy.AiMarketNativeRuntime.Initialize(
                    context.ModuleHandle, context.Region, hash, RuntimeLogger)),
                new NativeInitializationStep("ally goods transfers", () => Economy.AllyTransfersNative.Initialize(
                    context.ModuleHandle, context.Region, context.Memory, hash, RuntimeLogger)),
                new NativeInitializationStep("plague heights", () => PlagueHeightService.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("audio unit context", () => Audio.SoundRuntime.InitializeNative(
                    context, RuntimeLogger, runtime.NativeOwnership, hash)),
                new NativeInitializationStep("unit speech context", () => Audio.UnitVoiceNativeRuntime.Initialize(
                    context, RuntimeLogger, runtime.NativeOwnership, hash)),
                new NativeInitializationStep("rounded fear popularity", () => Economy.FearPopularityRuntime.Initialize(hash, RuntimeLogger)),
                new NativeInitializationStep("enemy building proximity", () => Buildings.EnemyProximityPolicies.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native peace-time state", () => Simulation.PeaceTimeState.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("attack target rules", () => Units.AttackTargetRuleNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit orders", () => Units.UnitOrderNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("effective unit-move Original owner", () => Units.AiMilitary.Orders.AiMilitaryOrderBroker.InitializeUnitMove(RuntimeLogger, hash)),
                new NativeInitializationStep("military AI assignment", () =>
                    Units.AiMilitary.AiMilitaryService.Instance.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("melee attack point observation", () =>
                    Units.AiMilitary.Native.MeleeAttackPointNative.Configure(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit variant values", () => Units.UnitVariantValuesRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit variant speed", () => Units.UnitVariantSpeedNative.Install(context, hash, RuntimeLogger)),
                new NativeInitializationStep("worker production state", () => Economy.WorkerProductionStateRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native API publication", () => runtime.Initialize(
                    context.ModuleHandle.ToInt64(),
                    context.Memory,
                    hash,
                    new ProcessNativeMemory(),
                    RuntimeLogger,
                    nativeRegion: context.Region,
                    installAivBuildStep: true)),
                // Needs the mission lifecycle published above; later APIShared spans are watched as they publish.
                new NativeInitializationStep("AI raid admission", () =>
                {
                    Units.AiMilitary.Native.AiRaidAdmissionNative.Initialize(context, hash, RuntimeLogger);
                    Units.AiMilitary.AiRaidAdmission.BindLifecycle();
                }),
                new NativeInitializationStep("native foreign-patch recheck", () => NativeForeignPatchGuard.SubscribeRecheck(RuntimeLogger)),
                new NativeInitializationStep("native notification identity", () => Presentation.NotificationNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native simulation ticks", () => Simulation.SimulationTickEvents.Initialize(context, RuntimeLogger)),
                // Needs mission lifecycle and simulation ticks for its per-slot table.
                new NativeInitializationStep("unit variant lord files", () => Units.UnitVariantLordFiles.Initialize(context, hash, RuntimeLogger)), // after the simulation tick source (AI recruitment scan)
                new NativeInitializationStep("unit variant attack range", () => Units.UnitVariantRangeNative.Install(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit variant pathfinding", () => Units.UnitVariantPathNative.Install(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit variant AI recruitment", () => Units.UnitVariantRecruitNative.Install(context, hash, RuntimeLogger)),
                new NativeInitializationStep("unit variant European parade target", () => Units.UnitVariantRecruitSpawnNative.Install(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native storage context", () => Economy.NativeStorageNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                // Validation only; the three ration spans are written on the first food registration.
                new NativeInitializationStep("registered ration foods", () =>
                {
                    Economy.FoodRationsRuntime.Initialize(RuntimeLogger);
                    Economy.FoodRationsNativeRuntime.Initialize(context, hash, RuntimeLogger);
                }),
                // Validates and retains BD490 only; the first stockpile registration installs it.
                new NativeInitializationStep("native stockpile context", () => Economy.NativeStockpileNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("native custom-goods wallet", () => Economy.GoodsWalletNative.Initialize(hash, RuntimeLogger)),
                new NativeInitializationStep("shared health initialization", () => Health.HealthRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("production goods receipts", () => Economy.ProductionGoodsReceived.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("weapon workshops", () => Economy.WeaponProductionRuntime.Initialize(context, hash, RuntimeLogger)),
                // Closes on the first mission; inline stubs installed on a consumer's first registration need it.
                new NativeInitializationStep("native inline patch window", () => NativeInlinePatchWindow.Initialize(RuntimeLogger)),
                // Native records at the Hunter query entry and corpse arrival, then the Extender Hunter event id
                // correction (subscribes before every consumer), then huntable prey, all before the production
                // admission owner, which freezes and activates the huntable-prey catalog.
                new NativeInitializationStep("hunter native sites", () => Wildlife.HunterNativeSites.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("hunter event ids", () => ScriptExtenderFixes.HunterEventIdentityRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("huntable prey", () => Wildlife.HuntablePreyRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("herds", () => Wildlife.HerdRuntime.Initialize(context, hash, RuntimeLogger)),
                // Validation only; their inline stubs install on a consumer's first registration (patch window).
                new NativeInitializationStep("chicken population", () => Wildlife.ChickenPopulationRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("build-menu availability", () => Buildings.BuildMenuAvailabilityRuntime.Initialize(context, hash, RuntimeLogger)),
                // Validation only: the sight calls install nothing, the building dispatch hook installs on a
                // consumer's first registration inside the native inline patch window.
                new NativeInitializationStep("line of sight", () => Sight.LineOfSightNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("sight-blocking buildings", () => Sight.SightBlockingBuildingsNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("terrain cell edits", () => WorldMutations.TerrainCellEditNative.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("worker production admission", () => Economy.WorkerProductionRuntime.Initialize(RuntimeLogger)),
                new NativeInitializationStep("multiplayer simulation capability agreement", () => Multiplayer.SimulationAgreement.Initialize(RuntimeLogger)),
                new NativeInitializationStep("multiplayer packet route agreement", () =>
                    Networking.PacketRouteAgreement.Initialize(RuntimeLogger, Networking.StablePacketRuntime.CaptureAgreementKeys)),
                new NativeInitializationStep("multiplayer resync lifecycle", () => Multiplayer.MultiplayerResyncNativeRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("popularity display", () => ScriptExtenderFixes.PopularityDisplayRuntime.Initialize(hash, RuntimeLogger)),
                new NativeInitializationStep("popularity world popup", () => ScriptExtenderFixes.PopularityWorldPopupRuntime.Initialize(hash, RuntimeLogger)),
                // Managed SE correction; after the Extender has applied its managed detours.
                new NativeInitializationStep("interpolate event reuse", () => ScriptExtenderFixes.InterpolateEventReuseRuntime.Initialize(Config, RuntimeLogger)),
                new NativeInitializationStep("lobby preset sharing", () => ModSettings.PresetShareService.Initialize(RuntimeLogger)),
                new NativeInitializationStep("multiplayer resync data channel", () => Multiplayer.MultiplayerResyncDataRuntime.Initialize(RuntimeLogger)),
                new NativeInitializationStep("AI military resync", () => Units.AiMilitary.AiMilitaryService.Instance.RegisterResync()),
                new NativeInitializationStep("human construction payment resync", () => Buildings.HumanConstructionCosts.RegisterResync()),
                new NativeInitializationStep("unit identity resync", () => Units.UnitIdentityRuntime.Instance.RegisterResync()),
                new NativeInitializationStep("market price resync", () => Economy.MarketPriceModifiers.RegisterResync()),
                new NativeInitializationStep("AutoTrade permission resync", () => Economy.AutoTrade.RegisterResync()),
                new NativeInitializationStep("private storage resync", () => Economy.NativeStorageRuntime.Instance.RegisterResync()),
                new NativeInitializationStep("effective world-mutation observations", () => WorldMutations.WorldMutationRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("building variants", () =>
                {
                    Buildings.Variants.BuildingVariants.Initialize();
                    Buildings.Variants.BuildingVariants.EnsureRuntime();
                }),
                // Needs the building variant registry; one planner for building variants named in AI lord files.
                new NativeInitializationStep("building variants in lord files", () => Buildings.Variants.BuildingVariantLordFiles.Initialize(RuntimeLogger)),
                new NativeInitializationStep("effective unit-move observations", () => Units.UnitMoveRuntime.Initialize(context, hash, RuntimeLogger)),
                new NativeInitializationStep("shared unit relocation metadata", () => Units.UnitRelocationRuntime.Initialize(context, hash, RuntimeLogger)),
                // One summary of registrations and refusals after this frame's startup handlers.
                new NativeInitializationStep("native site report", () =>
                    NativeSites.NativeSiteRegistry.ScheduleStartupReport(RuntimeLogger)));
            }
            finally { NativeStartupPatchWindow.EndApiSharedHandler(); }
        }

        private static string ComputeInstalledHash()
        {
            string path = Path.Combine(
                Paths.GameRootPath,
                "Stronghold Crusader Definitive Edition_Data",
                "Plugins",
                "x86_64",
                "CrusaderDE.dll");
            using (FileStream stream = File.OpenRead(path))
                return Sha256Hex.Of(stream);
        }
    }
}
