using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Pathfinding
{
    internal static unsafe class GroundPortalMixedNative
    {
        internal const string Site = "Pathfinding.GroundPortalLadder";
        internal const int UnitQueryReturn = 0x196528;
        private const int GroupQueryReturn = 0x11B75A, ProbeQueryReturn = 0x18E3BE;
        private const int UnitContinuationReturn = 0x19654D, GroupContinuationReturn = 0x11B7CC,
            ProbeContinuationReturn = 0x18E3DB;
        private const int EntryRva = 0xDF720, Displaced = 6, TileFlagsRva = 0x48F71B0;
        private const uint CompletedMoatFlag = 0x40000000;
        private const int UnitDirectionOffset = 0x298, SlotCapacity = 50, MapWidth = 800;
        private const ushort LadderInstalledState = 3;
        private const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        private static readonly byte[] Entry = NativeInlineStub.Hex("40574154415541564883EC58");

        private static readonly byte[] UnitQuery = NativeInlineStub.Hex("E8E8C0F4FF668987000900006685C00F8413010000440FBFC8");
        private static readonly byte[] UnitContinuation = NativeInlineStub.Hex("E8D391F4FF668987EC0800006685C00F84EE000000");
        private static readonly byte[] GroupQuery = NativeInlineStub.Hex("E8B66EFCFF418BD785C07552");
        private static readonly byte[] GroupContinuation = NativeInlineStub.Hex("E8543FFCFF85C0");
        private static readonly byte[] ProbeQuery = NativeInlineStub.Hex("E85242F5FF85C00F84A2000000448BC8");
        private static readonly byte[] ProbeContinuation = NativeInlineStub.Hex("E84513F5FF85C00F8485000000");

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int NativeCall(IntPtr manager, int actor, int source, int next);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int AttributedCall(IntPtr manager, ulong actorAndReturnLow, ulong sourceAndReturnHigh, int next);

        private static readonly NativeCall Callback = InvokeUnattributed;
        private static readonly AttributedCall Attributed = InvokeAttributed;
        private static readonly StartupDemandEntry<NativeCall> Owner = new StartupDemandEntry<NativeCall>(
            Site, AuditedHash, EntryRva, Displaced, Entry, Callback, demand => new LadderContinuationBridge(Attributed, demand));

        private static ulong module;
        private static uint imageLength;
        private static volatile bool demand;
        [ThreadStatic] private static Pending pending;

        internal readonly struct Pending
        {
            internal Pending(IntPtr manager, int actor, uint actorGlobal, int player, int source, int target,
                int queryReturn, int continuationReturn, in GroundPortalLadderRoute route)
            {
                Manager = manager;
                Actor = actor;
                ActorGlobal = actorGlobal;
                Player = player;
                Source = source;
                Target = target;
                QueryReturn = queryReturn;
                ContinuationReturn = continuationReturn;
                Route = route;
            }

            internal readonly IntPtr Manager;
            internal readonly int Actor, Player, Source, Target, QueryReturn, ContinuationReturn;
            internal readonly uint ActorGlobal;
            internal readonly GroundPortalLadderRoute Route;
        }

        internal static NativeSiteSpan[] Spans() => Owner.Spans();

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash)
        {
            if (!Owner.Initialize(context, hash)) return;
            module = unchecked((ulong)context.ModuleHandle.ToInt64());
            imageLength = (uint)context.Memory.Length;
        }

        internal static void EnsureInstalled()
        {
            if (Owner.IsReady) return;
            if (!HasWitness(GroupQueryReturn) || !HasWitness(ProbeQueryReturn) || !HasWitness(UnitQueryReturn))
                throw new InvalidOperationException(Site + ": a dry native query/continuation pair differs from the audited image.");
            Owner.EnsureInstalledUnderEngineMonitor();
        }

        internal static void SetDemand(bool enabled)
        {
            if (enabled == demand) return;
            if (enabled)
            {
                Owner.SetDemand(true);
                PclReachabilityNative.SetMixedDemand(true);
            }
            else
            {
                PclReachabilityNative.SetMixedDemand(false);
                Owner.SetDemand(false);
                pending = default;
            }
            demand = enabled;
        }

        internal static void BeginQuery() => pending = default;

        internal static bool TryStage(IntPtr manager, int player, int first, int second, int actor, int queryReturn,
            out Pending plan)
        {
            plan = default;
            if (!demand || actor <= 0 || !GroundPortalNative.IsCanonicalManager(manager) ||
                !GroundPortalRuntime.HasMixedDemand || !HasWitness(queryReturn))
                return false;

            try
            {
                if (!TryReadDryActor(actor, player, first, queryReturn, out GameUnit* unit) ||
                    !GroundPortalRuntime.TryResolveMixed(manager, player, first, second, actor, out GroundPortalLadderRoute route) ||
                    route.NextComponent <= 0 || route.NextComponent > short.MaxValue ||
                    !ValidateLadder(manager, in route, actor, player, out _, out _))
                    return false;

                plan = new Pending(manager, actor, unit->r_GlobalId, player, first, second, queryReturn,
                    ContinuationFor(queryReturn), in route);
                return true;
            }
            catch { return false; }
        }

        internal static void PublishPhase(IntPtr manager)
        {
            *(int*)((byte*)manager + 0x98) = 1;
            *(int*)((byte*)manager + 0xC0) = 1;
        }

        internal static void PublishPending(in Pending plan) => pending = plan;

        internal static bool CanUseLadder(int actor, in PathConnectionRecord ladder)
        {
            return ladder.r_ConnectionClass == PathConnectionClass.LadderClimb &&
                UnitAccess.TryGetById(actor, out GameUnit* unit, out _) && UnitAccess.IsReallyAlive(unit) &&
                APIShared.Pathfinding.UnitPathTraits.CanTypeUseConnection(
                    UnitPathTraits.GetEffectivePathfindingType(unit->r_GlobalId, unit->r_UnitChimp), PathConnectionClass.LadderClimb);
        }

        internal static bool IsInstalledLadder(in PathConnectionRecord record) =>
            UnitAccess.TryGetById(record.r_UnitId, out GameUnit* ladder, out _) &&
            UnitAccess.IsReallyAlive(ladder) && ladder->r_GlobalId == record.r_SubjectGlobalId &&
            ladder->r_UnitChimp == eChimps.CHIMP_TYPE_LADDERMAN && ladder->r_AIState == LadderInstalledState;

        private static bool TryReadDryActor(int actor, int player, int source, int queryReturn, out GameUnit* unit)
        {
            if (!UnitAccess.TryGetById(actor, out unit, out _) || !UnitAccess.IsReallyAlive(unit) ||
                (queryReturn != GroupQueryReturn && unit->r_ControllableForPlayerId != player))
                return false;
            int current = unchecked((int)unit->r_CurrentPositionTileId);
            var regions = GamePathingManagerAPI.Instance.GetPathComponentGrid();
            if ((uint)current >= (uint)regions.Length || !IsDryTile(current) ||
                ReadTile(unit->r_CurrentTilePositionX, unit->r_CurrentTilePositionY) != current) return false;

            int start = current;
            if (queryReturn == UnitQueryReturn &&
                (unit->r_PathPlanStateBitFlags != 0 || unit->r_MovementSubstep != 8))
                start = ReadTile(unit->r_NextTilePositionX2, unit->r_NextTilePositionY2);
            return (uint)start < (uint)regions.Length && regions[start] == source && IsDryTile(start);
        }

        private static bool IsDryTile(int tile)
        {
            ulong offset = TileFlagsRva + (ulong)tile * sizeof(uint);
            return offset + sizeof(uint) <= imageLength && (*(uint*)(module + offset) & CompletedMoatFlag) == 0;
        }

        private static int ReadTile(int x, int y) => (uint)x < MapWidth && (uint)y < MapWidth
            ? GameTileManagerAPI.Instance.GetTileId(x, y) : -1;

        private static bool ValidateLadder(IntPtr manager, in GroundPortalLadderRoute route, int actor, int player,
            out int x, out int y)
        {
            x = y = 0;
            var path = GamePathingManagerAPI.Instance;
            var records = path.GetPathConnectionRecords();
            if (route.Slot <= 0 || route.Slot >= *(int*)manager || (uint)route.Slot >= (uint)records.Length)
                return false;
            ref readonly PathConnectionRecord record = ref records[route.Slot];
            if (record.r_IsActive != 1 || record.r_IsEnabledOrOpen == 0 ||
                record.r_RegisteredUnitCount < 0 || record.r_RegisteredUnitCount >= SlotCapacity ||
                record.r_RecordGlobalId != route.RecordSerial || record.r_SubjectGlobalId != route.SubjectGlobal ||
                !CanUseLadder(actor, in record) ||
                (player != 0 && record.r_OwnerOrAccessPlayerId != player &&
                    !GamePlayerManagerAPI.Instance.IsPlayerAlliedTo(player, record.r_OwnerOrAccessPlayerId)) ||
                !IsInstalledLadder(in record))
                return false;

            int entryTile = route.Forward ? record.r_EntryTileId : record.r_ExitTileId;
            int exitTile = route.Forward ? record.r_ExitTileId : record.r_EntryTileId;
            int entryRegion = route.Forward ? record.r_PathComponentA : record.r_PathComponentB;
            int exitRegion = route.Forward ? record.r_PathComponentB : record.r_PathComponentA;
            x = route.Forward ? record.r_EntryTilePositionX : record.r_ExitTilePositionX;
            y = route.Forward ? record.r_EntryTilePositionY : record.r_ExitTilePositionY;
            int exitX = route.Forward ? record.r_ExitTilePositionX : record.r_EntryTilePositionX;
            int exitY = route.Forward ? record.r_ExitTilePositionY : record.r_EntryTilePositionY;
            var regions = path.GetPathComponentGrid();
            return entryTile == route.EntryTile && exitTile == route.ExitTile &&
                (uint)entryTile < (uint)regions.Length && (uint)exitTile < (uint)regions.Length &&
                entryRegion > 0 && exitRegion > 0 && entryRegion == route.EntryComponent && exitRegion == route.ExitComponent &&
                regions[entryTile] == entryRegion && regions[exitTile] == exitRegion &&
                ReadTile(x, y) == entryTile && ReadTile(exitX, exitY) == exitTile;
        }

        private static int InvokeUnattributed(IntPtr manager, int actor, int source, int next) =>
            Owner.Original(manager, actor, source, next);

        private static int InvokeAttributed(IntPtr manager, ulong actorAndReturnLow, ulong sourceAndReturnHigh, int next)
        {
            ulong address = PclReachabilityNative.UnpackReturnAddress(actorAndReturnLow, sourceAndReturnHigh);
            int actor = unchecked((int)actorAndReturnLow), source = unchecked((int)sourceAndReturnHigh);
            ulong offset = unchecked(address - module);
            int returnRva = offset < imageLength ? (int)offset : -1;
            Pending plan = pending;
            if (plan.Actor == 0)
                return Owner.Original(manager, actor, source, next);

            pending = default;
            if (plan.ContinuationReturn != returnRva)
                return Owner.Original(manager, actor, source, next);

            try
            {
                if (plan.Manager != manager || plan.Actor != actor || plan.Source != source ||
                    plan.Route.NextComponent != next || !HasWitness(plan.QueryReturn) ||
                    !GroundPortalRuntime.IsMixedRouteCurrent(manager, plan.Route.Session, plan.Route.Generation, plan.Route.Publication) ||
                    !TryReadDryActor(actor, plan.Player, source, plan.QueryReturn, out GameUnit* unit) ||
                    unit->r_GlobalId != plan.ActorGlobal ||
                    !ValidateLadder(manager, in plan.Route, actor, plan.Player, out int x, out int y))
                    return 0;

                *(ushort*)((byte*)unit + UnitDirectionOffset) = plan.Route.Forward ? (ushort)0 : (ushort)1;
                *(int*)((byte*)manager + 0x18) = x;
                *(int*)((byte*)manager + 0x1C) = y;
                if (returnRva == ProbeContinuationReturn)
                    GroundPortalLadderProbe.Record(actor, source, plan.Target, in plan.Route);
                return plan.Route.Slot;
            }
            catch { return 0; }
        }

        internal static bool IsDryQuery(int queryReturn) => ContinuationFor(queryReturn) != 0;

        private static int ContinuationFor(int queryReturn)
        {
            if (queryReturn == UnitQueryReturn) return UnitContinuationReturn;
            if (queryReturn == GroupQueryReturn) return GroupContinuationReturn;
            return queryReturn == ProbeQueryReturn ? ProbeContinuationReturn : 0;
        }

        private static bool HasWitness(int queryReturn)
        {
            if (queryReturn == UnitQueryReturn) return Window(UnitQueryReturn, UnitQuery) && Window(UnitContinuationReturn, UnitContinuation);
            if (queryReturn == GroupQueryReturn) return Window(GroupQueryReturn, GroupQuery) && Window(GroupContinuationReturn, GroupContinuation);
            return queryReturn == ProbeQueryReturn && Window(ProbeQueryReturn, ProbeQuery) && Window(ProbeContinuationReturn, ProbeContinuation);
        }

        private static bool Window(int returnRva, ReadOnlySpan<byte> expected) =>
            module != 0 && (ulong)(returnRva - 5) + (uint)expected.Length <= imageLength &&
            new ReadOnlySpan<byte>((void*)(module + (uint)(returnRva - 5)), expected.Length).SequenceEqual(expected);
    }
}
