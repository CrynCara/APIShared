using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Presentation
{
    public sealed partial class GroundOwnerMap
    {
        /// <summary>Gets the shared map for a radius and starts maintaining it. Unity main thread, during plugin
        /// startup or later. The first call registers one before-render callback and one mission observer for the
        /// process; scanning runs only while a mission is loaded.</summary>
        /// <param name="radius">Search radius in tiles, 1 to <see cref="MaxRadius"/>.</param>
        /// <param name="map">The shared map on success, otherwise null.</param>
        /// <param name="reason">Empty on success, otherwise why the map is unavailable.</param>
        public static bool TryGet(int radius, out GroundOwnerMap map, out string reason) =>
            GroundOwnerRuntime.TryGet(radius, out map, out reason);
    }

    /// <summary>Process wiring of <see cref="GroundOwnerScheduler"/>: one before-render callback, the Script Extender
    /// building events (spawn, delete, bulldoze, capture) and the mission lifecycle. Event handlers only set flags and
    /// request a frame; the sweep runs on Unity.</summary>
    internal static class GroundOwnerRuntime
    {
        private static readonly object Gate = new object();
        private static GroundOwnerScheduler scheduler;
        private static IUiFrameWorkRegistration work;
        private static IDisposable spawned, deleted, bulldozed, captured;

        internal static bool TryGet(int radius, out GroundOwnerMap map, out string reason)
        {
            map = null;
            if (radius < 1 || radius > GroundOwnerMap.MaxRadius)
            { reason = "The radius must be 1 to " + GroundOwnerMap.MaxRadius + "."; return false; }
            if (!UnityMainThreadDispatch.IsMainThread) { reason = "Request ground owner maps on the Unity main thread."; return false; }
            GroundOwnerScheduler current;
            lock (Gate)
            {
                if (scheduler == null && !Start(out reason)) return false;
                current = scheduler;
            }
            map = current.Sweep.Map(radius);
            current.MarkDirty();
            reason = string.Empty;
            return true;
        }

        private static bool Start(out string reason)
        {
            var api = ApiShared.ForMod(APISharedPlugin.PluginGuid);
            if (!api.TryGetMissionLifecycle(out var lifecycle, out var diagnostic))
            { reason = "Ground owner maps need the mission lifecycle: " + (diagnostic?.Reason ?? "unavailable"); return false; }
            var created = new GroundOwnerScheduler(new GroundOwnerSweep(new GroundOwnerGameSource()),
                message => { var log = LordGraphicVariantService.Log; if (log != null) NativeApiLog.Warning(log, message); });
            if (work == null && !api.Ui.TryRegisterBeforeRender("ground-owner-map", Tick, out work, out reason))
                return false;
            created.Attach(work);
            scheduler = created;
            try
            {
                // Process roots, never disposed; the handlers only set a flag and request a frame.
                if (spawned == null) spawned = BuildingR3EventHooks.OnBuildingSpawn.Observable.Subscribe(OnSpawn);
                if (deleted == null) deleted = BuildingR3EventHooks.OnBuildingDelete.Observable.Subscribe(OnDelete);
                if (bulldozed == null) bulldozed = BuildingR3EventHooks.OnBuildingBulldoze.Observable.Subscribe(OnBulldoze);
                if (captured == null) captured = BuildingR3EventHooks.OnBuildingCapture.Observable.Subscribe(OnCapture);
            }
            catch (Exception error)
            { scheduler = null; reason = "Ground owner maps could not observe buildings: " + error.Message; return false; }
            // The lifecycle replays a mission that is already running to a new observer.
            if (!lifecycle.TryRegisterObserver("ground-owner-map", _ => Boundary(true), _ => Boundary(false), null, out diagnostic))
            { scheduler = null; reason = "Ground owner maps could not observe missions: " + (diagnostic?.Reason ?? "refused"); return false; }
            reason = string.Empty;
            return true;
        }

        private static void OnSpawn(BuildingSpawnEventArgs args) => Volatile.Read(ref scheduler)?.MarkDirty();
        private static void OnDelete(BuildingDeleteEventArgs args) => Volatile.Read(ref scheduler)?.MarkDirty();
        private static void OnBulldoze(BuildingBulldozeEventArgs args) => Volatile.Read(ref scheduler)?.MarkDirty();
        private static void OnCapture(BuildingCaptureEventArgs args) => Volatile.Read(ref scheduler)?.MarkDirty();
        private static void Boundary(bool start) => Volatile.Read(ref scheduler)?.Boundary(start);
        private static void Tick() => Volatile.Read(ref scheduler)?.Tick();
    }

    /// <summary>Reads the building grid row by row under the engine monitor. Owners are resolved once per building
    /// record and scan, with the same live checks as <see cref="NativeWorldReadClient.TryReadTile"/>.</summary>
    internal sealed unsafe class GroundOwnerGameSource : IGroundOwnerSource
    {
        private readonly Dictionary<int, int> owners = new Dictionary<int, int>();
        private NativeWorldReadClient reads;
        private NativeWorldReadSnapshot world;

        public string PermanentFailure { get; private set; }

        public bool TryBegin(out long worldId, out int width, out int height)
        {
            worldId = 0;
            width = GameTileManagerAPI.MAX_WIDTH;
            height = GameTileManagerAPI.MAX_HEIGHT;
            if (PermanentFailure != null) return false;
            if (reads == null && !ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetNativeWorldReads(out reads, out var diagnostic))
            {
                // Capability acquisition is a process-lifetime decision (binary audit, engine monitor), not a loading state.
                PermanentFailure = diagnostic?.Reason ?? "native world reads unavailable";
                return false;
            }
            lock (reads.SyncRoot)
                if (!reads.TryReadCurrent(out world, out _)) return false;
            owners.Clear();
            worldId = world.WorldId;
            return worldId != 0;
        }

        public bool TryReadRows(long worldId, int firstRow, int endRow, Action<int, int, int> add)
        {
            if (reads == null || worldId != world.WorldId) return false;
            lock (reads.SyncRoot)
            {
                if (!reads.TryReadCurrent(world, out _, out _)) return false;
                GameTileManagerAPI tiles = GameTileManagerAPI.Instance;
                if (tiles == null || tiles.GetTileManager() == IntPtr.Zero) return false;
                GameBuildingManagerAPI buildings = GameBuildingManagerAPI.Instance;
                for (int y = firstRow; y < endRow; y++)
                {
                    for (int x = 0; x < GameTileManagerAPI.MAX_WIDTH; x++)
                    {
                        if (!tiles.IsTileInsideMapBounds(x, y)) continue;
                        int id = tiles.GetTileId(x, y);
                        if (!tiles.IsValidTileId(id)) continue;
                        int buildingId = tiles.GetTileBuildingId(id);
                        if (buildingId <= 0) continue;
                        if (!owners.TryGetValue(buildingId, out int owner))
                            owners[buildingId] = owner = OwnerOf(buildings, buildingId);
                        if (owner > 0) add(x, y, owner);
                    }
                }
                return reads.TryReadCurrent(world, out _, out _);
            }
        }

        private static int OwnerOf(GameBuildingManagerAPI buildings, int buildingId)
        {
            if (!BuildingAccess.TryGetById(buildings, buildingId, out GameBuilding* building, out _) ||
                building->r_GlobalId == 0 || building->r_AliveState != AliveState.IsAlive) return 0;
            int owner = building->r_PlayerIdOwner;
            return owner >= 1 && owner <= GamePlayerManagerAPI.MAX_PLAYERS ? owner : 0;
        }
    }
}
