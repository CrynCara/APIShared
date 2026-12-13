using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Events;
using APIShared.GameModes;
using APIShared.Internal;
using APIShared.WorldMutations;
using CrusaderDE;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;

namespace APIShared.Buildings.Variants
{
    // The connection to the native build path. One collector is open while a watched native operation runs: an AI castle
    // step with assignments, or the build which a local placement click ordered. Building-spawn Post events inside it are
    // its results.
    public static partial class BuildingVariants
    {
        private sealed class Collector
        {
            internal readonly List<BuildingVariantPlanMatch.Built> Built = new List<BuildingVariantPlanMatch.Built>();
            private readonly Collector outer = current;
            internal Collector() { current = this; }
            internal void Close() => current = outer;
        }

        [ThreadStatic] private static Collector current;
        private static bool spawnObserved, worldObserved;

        // Called by every registration and again after APIShared's own startup; installs what has become possible.
        internal static void EnsureRuntime()
        {
            if (!initialized || Volatile.Read(ref variantCount) == 0) return;
            if (!spawnObserved)
            {
                spawnObserved = true;
                BuildingR3EventHooks.OnBuildingSpawn.Observable.Subscribe(OnBuildingSpawn);
            }
            if (!worldObserved && WorldMutationEvents.IsAvailable)
            {
                worldObserved = true;
                if (!WorldMutationEvents.TryRegister(APISharedPlugin.PluginGuid, "building-variants/removal", new RemovalObserver(), out string reason,
                        sources: WorldMutationSource.BuildingRemoval, enabled: () => Volatile.Read(ref markCount) != 0) ||
                    !WorldMutationEvents.TryRegister(APISharedPlugin.PluginGuid, "building-variants/placement", new PlacementObserver(), out reason,
                        sources: WorldMutationSource.BuildStructure, enabled: () => Volatile.Read(ref pendingClickCount) != 0 || Volatile.Read(ref clickDepth) != 0))
                    Report("build observations are unavailable: " + reason, null);
            }
        }

        private static void OnBuildingSpawn(BuildingSpawnEventArgs args)
        {
            try
            {
                if (args == null || args.Phase != EventHookPhase.Post || args.ReturnValue <= 0 || args.ReturnValue > BuildingVariantLedger.MaximumBuildingId) return;
                Collector collector = current;
                if (collector == null && Volatile.Read(ref markCount) == 0) return;
                int id = (int)args.ReturnValue;
                BuildingVariantLive? live = ReadLive(id);
                if (!live.HasValue) return;
                BuildingVariantMark? ended;
                lock (Gate)
                {
                    if (ledger.EndIfReplaced(id, live.Value.GlobalId, out ended)) Publish();
                }
                NotifyEnded(ended);
                collector?.Built.Add(new BuildingVariantPlanMatch.Built(id, live.Value));
            }
            catch (Exception error) { Report("building event failed", error); }
        }

        private sealed class RemovalObserver : IWorldMutationObserver, IWorldMutationInvocation
        {
            public IWorldMutationInvocation TryBegin(WorldMutationContext context) => this;
            public void OnBatchCompleted(WorldMutationBatchCompletion completion) { }
            public void Complete(WorldMutationCompletion completion)
            {
                if (!completion.TryGetRemovedActor(out WorldMutationRemovedActor actor)) return;
                BuildingVariantMark? ended;
                lock (Gate)
                {
                    if (!ledger.EndRemoved(actor.ObjectId, actor.GlobalId, out ended)) return;
                    Publish();
                }
                NotifyEnded(ended);
            }
        }

        // ================================================================ player placement

        private delegate void PlaceMapperItem(int item, int x, int y, int size, int player, bool inGameNotEditor, bool constructingOnly, int mouseState);
        private static readonly ManagedInterceptionHook<PlaceMapperItem> placeHook = new ManagedInterceptionHook<PlaceMapperItem>();
        private static readonly BuildingVariantClicks pendingClicks = new BuildingVariantClicks();
        private static int pendingClickCount, clickDepth;
        private static BuildingVariant localPlacement;
        // A click whose build runs inside the click handler itself, as in the map editor.
        [ThreadStatic] private static BuildingVariantClicks.Click? clicking;

        /// <summary>Starts a local placement mode: buildings of the variant's type which the local player places now become
        /// the variant. Requires the initialized Unity thread; a later call replaces the mode.</summary>
        /// <remarks>A click counts only when the game accepts it: it is bound to the one build order which the game queued
        /// for it, and only the build which that order carries out is marked, after it has created exactly one fitting
        /// building over the clicked tile. A click the game refuses, for example for missing goods, marks nothing, also not a
        /// later build on that tile. Cost, availability and placement rules stay Vanilla's. In real multiplayer the result
        /// is sent as <see cref="RequestMark"/>, otherwise it is marked in the same simulation step. In the map editor it
        /// marks the building of the editor's active player, and the map file keeps the mark. The consumer's own control
        /// starts the Vanilla placement and ends this mode.</remarks>
        public static bool TrySetLocalPlacement(BuildingVariant variant, out string reason)
        {
            if (variant == null) throw new ArgumentNullException(nameof(variant));
            if (!UnityMainThreadDispatch.IsMainThread) { reason = "Local placement requires the initialized Unity thread."; return false; }
            EnsureRuntime();
            if ((WorldMutationEvents.AvailableSources & WorldMutationSource.BuildStructure) == 0 || !worldObserved)
            { reason = "The native build observation is unavailable."; return false; }
            if (!Networking.NativeChoreContext.IsReady) { reason = "The native build orders cannot be read."; return false; }
            try
            {
                if (!placeHook.IsInstalled)
                    placeHook.Install(typeof(EngineInterface), nameof(EngineInterface.PlaceMapperItem), typeof(void),
                        new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(int) },
                        OnPlaceMapperItem, "BuildingVariants.PlaceMapperItem");
            }
            catch (Exception error) { reason = "The placement click could not be observed: " + error.Message; return false; }
            Volatile.Write(ref localPlacement, variant);
            reason = "";
            return true;
        }

        /// <summary>Ends the local placement mode if it belongs to this variant. Build orders the game has already accepted
        /// keep their variant for as long as they are pending, however long and however many.</summary>
        public static void ClearLocalPlacement(BuildingVariant variant) => Interlocked.CompareExchange(ref localPlacement, null, variant);

        // Runs the click handler inside the engine monitor, which it takes itself as well, so the build orders it queues
        // can be told apart from all others.
        private static void OnPlaceMapperItem(int item, int x, int y, int size, int player, bool inGameNotEditor, bool constructingOnly, int mouseState)
        {
            BuildingVariant variant = Volatile.Read(ref localPlacement);
            if (variant == null || constructingOnly || engineMonitor == null || !Networking.NativeChoreContext.TryGetManager(out long manager))
            {
                placeHook.Original(item, x, y, size, player, inGameNotEditor, constructingOnly, mouseState);
                return;
            }
            lock (engineMonitor)
            {
                var click = new BuildingVariantClicks.Click(variant, player, x, y, 0, -1);
                int before = BuildingVariantChoreQueue.ReadCounter(manager, Marshal.ReadInt32);
                BuildingVariantClicks.Click? outer = clicking;
                clicking = click;
                Interlocked.Increment(ref clickDepth);
                try { placeHook.Original(item, x, y, size, player, inGameNotEditor, constructingOnly, mouseState); }
                finally { clicking = outer; Interlocked.Decrement(ref clickDepth); }
                int after = BuildingVariantChoreQueue.ReadCounter(manager, Marshal.ReadInt32);
                int command = BuildingVariantChoreQueue.FindQueuedBuild(manager, player, before, after, Marshal.ReadInt32, Marshal.ReadByte, out int slot);
                if (command == 0) return;   // refused, or already built inside the handler
                lock (Gate)
                {
                    pendingClicks.Add(new BuildingVariantClicks.Click(variant, player, x, y, command, slot), Pending(manager));
                    Volatile.Write(ref pendingClickCount, pendingClicks.Count);
                }
            }
        }

        // Whether a bound click's order still waits in its Chore slot; read only on the click and execution paths.
        private static Func<BuildingVariantClicks.Click, bool> Pending(long manager) =>
            click => BuildingVariantChoreQueue.IsPending(manager, click, Marshal.ReadInt32, Marshal.ReadByte);

        private sealed class PlacementObserver : IWorldMutationObserver
        {
            public IWorldMutationInvocation TryBegin(WorldMutationContext context)
            {
                BuildingVariantClicks.Click? inside = clicking;
                if (inside.HasValue)
                {
                    BuildingVariantClicks.Click click = inside.Value;
                    if (click.Player != context.PlayerId || !BuildingVariantPlanMatch.Covers(context.X, context.Y, context.Size, click.X, click.Y)) return null;
                    clicking = null;
                    return new PlacementInvocation(click);
                }
                if (!Networking.NativeChoreContext.TryCaptureRaw(BuildingVariantChoreQueue.BuildOpcode, out Networking.NativeChoreExecution order) ||
                    order.Sender != context.PlayerId) return null;
                Func<BuildingVariantClicks.Click, bool> pending = Networking.NativeChoreContext.TryGetManager(out long manager) ? Pending(manager) : null;
                lock (Gate)
                {
                    bool taken = pendingClicks.TryTake(order.CommandId, context.PlayerId, context.X, context.Y, context.Size, pending,
                        out BuildingVariantClicks.Click click);
                    Volatile.Write(ref pendingClickCount, pendingClicks.Count);
                    return taken ? new PlacementInvocation(click) : null;
                }
            }
            public void OnBatchCompleted(WorldMutationBatchCompletion completion) { }
        }

        private sealed class PlacementInvocation : IWorldMutationInvocation
        {
            private readonly BuildingVariantClicks.Click click;
            private readonly Collector collector = new Collector();
            internal PlacementInvocation(BuildingVariantClicks.Click click) { this.click = click; }
            public void Complete(WorldMutationCompletion completion)
            {
                collector.Close();
                BuildingVariantPlanMatch.Built? found = null;
                foreach (BuildingVariantPlanMatch.Built built in collector.Built)
                {
                    if (built.Building.Type != (int)click.Variant.BuildingType || built.Building.Owner != click.Player) continue;
                    if (found.HasValue) return;   // ambiguous
                    found = built;
                }
                if (!completion.OriginalReturned || !found.HasValue) return;
                int id = found.Value.Id;
                uint globalId = found.Value.Building.GlobalId;
                BuildingVariant variant = click.Variant;
                if (!GameModeHelper.IsRealMultiplayer()) Mark(variant, id, globalId, BuildingVariantOrigin.Player);
                else UnityMainThreadDispatch.TryEnqueue(() =>
                {
                    Networking.NetworkSendResult sent = RequestMark(variant, id, globalId);
                    if (!sent.Submitted) Report(variant + " request was not sent: " + sent, null);
                });
            }
        }

        // ================================================================ AI castle plans

        private sealed class PlannerRegistration
        {
            internal BuildingVariantKey Key;
            internal BuildingVariantPlanner Planner;
        }

        private static readonly List<PlannerRegistration> planners = new List<PlannerRegistration>();
        private static readonly BuildingVariantPlanTranslation translation = new BuildingVariantPlanTranslation();
        private static int planSteps;        // steps with assignments in this mission
        private static int plannedPlayers;   // bit per player whose plan of this start is resolved

        /// <summary>Registers a planner which assigns variants to AI castle steps. See <see cref="BuildingVariantPlanner"/>.</summary>
        /// <remarks>After a native build step with assignments, each assignment marks the one new building of its type,
        /// owner and tile; a rejected or ambiguous result stays unmarked. A rebuilt step marks again. Assignments are saved.</remarks>
        public static bool TryRegisterPlanner(string ownerGuid, string registrationId, BuildingVariantPlanner planner, out string reason)
        {
            if (!CanRegister(out reason)) return false;
            var key = new BuildingVariantKey(ownerGuid, registrationId);
            if (planner == null || !key.IsValid) { reason = "An owner GUID, an ID and a planner are required."; return false; }
            lock (Gate)
                if (planners.Exists(existing => existing.Key.Equals(key))) { reason = "Duplicate building variant planner: " + key; return false; }
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetAivBuildStep(out _, out NativeCapabilityDiagnostic diagnostic))
            { reason = "AI castle steps cannot be observed: " + diagnostic?.Reason; return false; }
            lock (Gate)
            {
                planners.Add(new PlannerRegistration { Key = key, Planner = planner });
                planners.Sort((a, b) => a.Key.CompareTo(b.Key));
            }
            reason = "";
            return true;
        }

        private static void OpenTranslation()
        {
            var callbacks = new List<BuildingVariantPlanner>();
            lock (Gate) foreach (PlannerRegistration registration in planners) callbacks.Add(registration.Planner);
            CloseTranslation();
            if (callbacks.Count == 0) return;
            plannedPlayers = 0;
            try { translation.Open(GameAIVManagerAPI.Instance.GetImportedAIVVariantPointers(), callbacks, Report); }
            catch (Exception error) { Report("castle plans could not be read", error); CloseTranslation(); }
        }

        private static void FinishTranslation()
        {
            if (!translation.IsOpen) return;
            int assignments = translation.AssignmentCount;
            for (int player = 1; player <= BuildingVariantPlanTranslation.Banks; player++) ResolvePlan(player);
            CloseTranslation();
            int steps;
            lock (Gate) steps = ledger.PlanStepCount;
            if (assignments != 0)
                NativeApiLog.Info(Log, $"Building variants: {assignments} castle plan assignments offered, {steps} steps used by this mission's AI players.");
        }

        private static void CloseTranslation()
        {
            if (!translation.IsOpen) return;
            try { translation.Close(GameAIVManagerAPI.Instance.GetImportedAIVVariantPointers()); }
            catch (Exception error) { Report("castle plans could not be put back", error); }
        }

        // The native start selects one plan per AI player and may already build parts of it, so this also runs from the
        // first build step of a player.
        private static unsafe void ResolvePlan(int player)
        {
            if (player < 1 || player > BuildingVariantPlanTranslation.Banks || (plannedPlayers & 1 << player) != 0) return;
            GameAIVManagerAPI castles = GameAIVManagerAPI.Instance;
            if (!castles.TryGetVillageSlotByPlayerId(player, out int slot) || !castles.TryGetVillageBySlot(slot, out AivVillageState* village) ||
                village->MaximumBuildStep <= 0) return;
            plannedPlayers |= 1 << player;
            if (!translation.TryGet(player, village->SelectedVariantIndex, out BuildingVariantPlanAssignments plan)) return;
            lock (Gate)
            {
                ledger.ClearPlans(player);
                foreach (BuildingVariantPlanAssignments.Item item in plan.Items)
                    if (castles.TryGetBuildStep(slot, item.Step, out AivBuildStep* step) && (int)step->BuildingType == item.Mapper &&
                        !ledger.AddPlan(new BuildingVariantPlanEntry(player, item.Step, item.Variant.Identity, (int)item.Variant.BuildingType, item.Anchor)))
                        Report("castle plan assignments exceed the saved limits; further ones stay unmarked", null);
                Volatile.Write(ref planSteps, ledger.PlanStepCount);
            }
        }

        // Called by the AIV build-step hook's owner around every native step, so a step without assignments costs one read.
        internal static bool WantsCastleStep(int player, int step)
        {
            if (!translation.IsOpen && Volatile.Read(ref planSteps) == 0) return false;
            if (translation.IsOpen)
            {
                try { ResolvePlan(player); }
                catch (Exception error) { Report("castle plan could not be resolved", error); }
            }
            lock (Gate) return ledger.TryGetPlan(player, step, out _);
        }

        // Null if the step cannot be followed. Neither call throws.
        internal static unsafe CastleStep BeginCastleStep(int player, int step)
        {
            try
            {
                GameAIVManagerAPI castles = GameAIVManagerAPI.Instance;
                List<BuildingVariantPlanEntry> entries;
                lock (Gate) if (!ledger.TryGetPlan(player, step, out entries)) return null;
                if (!castles.TryGetVillageSlotByPlayerId(player, out int slot) || !castles.TryGetBuildStep(slot, step, out AivBuildStep* native)) return null;
                UnmanagedVector2<ushort> tile = GameTileManagerAPI.Instance.GetTileVectorFromId(native->MapTileIdOrBufferIndex);
                return new CastleStep(entries, tile.X, tile.Y);
            }
            catch (Exception error) { Report("castle step could not be read", error); return null; }
        }

        internal sealed class CastleStep
        {
            private readonly List<BuildingVariantPlanEntry> entries;
            private readonly int x, y;
            private readonly Collector collector = new Collector();
            internal CastleStep(List<BuildingVariantPlanEntry> entries, int x, int y) { this.entries = entries; this.x = x; this.y = y; }

            internal void Complete()
            {
                collector.Close();
                if (collector.Built.Count == 0) return;   // nothing built, the usual case
                try
                {
                    foreach (BuildingVariantPlanEntry entry in entries)
                    {
                        BuildingVariant variant;
                        lock (Gate) variant = ledger.Find(entry.Key);
                        if (variant == null) continue;    // dormant
                        int index = BuildingVariantPlanMatch.Find(entry, x, y, collector.Built);
                        if (index >= 0) Mark(variant, collector.Built[index].Id, collector.Built[index].Building.GlobalId, BuildingVariantOrigin.AivPlan);
                        else NativeApiLog.Debug(Log, $"Building variants: step {entry.Step} of player {entry.Player} built no single building for {entry.Key} at {x},{y}.");
                    }
                }
                catch (Exception error) { Report("castle step could not be marked", error); }
            }
        }
    }
}
