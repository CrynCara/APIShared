using System;
using System.Collections.Generic;
using System.IO;
using APIShared;
using APIShared.Automation;
using APIShared.GameModes;
using BepInEx;
using BepInEx.Logging;
using CrusaderDE;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace ThirdPartyMod
{
    // Opt-in in-game test: after the player starts a local mission, it reports the tile sprite drawn at the
    // origin tile of the local player's keep (which the start view usually shows) and saves a screenshot as
    // evidence. Enable it only in a development build through the example's config entry.
    internal static class AutomationExample
    {
        private static readonly eStructs[] Keeps =
        {
            eStructs.STRUCT_KEEP_ONE, eStructs.STRUCT_KEEP_TWO, eStructs.STRUCT_KEEP_THREE,
            eStructs.STRUCT_KEEP_FOUR, eStructs.STRUCT_KEEP_FIVE
        };

        // Call on Unity after APIShared readiness.
        internal static void Start(ModApiClient client, ManualLogSource logger, Action<string> log)
        {
            var steps = new[]
            {
                // Unbound: the run waits for a mission the player starts (Skirmish, save or scenario).
                new AutomationStep("wait for a local mission", TimeSpan.FromMinutes(30), run => WaitForMission(run, log)),
                new AutomationStep("probe the keep's origin tile and capture a screenshot", TimeSpan.FromMinutes(5),
                    run => ProbeAndCapture(run, log), missionBound: true)
            };
            client.Automation.Start(Guid.NewGuid(), steps, logger,
                result => log("Sprite probe example finished: " + result.Status + " " + result.Detail));
        }

        private static IEnumerable<AutomationWait> WaitForMission(AutomationRun run, Action<string> log)
        {
            yield return AutomationWait.Until("a mission started by the player", () => run.CurrentMission != null);
            GameModeSnapshot mode = run.CurrentMission.Mode;
            string unsupported = mode.IsRealMultiplayer ? "real multiplayer" : mode.IsMapEditor ? "the map editor" :
                mode.Kind == GameModeKind.Tutorial ? "the tutorial" : mode.Kind == GameModeKind.Unknown ? "an unknown mode" : null;
            if (unsupported != null)
            {
                log("Sprite probe: skipped, the example only runs in local missions, not in " + unsupported + ".");
                throw new InvalidOperationException("The sprite probe example does not run in " + unsupported + ".");
            }
        }

        private static IEnumerable<AutomationWait> ProbeAndCapture(AutomationRun run, Action<string> log)
        {
            MissionContext mission = run.CurrentMission;
            yield return run.WaitForPlayState(mission);
            yield return AutomationWait.Until("briefing closed", () => !MainViewModel.Instance.Show_HUD_Briefing);
            // The tilemap shows what was painted at its last refresh; give it a moment after the start.
            yield return AutomationWait.Delay(TimeSpan.FromSeconds(2));

            int owner = mission.LocalPlayerId ?? 0;
            if (owner == 0) log("Sprite probe: the mission has no local player ID; using the first player's keep.");
            var keep = run.InSimulation(mission, () => FindKeep(owner));
            if (keep == null)
                log("Sprite probe: no alive keep found.");
            else if (run.TryGetDrawnTileSprite(keep.Value.X, keep.Value.Y, out DrawnSpriteInfo info, out string reason))
                // This is the tile sprite in the cell of the keep's origin tile. Which cell of a multi-tile building
                // carries which image (a building part, ground or nothing) is decided by the game. Where a mod has
                // replaced the image in that cell (for example a lord graphics package), the query reports
                // IsVanilla=false and File/Image -1; SpriteName/TextureName name the drawn art.
                log($"Sprite probe: tile sprite at the origin tile ({keep.Value.X}, {keep.Value.Y}) of player " +
                    $"{keep.Value.Owner}'s {keep.Value.Type}: '{info.SpriteName}' from '{info.TextureName}', " +
                    $"IsVanilla={info.IsVanilla}, File={info.File}, Image={info.Image}, Layer={info.Layer}.");
            else
                log("Sprite probe: " + reason);

            // The helper never creates directories or overwrites files: prepare a new path here.
            string folder = Path.Combine(Paths.BepInExRootPath, "APISharedExample", "screenshots");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "sprite-probe-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
            if (!run.TryCaptureScreenshot(path, out string refusal))
                throw new InvalidOperationException("Screenshot refused: " + refusal);
            // Unity writes at the end of the frame; wait for the file, then one more frame.
            yield return AutomationWait.Until("screenshot " + path, () => File.Exists(path));
            yield return AutomationWait.NextFrame;
            log("Sprite probe screenshot: " + path + " (" + new FileInfo(path).Length + " bytes).");
        }

        // Inside InSimulation: managed values only. The given owner's keep, else the keep of the lowest player.
        private static (int X, int Y, int Owner, eStructs Type)? FindKeep(int owner)
        {
            Span<GameBuilding> buildings = GameBuildingManagerAPI.Instance.GetBuildingsAsSpan();
            (int X, int Y, int Owner, eStructs Type)? fallback = null;
            for (int index = 0; index < buildings.Length; index++)
            {
                ref GameBuilding building = ref buildings[index];
                int player = building.r_PlayerIdOwner;
                if (building.r_AliveState != AliveState.IsAlive || building.r_GlobalId == 0 || player < 1 || player > 8 ||
                    Array.IndexOf(Keeps, building.r_BuildingType) < 0) continue;
                var keep = (building.r_TilePositionXBegin, building.r_TilePositionYBegin, player, building.r_BuildingType);
                if (player == owner) return keep;
                if (fallback == null || player < fallback.Value.Owner) fallback = keep;
            }
            return fallback;
        }
    }
}
