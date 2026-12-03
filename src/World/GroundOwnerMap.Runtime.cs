using System;
using System.Threading;
using APIShared.Internal;
using APIShared.Presentation;
using APIShared.WorldMutations;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;

namespace APIShared
{
    public sealed partial class GroundOwnerMap
    {
        /// <summary>Acquires a request on the Unity main thread after APIShared is ready. A successful
        /// request can precede mission start. Dispose it when the consumer no longer needs the map.</summary>
        /// <param name="radius">Search radius in tiles from 1 to <see cref="MaxRadius"/>.</param>
        /// <param name="map">Independent request on success, null on failure.</param>
        /// <param name="reason">Empty on success, diagnostic on failure.</param>
        public static bool TryAcquire(int radius, out GroundOwnerMap map, out string reason) =>
            GroundOwnerRuntime.TryAcquire(radius, out map, out reason);
    }

    internal static class GroundOwnerRuntime
    {
        private static GroundOwnerScheduler scheduler;
        private static IUiFrameWorkRegistration work;
        private static IDisposable spawned, deleted, bulldozed, captured;

        internal static bool TryAcquire(int radius, out GroundOwnerMap map, out string reason)
        {
            map = null;
            if (radius < 1 || radius > GroundOwnerMap.MaxRadius)
            {
                reason = "The radius must be 1 to " + GroundOwnerMap.MaxRadius + ".";
                return false;
            }
            if (!UnityMainThreadDispatch.IsMainThread)
            {
                reason = "Acquire ground owner maps on the Unity main thread.";
                return false;
            }

            if (scheduler == null && !Start(out reason)) return false;
            map = scheduler.Acquire(radius);
            reason = string.Empty;
            return true;
        }

        private static bool Start(out string reason)
        {
            var api = ApiShared.ForMod(APISharedPlugin.PluginGuid);
            if (!api.TryGetMissionLifecycle(out var lifecycle, out var diagnostic) ||
                !api.TryGetNativeWorldReads(out var reads, out diagnostic))
            {
                reason = diagnostic?.Reason ?? "Mission lifecycle or native world reads are unavailable.";
                return false;
            }
            if (work == null && !api.Ui.TryRegisterBeforeRender("ground-owner-map", Tick, out work, out reason))
                return false;

            var created = new GroundOwnerScheduler(new GroundOwnerSweep(new GroundOwnerGameSource(reads)));
            created.Attach(work);
            try
            {
                if (spawned == null) spawned = BuildingR3EventHooks.OnBuildingSpawn.Observable.Subscribe(OnSpawn);
                if (deleted == null) deleted = BuildingR3EventHooks.OnBuildingDelete.Observable.Subscribe(OnDelete);
                if (bulldozed == null) bulldozed = BuildingR3EventHooks.OnBuildingBulldoze.Observable.Subscribe(OnBulldoze);
                if (captured == null) captured = BuildingR3EventHooks.OnBuildingCapture.Observable.Subscribe(OnCapture);
            }
            catch (Exception error)
            {
                reason = "Ground owner maps could not observe buildings: " + error.Message;
                return false;
            }

            // Registration may synchronously replay the active mission.
            if (!lifecycle.TryRegisterObserver("ground-owner-map", _ => created.Boundary(true),
                _ => created.Boundary(false), note =>
                {
                    if (note.Phase == MissionInitializationPhase.BeforeLoad ||
                        note.Phase == MissionInitializationPhase.BeforeNativeStart) created.Boundary(false);
                }, out diagnostic))
            {
                reason = diagnostic?.Reason ?? "Ground owner maps could not observe missions.";
                return false;
            }
            // The Extender also publishes removal requests. The final cleanup observation catches
            // delayed destruction and editor operations that take a different route to those requests.
            const WorldMutationSource sources = WorldMutationSource.BuildingRemoval | WorldMutationSource.EditorDelete;
            if ((WorldMutationEvents.AvailableSources & sources) != 0 &&
                !WorldMutationEvents.TryRegister(APISharedPlugin.PluginGuid, "ground-owner-mutations",
                    new TerminalChanges(created), out string mutationReason, sources: sources, enabled: () => created.HasDemand))
                NativeApiLog.Warning(RuntimeHealth.ProcessLogger, "Ground owner map terminal events: " + mutationReason);

            Volatile.Write(ref scheduler, created);
            reason = string.Empty;
            return true;
        }

        private static void OnSpawn(BuildingSpawnEventArgs args)
        {
            if (args.Phase == EventHookPhase.Post) Changed();
        }
        private static void OnDelete(BuildingDeleteEventArgs args)
        {
            if (args.Phase == EventHookPhase.Post) Changed();
        }
        private static void OnBulldoze(BuildingBulldozeEventArgs args)
        {
            if (args.Phase == EventHookPhase.Post) Changed();
        }
        private static void OnCapture(BuildingCaptureEventArgs args)
        {
            if (args.Phase == EventHookPhase.Post) Changed();
        }
        private static void Changed() => Volatile.Read(ref scheduler)?.MarkDirty();
        private static void Tick() => Volatile.Read(ref scheduler)?.Tick();

        private sealed class TerminalChanges : IWorldMutationObserver, IWorldMutationInvocation
        {
            private readonly GroundOwnerScheduler owner;
            internal TerminalChanges(GroundOwnerScheduler owner) => this.owner = owner;
            public IWorldMutationInvocation TryBegin(WorldMutationContext context) => this;
            public void Complete(WorldMutationCompletion completion)
            {
                if (completion.OriginalReturned) owner.MarkDirty();
            }
            public void OnBatchCompleted(WorldMutationBatchCompletion completion) { }
        }
    }

    internal sealed class GroundOwnerGameSource : IGroundOwnerSource
    {
        private readonly NativeWorldReadClient reads;
        private NativeWorldReadSnapshot world;

        internal GroundOwnerGameSource(NativeWorldReadClient reads) => this.reads = reads;

        public GroundOwnerRead TryBegin(out int width, out int height)
        {
            width = GameTileManagerAPI.MAX_WIDTH;
            height = GameTileManagerAPI.MAX_HEIGHT;
            if (!Monitor.TryEnter(reads.SyncRoot)) return GroundOwnerRead.Busy;
            try
            {
                return reads.TryReadCurrent(out world, out _) ? GroundOwnerRead.Ready : GroundOwnerRead.Unavailable;
            }
            finally { Monitor.Exit(reads.SyncRoot); }
        }

        public GroundOwnerRead TryReadRows(int firstRow, int endRow, Action<int, int, int> add)
        {
            if (!Monitor.TryEnter(reads.SyncRoot)) return GroundOwnerRead.Busy;
            try
            {
                if (!reads.TryReadCurrent(world, out _, out _)) return GroundOwnerRead.Unavailable;
                var tiles = GameTileManagerAPI.Instance;
                if (tiles == null || tiles.GetTileManager() == IntPtr.Zero) return GroundOwnerRead.Unavailable;
                for (int y = firstRow; y < endRow; y++)
                {
                    for (int x = 0; x < GameTileManagerAPI.MAX_WIDTH; x++)
                    {
                        if (WorldTileQueries.TryReadBuilding(tiles, x, y, out var tile) &&
                            tile.BuildingId > 0 && tile.OwnerPlayerId > 0)
                            add(x, y, tile.OwnerPlayerId);
                    }
                }
                return reads.TryReadCurrent(world, out _, out _) ? GroundOwnerRead.Ready : GroundOwnerRead.Unavailable;
            }
            finally { Monitor.Exit(reads.SyncRoot); }
        }

        public GroundOwnerRead Validate()
        {
            if (!Monitor.TryEnter(reads.SyncRoot)) return GroundOwnerRead.Busy;
            try
            {
                return reads.TryReadCurrent(world, out _, out _) ? GroundOwnerRead.Ready : GroundOwnerRead.Unavailable;
            }
            finally { Monitor.Exit(reads.SyncRoot); }
        }
    }
}
