using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Networking;
using APIShared.Units.AiMilitary.Native;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static APIShared.Units.AiMilitary.MeleeAttackPointEvaluation;

namespace APIShared.Units.AiMilitary.Orders
{
    // Exactly one frame per accepted original invocation. A nested command without
    // interested observers masks the outer frame until its original has returned.
    internal sealed unsafe class MeleeAttackPointCapture
    {
        private const int ListOffset = 0x1B344;
        [ThreadStatic] private static MeleeAttackPointCapture current;
        [ThreadStatic] private static bool callingSubscriber;
        private static long sequence;

        private readonly List<MeleeAttackPointEvents.Entry> observers;
        private readonly long invocation, session;
        private readonly TribeAICommand command;
        private readonly int tribe, building;
        private readonly uint tribeGlobal, buildingGlobal;
        private readonly IntPtr context;
        private readonly NativeChoreExecution? chore;
        private int searchCount;
        private AttackCandidateSnapshot decision;

        private MeleeAttackPointCapture(List<MeleeAttackPointEvents.Entry> observers, long session,
            TribeAICommand command, int tribe, int building, uint buildingGlobal)
        {
            this.observers = observers; this.session = session; this.command = command;
            this.tribe = tribe; this.building = building; this.buildingGlobal = buildingGlobal;
            invocation = Interlocked.Increment(ref sequence);
            tribeGlobal = ReadTribeGlobal(tribe);
            context = GamePathingManagerAPI.Instance.GetPathfindingContextView().Address;
            if (NativeChoreContext.TryCaptureRaw(36, out var runningChore)) chore = runningChore;
        }

        internal static MeleeAttackPointCapture Begin(TribeAICommand command, int tribe, int building,
            uint buildingGlobal, out MeleeAttackPointCapture previous)
        {
            previous = current;
            current = null;
            if (callingSubscriber || (command != TribeAICommand.AttackBuilding &&
                command != TribeAICommand.ForceAttackBuilding)) return null;

            var snapshot = MeleeAttackPointEvents.Snapshot;
            if (snapshot.Length == 0) return null;
            try
            {
                long session = MissionLifecycleService.ActiveContext?.SessionId ?? 0;
                if (session == 0) return null;

                List<MeleeAttackPointEvents.Entry> interested = null;
                foreach (var entry in snapshot)
                {
                    callingSubscriber = true;
                    try
                    {
                        if (entry.WantsGroup(tribe))
                        {
                            if (interested == null) interested = new List<MeleeAttackPointEvents.Entry>();
                            interested.Add(entry);
                        }
                    }
                    catch (Exception error) { MeleeAttackPointEvents.Report(entry, "demand", error); }
                    finally { callingSubscriber = false; }
                }
                if (interested == null) return null;
                var frame = new MeleeAttackPointCapture(interested, session, command, tribe, building, buildingGlobal);
                MeleeAttackPointNative.Enter();
                current = frame;
                return frame;
            }
            catch (Exception error)
            {
                MeleeAttackPointNative.Report("begin", error);
                return null;
            }
        }

        internal static void End(MeleeAttackPointCapture frame, MeleeAttackPointCapture previous)
        {
            current = previous;
            if (frame != null) MeleeAttackPointNative.Exit();
        }

        internal static void Observe(int tribe, int building, IntPtr context)
        {
            var frame = current;
            if (frame == null) return;
            frame.searchCount++;
            if (frame.searchCount == 1 && frame.tribe == tribe && frame.building == building &&
                context != IntPtr.Zero && context == frame.context)
                frame.decision = Read(context, ListOffset);
        }

        internal MeleeAttackPointObservation Complete(long nativeResult)
        {
            try
            {
                if (MissionLifecycleService.ActiveContext?.SessionId != session) return null;
                MeleeAttackPointResult result = MeleeAttackPointResult.Unknown;
                if (searchCount == 1 && decision != null && tribeGlobal != 0 && tribeGlobal == ReadTribeGlobal(tribe) &&
                    context == GamePathingManagerAPI.Instance.GetPathfindingContextView().Address)
                {
                    var after = Read(context, ListOffset);
                    var tiles = GameTileManagerAPI.Instance;
                    result = Evaluate(after, decision.SameRecords(after), nativeResult,
                        IsCurrentBuilding(), building, tiles.GetStructureLayer().Length,
                        GetBuildingAtTile, IsCardinalPair);
                }
                NativeChoreExecution? verifiedChore = chore.HasValue &&
                    NativeChoreContext.TryCaptureRaw(36, out var running) && chore.Value.Matches(running) ? chore : null;
                return new MeleeAttackPointObservation(invocation, session, command, tribe, tribeGlobal,
                    building, buildingGlobal, result, verifiedChore);
            }
            catch (Exception error)
            {
                MeleeAttackPointNative.Report("complete", error);
                return null;
            }
        }

        internal void Publish(MeleeAttackPointObservation result)
        {
            if (result == null || MissionLifecycleService.ActiveContext?.SessionId != session) return;
            callingSubscriber = true;
            try
            {
                foreach (var observer in observers)
                    try { observer.Observed(result); }
                    catch (Exception error) { MeleeAttackPointEvents.Report(observer, "result", error); }
            }
            finally { callingSubscriber = false; }
        }

        private static uint ReadTribeGlobal(int id)
        {
            var tribes = GameTribeManagerAPI.Instance;
            return id > 0 && tribes.IsValidId(id) && tribes.TryGetTribeById(id, out GameTribe* value) &&
                value != null && value->r_AliveState == AliveState.IsAlive ? value->r_GlobalId : 0;
        }

        private bool IsCurrentBuilding() =>
            buildingGlobal != 0 && BuildingAccess.TryGetById(GameBuildingManagerAPI.Instance, building,
                out GameBuilding* value, out _) && value != null && value->r_AliveState == AliveState.IsAlive &&
            value->r_GlobalId == buildingGlobal;

        private static int GetBuildingAtTile(int tile) => GameTileManagerAPI.Instance.GetTileBuildingId(tile);

        private static bool IsCardinalPair(int approach, int targetTile)
        {
            var tiles = GameTileManagerAPI.Instance;
            var stand = tiles.GetTileVectorFromId(approach);
            var target = tiles.GetTileVectorFromId(targetTile);
            return Math.Abs((int)stand.X - target.X) + Math.Abs((int)stand.Y - target.Y) == 1 &&
                tiles.GetTileId(stand.X, stand.Y) == approach;
        }
    }
}
