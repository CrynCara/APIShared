using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using APIShared.Internal;
using CrusaderDE;
using Noesis;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Extensions;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using Path = System.IO.Path;

namespace APIShared.Automation
{
    public sealed partial class AutomationRun
    {
        /// <summary>Starts a local Skirmish with the selected map and additional built-in opponents.</summary>
        /// <remarks>Use an unbound step from the main menu. A basename must match exactly one lobby row.
        /// Opponents use the native one-based AILords enum, translated to Vanilla's zero-based lobby types.
        /// Optional peace time requires the game to offer and retain it. Briefing and ticks are separate.</remarks>
        public IEnumerable<AutomationWait> StartSkirmish(string map, IEnumerable<AILords> opponents,
            int? peaceTimeMinutes = null)
            => StartSkirmish(map, opponents, peaceTimeMinutes, null);

        /// <summary>Starts a local Skirmish with an optional synchronous preparation immediately before launch.</summary>
        /// <remarks>Retains the three-argument overload's validation, mission and wait contracts. BeforeLaunch runs
        /// exactly once on Unity after map/opponent/optional peace-time preparation, before the final live lobby
        /// identity and selected-map checks and ordinary Play command. It may prepare the consumer's test world,
        /// but must not block, yield, launch a mission itself or retain transient game pointers. An exception prevents
        /// Play and fails the automation step. Null performs no additional preparation. There is no callback replay
        /// or new hook; native time and fresh PlayState still need their separate checks.</remarks>
        public IEnumerable<AutomationWait> StartSkirmish(string map, IEnumerable<AILords> opponents,
            int? peaceTimeMinutes, Action beforeLaunch)
            => StartSkirmish(map, opponents, peaceTimeMinutes, beforeLaunch, false);

        /// <summary>Starts a local Skirmish, optionally in Vanilla's spectator mode without a human player.</summary>
        /// <remarks>With <paramref name="spectator"/> false this is exactly the four-argument overload. With true,
        /// the SDK waits for the lobby's human player row and presses its own "EnableSpectatorMode" option, before the map
        /// and opponents are chosen (the order of the game's UI). That removes the human row and sets Vanilla's
        /// spectator flag; the step fails with a reason if a human row remains or the flag is not set. Every later
        /// lobby check, including the final revalidation before Play, then expects the same room with no human row
        /// and the flag still set. After the managed start the step waits for the first fresh PlayState and fails
        /// unless it reports spectator mode. Opponents, peace time and beforeLaunch behave as in the other overloads.</remarks>
        public IEnumerable<AutomationWait> StartSkirmish(string map, IEnumerable<AILords> opponents,
            int? peaceTimeMinutes, Action beforeLaunch, bool spectator)
            => StartSkirmishCore(map, opponents, peaceTimeMinutes, beforeLaunch, spectator, null);

        /// <summary>Starts a local Skirmish with explicit participants, map placements and game rules.</summary>
        /// <remarks>Use an unbound step from the main menu. The request is captured when enumerated.
        /// Missing or ambiguous assets and unavailable placements fail before Play. Configured lobby values
        /// are rechecked after BeforeLaunch. Briefing and tick progress are separate.</remarks>
        public IEnumerable<AutomationWait> StartSkirmish(SkirmishStartOptions options)
        {
            var plan = new SkirmishSetupPlan(options);
            foreach (var wait in StartSkirmishCore(plan.Map, null, plan.PeaceTimeMinutes,
                plan.BeforeLaunch, plan.Spectator, plan)) yield return wait;
        }

        private IEnumerable<AutomationWait> StartSkirmishCore(string map, IEnumerable<AILords> opponents,
            int? peaceTimeMinutes, Action beforeLaunch, bool spectator, SkirmishSetupPlan plan)
        {
            if (string.IsNullOrWhiteSpace(map)) throw new ArgumentException("A map is required.", nameof(map));
            if (peaceTimeMinutes < 0) throw new ArgumentOutOfRangeException(nameof(peaceTimeMinutes));
            var lords = plan == null ? (opponents ?? throw new ArgumentNullException(nameof(opponents))).ToArray()
                : Array.Empty<AILords>();
            if (plan == null && (lords.Length == 0 || lords.Any(lord => !SkirmishSetupRules.IsBuiltIn(lord))))
                throw new ArgumentException("Provide one or more built-in AI lords.", nameof(opponents));

            yield return AutomationWait.Until("ready main menu", MainMenuReady);
            long before = CurrentMission?.SessionId ?? 0;
            MainViewModel.Instance.ButtonMainMenuFunction("Custom");
            yield return AutomationWait.Until("local Skirmish lobby and map list", () =>
                LocalLobby(false)?.FindName("MapList") is ListView list && list.ItemsSource != null);
            var lobby = LocalLobby(false);
            var room = lobby.currentLobby;
            if (spectator)
            {
                // Vanilla's option kicks the human found through playerRows; before the rows exist it kicks nobody.
                yield return AutomationWait.Until("lobby human row for spectator mode", () =>
                    SpectatorHumanRowReady(RequireLobby(room, false)));
                EnterSpectatorMode(lobby, ready => ready.ButtonClicked("EnableSpectatorMode"),
                    () => LocalLobby(true) is FRONT_Multiplayer ready && ReferenceEquals(ready.currentLobby, room) ? ready : null,
                    SpectatorLobbyFailure);
            }
            var maps = (ListView)lobby.FindName("MapList");
            bool byName = string.Equals(Path.GetFileName(map), map, StringComparison.Ordinal);
            string match = byName ? map : Path.GetFullPath(map);
            var matches = ((IEnumerable)maps.ItemsSource).OfType<FileRow>().Where(row =>
                !string.IsNullOrEmpty(row.fileHeader?.filePath) && string.Equals(byName
                    ? Path.GetFileName(row.fileHeader.filePath) : Path.GetFullPath(row.fileHeader.filePath),
                    match, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("Expected one lobby map for " + map + ", found " + matches.Length + ".");
            var selected = matches[0];
            string path = Path.GetFullPath(selected.fileHeader.filePath);
            maps.SelectedItem = selected;
            yield return AutomationWait.Until("Vanilla map selection", () =>
                string.Equals(LobbySelectedMapHeader.Read(RequireLobby(room, spectator))?.filePath,
                    selected.fileHeader.filePath, StringComparison.OrdinalIgnoreCase));

            SkirmishLobbySetup requested = null;
            if (plan != null)
            {
                if (peaceTimeMinutes.HasValue && Simulation.PeaceTimeState.Diagnostic.State != NativeCapabilityState.Available)
                    throw new InvalidOperationException("Cannot verify Skirmish peace time: " + Simulation.PeaceTimeState.Diagnostic.Reason);
                requested = new SkirmishLobbySetup(plan, selected.fileHeader);
                foreach (var wait in requested.AddOpponents(() => RequireLobby(room, spectator))) yield return wait;
                requested.Apply(RequireLobby(room, spectator));
            }
            foreach (var lord in lords)
            {
                int type = SkirmishLobbyLordType(lord);
                int count = CountLord(RequireLobby(room, spectator), type);
                lobby.SkirmishAIAddClick(type.ToString(CultureInfo.InvariantCulture));
                yield return AutomationWait.Until("opponent added: " + lord, () =>
                    CountLord(RequireLobby(room, spectator), type) == count + 1);
            }

            if (plan == null && peaceTimeMinutes.HasValue)
            {
                RequireLobby(room, spectator).ButtonClicked("Setup");
                yield return AutomationWait.Until("Skirmish setup", () => {
                    RequireLobby(room, spectator);
                    return MainViewModel.Instance.Show_MPSettings && FRONT_Multiplayer_Setup.Instance != null &&
                        FRONT_Multiplayer_Setup.Instance.RefMP_Settings_Peacetime_Slider != null;
                });
                if (!MainViewModel.Instance.Show_MPPeacetime)
                    throw new InvalidOperationException(PeaceTimeNotOffered(spectator));
                var slider = FRONT_Multiplayer_Setup.Instance.RefMP_Settings_Peacetime_Slider;
                slider.Value = peaceTimeMinutes.Value;
                if (slider.Value != peaceTimeMinutes.Value)
                    throw new InvalidOperationException("The requested peace time is outside the lobby range.");
                RequireLobby(room, spectator).ButtonClicked("ApplySettings");
                yield return AutomationWait.Until("Skirmish settings applied", () => {
                    RequireLobby(room, spectator);
                    return !MainViewModel.Instance.Show_MPSettings;
                });
            }

            CommitSkirmishLaunch(beforeLaunch, () => {
                var ready = RequireLobby(room, spectator);
                string livePath = LobbySelectedMapHeader.Read(ready)?.filePath;
                if (string.IsNullOrWhiteSpace(livePath) || !string.Equals(Path.GetFullPath(livePath),
                    path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The selected Skirmish map changed before launch.");
                requested?.Verify(ready);
                return ready;
            }, ready => ready.ButtonClicked("Play"));
            yield return AutomationWait.Until("managed local Skirmish start: " + path, () => MatchStart(before, path, false));
            if (spectator)
            {
                var mission = CurrentMission;
                yield return WaitForPlayState(mission);
                RequireMission(mission);
                RequireSpectatorStart(GameData.Instance?.lastGameState?.spectatorMode);
            }
            if (peaceTimeMinutes.HasValue && (peaceTimeMinutes.Value > 0 || plan != null))
            {
                var mission = CurrentMission;
                yield return WaitForPlayState(mission);
                bool expectedPeace = peaceTimeMinutes.Value > 0;
                object engine = plan == null ? null :
                    EngineMonitor.Current ?? throw new InvalidOperationException("Engine monitor unavailable.");
                yield return AutomationWait.Until(expectedPeace ? "active peace time" : "inactive peace time", () => {
                    RequireMission(mission);
                    if (engine == null) return Simulation.PeaceTimeState.TryGetActive(out bool activeLegacy) && activeLegacy;
                    if (!Monitor.TryEnter(engine, TickSampleMonitorTimeoutMs)) return false;
                    try { return Simulation.PeaceTimeState.TryGetActive(out bool active) && active == expectedPeace; }
                    finally { Monitor.Exit(engine); }
                });
            }
        }

        /// <summary>Dispatches a left click at the center of a currently interactive Noesis element.</summary>
        /// <remarks>Uses the Extender's global lookup on Unity. Callers assert the observable UI effect separately.</remarks>
        public IEnumerable<AutomationWait> ClickNoesis(string elementName)
        {
            if (string.IsNullOrWhiteSpace(elementName)) throw new ArgumentException("An element name is required.", nameof(elementName));
            long? session = CurrentMission?.SessionId;
            if (CurrentMission?.Mode.IsRealMultiplayer == true)
                throw new InvalidOperationException("Noesis automation is limited to local tests.");

            FrameworkElement element = null;
            yield return AutomationWait.Until("interactive Noesis element " + elementName, () => {
                if (session != CurrentMission?.SessionId)
                    throw new InvalidOperationException("The UI test mission changed.");
                if (FatControler.instance?.NGview == null) return false;
                element = GameXAMLManagerAPI.Instance.FindGlobalElement(elementName);
                return element != null && element.IsVisible && element.IsEnabled && element.IsHitTestVisible &&
                    element.ActualWidth > 0 && element.ActualHeight > 0;
            });

            var view = FatControler.instance.NGview;
            var point = element.PointToScreen(new Point((float)element.ActualWidth / 2f, (float)element.ActualHeight / 2f));
            int x = checked((int)point.X), y = checked((int)point.Y);
            view.MouseMove(x, y);
            try { view.MouseButtonDown(x, y, MouseButton.Left); }
            finally { view.MouseButtonUp(x, y, MouseButton.Left); }
        }

        /// <summary>Attempts one ordinary building placement and returns its confirmed game and global IDs.</summary>
        /// <remarks>Runs under the engine monitor and uses the existing synchronous Extender spawn event.
        /// The caller supplies the mapper-specific sprite variant. Placement rules remain in effect.
        /// A false result means an unconfirmed placement. Compound or unusual spawns require scenario-specific checks.</remarks>
        public unsafe bool TrySpawnBuilding(MissionContext mission, int playerId, int tileX, int tileY,
            eMappers mapper, int spriteVariation, out int buildingId, out uint globalId)
        {
            int capturedId = 0, observations = 0;
            uint capturedGlobal = 0;
            bool confirmed = InSimulation(mission, () => {
                var tiles = GameTileManagerAPI.Instance;
                int scale = BuildingScales.GetScale(mapper);
                if (playerId < 1 || playerId > 8 || !tiles.IsTileInsideMapBounds(tileX, tileY) || scale <= 0)
                    throw new ArgumentException("Expected a valid player, map tile and supported building scale.");
                eStructs type = mapper.ConvertToEStructs();
                int thread = Thread.CurrentThread.ManagedThreadId;
                var buildings = GameBuildingManagerAPI.Instance;
                using (BuildingR3EventHooks.OnBuildingSpawn.Observable.Subscribe(args => {
                    if (Thread.CurrentThread.ManagedThreadId != thread || args.Phase != EventHookPhase.Post ||
                        args.PlayerId != playerId || args.Building != type || args.TileX != tileX || args.TileY != tileY) return;
                    observations++;
                    if (args.ReturnValue <= 0 || args.ReturnValue > int.MaxValue) return;
                    int id = (int)args.ReturnValue;
                    if (MatchesBuilding(buildings, id, playerId, type, tileX, tileY, out uint global))
                    {
                        capturedId = id;
                        capturedGlobal = global;
                    }
                }))
                    buildings.CreatePrefab(playerId, tileX, tileY, mapper, scale, spriteVariation, bIsFree: true);

                return observations == 1 && capturedId != 0 &&
                    MatchesBuilding(buildings, capturedId, playerId, type, tileX, tileY, out uint actual) &&
                    actual == capturedGlobal;
            });
            buildingId = confirmed ? capturedId : 0;
            globalId = confirmed ? capturedGlobal : 0;
            return confirmed;
        }

        private static unsafe bool MatchesBuilding(GameBuildingManagerAPI buildings, int id, int owner,
            eStructs type, int x, int y, out uint global)
        {
            global = 0;
            if (!BuildingAccess.TryGetById(buildings, id, out GameBuilding* building, out _) || building == null ||
                building->r_PlayerIdOwner != owner || building->r_BuildingType != type ||
                building->r_TilePositionXBegin != x || building->r_TilePositionYBegin != y ||
                (building->r_AliveState != AliveState.NeedsInit && building->r_AliveState != AliveState.IsAlive))
                return false;
            global = building->r_GlobalId;
            return global != 0;
        }

        // Exactly one human row normally; none in spectator mode, where Vanilla's static flag must also hold.
        private static FRONT_Multiplayer LocalLobby(bool spectator)
        {
            if (FatControler.currentScene != Enums.SceneIDS.FrontEnd || !MainViewModel.viewModelLoaded ||
                !FRONT_Multiplayer.skirmishGame) return null;
            var view = MainViewModel.Instance;
            var lobby = view.FRONTMultiplayer;
            if (lobby == null || !lobby.panelActive || !view.Show_MPGameCreation || lobby.currentLobby == null ||
                !lobby.currentLobby.isHost || lobby.currentLobby.members.Count(member =>
                    (!member.SkirmishMember || member.SkirmishHumanMember) && !member.dummyToBeKicked) != (spectator ? 0 : 1) ||
                (spectator && !FRONT_Multiplayer.spectatorMode))
                return null;
            return lobby;
        }

        private static FRONT_Multiplayer RequireLobby(Platform_Multiplayer.MPLobby expected, bool spectator)
        {
            var lobby = LocalLobby(spectator);
            if (lobby == null || !ReferenceEquals(lobby.currentLobby, expected))
                throw new InvalidOperationException("The local Skirmish lobby changed.");
            return lobby;
        }

        private static int CountLord(FRONT_Multiplayer lobby, int type) =>
            lobby.currentLobby.members.Count(member => member.SkirmishMember && !member.SkirmishHumanMember &&
                !member.dummyToBeKicked && member.GetLordType() == type);

        // Native enum 1..29 and Vanilla lobby 0..28 are distinct ID domains.
        // Both the add command and its observed roster count use this same value.
        internal static int SkirmishLobbyLordType(AILords lord)
        {
            if (!Enum.IsDefined(typeof(AILords), lord) || lord <= AILords.SK_NULL || lord >= AILords.SK_X1)
                throw new ArgumentOutOfRangeException(nameof(lord));
            return checked((int)lord - 1);
        }

        private static string SpectatorLobbyFailure()
        {
            var lobby = LocalLobby(false) ?? MainViewModel.Instance?.FRONTMultiplayer;
            int humans = lobby?.currentLobby?.members?.Count(member =>
                (!member.SkirmishMember || member.SkirmishHumanMember) && !member.dummyToBeKicked) ?? -1;
            return "spectator flag=" + FRONT_Multiplayer.spectatorMode + ", human rows=" + humans;
        }

        private static readonly FieldInfo PlayerRows =
            typeof(FRONT_Multiplayer).GetField("playerRows", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool SpectatorHumanRowReady(FRONT_Multiplayer lobby)
        {
            if (!(PlayerRows?.GetValue(lobby) is FRONT_Multiplayer.PlayerRow[] rows))
                throw new InvalidOperationException("The lobby's player rows are unavailable; spectator mode cannot be enabled.");
            var room = lobby.currentLobby;
            return HasKickableHumanRow(rows.Select(row => row == null ? (int?)null : row.playerID).ToArray(),
                id => room.GetLobbyMemberFromThis_PlayerID(id)?.SkirmishHumanMember == true);
        }

        // Mirrors Vanilla's EnableSpectatorMode search: one of the first eight rows names a player 1..8 whose
        // lobby member is the skirmish human.
        internal static bool HasKickableHumanRow(IList<int?> rowPlayerIds, Func<int, bool> isHumanMember)
        {
            for (int row = 0; row < 8 && row < rowPlayerIds.Count; row++)
            {
                int? id = rowPlayerIds[row];
                if (id >= 1 && id <= 8 && isHumanMember(id.Value)) return true;
            }
            return false;
        }

        internal static string PeaceTimeNotOffered(bool spectator) => spectator
            ? "Peace time is not offered by this lobby; spectator mode may be the cause."
            : "Peace time is not offered by this lobby.";

        // Presses the lobby's spectator option once and requires the same room afterwards with no human row and
        // Vanilla's flag set. accepted returns that lobby or null; describe explains a refusal.
        internal static T EnterSpectatorMode<T>(T lobby, Action<T> enable, Func<T> accepted, Func<string> describe)
            where T : class
        {
            try { enable(lobby); }
            catch (Exception error)
            {
                throw new InvalidOperationException("Vanilla's EnableSpectatorMode lobby option failed (" +
                    Describe(describe) + "): " + error.Message, error);
            }
            T result = accepted();
            if (!ReferenceEquals(result, lobby))
                throw new InvalidOperationException("The local Skirmish lobby refused spectator mode (" + Describe(describe) + ").");
            return result;
        }

        private static string Describe(Func<string> describe)
        {
            try { return describe(); }
            catch (Exception error) { return "state unavailable: " + error.GetType().Name; }
        }

        // The first fresh PlayState must confirm that the engine runs the mission in spectator mode.
        internal static void RequireSpectatorStart(byte? spectatorMode)
        {
            if (!spectatorMode.HasValue)
                throw new InvalidOperationException("The PlayState of the spectator Skirmish is unavailable.");
            if (spectatorMode.Value == 0)
                throw new InvalidOperationException("The Skirmish started without spectator mode.");
        }

        // The engine/UI operations are injected, not copied into the offline tests.
        // Preparation cannot bypass the final current-room/map validation.
        internal static void CommitSkirmishLaunch<T>(Action beforeLaunch, Func<T> revalidate, Action<T> play)
        {
            beforeLaunch?.Invoke();
            T ready = revalidate();
            play(ready);
        }
    }
}
