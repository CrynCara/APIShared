using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.Backends.NativeX64;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;

namespace APIShared.Units
{
    // Where a European soldier goes (build 24816905). 0x190CA0 stores no building: the recruit fades out at the campfire as a
    // peasant (state 0x6D, 0x12AD83), becomes the carrier there (alive state 4 -> 0x195D10, which sets +0x708), and the carrier's
    // own handler (types 22..28: 0x13F540, 0x141DA0, 0x143400, 0x145030, 0x146A70, 0x1483F0, 0x1493E0) asks
    //   0xBED20 (buildings = module+0x64CCBB0, player, kind, unitId) -> 1 and the target tile in buildings+0x31B7D0/+0x31B7D4
    // for its parade place by the barracks (kind 0..6 = archer, crossbow, spear, mace, pike, sword, knight; the per-player rows
    // at 0x379D0B0 plus a free-tile ring search) and orders the walk with 0x196280 (state 0x69). In state 0x69 the handler asks
    // again every 40 ticks and walks back when displaced (e.g. 0x13FC28), so a one-time redirect would not hold.
    // The detour answers for AI-owned units marked as a variant whose type row names a RecruitBuilding while the player owns such
    // a building: the target is a parade tile around that building's entrance centre (GameBuilding +0x260/+0x262, the tile 0xBED20
    // itself returns for its special spawn building, 0xBED98..0xBEDB8). Like the native ring search (offset pairs at 0x2DD500,
    // skipping tiles whose path component is 0, 0x50EC690), each unit gets its own tile: its rank is the number of the player's
    // living units of the same variant with a lower unit ID (any state), and it takes the
    // rank-th accepted tile, ring by ring around the entrance (UnitVariantSpawnRules.Offsets). Accepted: inside the map, no
    // building, walkable land (the Script Extender's IsTileWalkableAndUnoccupied), and the path component of the first such tile
    // (so every parade tile is reachable from the others). More units than tiles share tiles again (rank modulo the count).
    // Every other call, and real multiplayer, goes to the Original.
    internal static unsafe class UnitVariantRecruitSpawnNative
    {
        internal const string SiteGroup = "Units.VariantAiRecruitSpawn";
        internal const int SpawnRva = 0xBED20, Displaced = 10, BuildingManagerRva = 0x64CCBB0, TargetX = 0x31B7D0, TargetY = 0x31B7D4;
        internal const int MaxKind = 6, MaxTile = 0x31F; // 0x196280 refuses tiles above 0x31F
        internal const int ParadeState = 0x69, PathComponentRva = 0x50EC690;
        // mov [rsp+8],rbx; mov [rsp+10h],rbp | mov [rsp+20h],rsi; push rdi; push r12..r15; sub rsp,30h
        internal static readonly byte[] Entry = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x6C,0x24,0x10,
            0x48,0x89,0x74,0x24,0x20,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57,0x48,0x83,0xEC,0x30 };
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int SpawnCall(IntPtr buildings, int player, int kind, int unitId);
        internal static readonly NativeDetourBackend Backend = new NativeDetourBackend(
            new NativeDetourOptions { AllowedSchemes = DetourScheme.Indirect, FollowJumps = false });
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static DetourHandle<SpawnCall> spawnHook;
        private static HookTransaction transaction;
        private static ManualLogSource log;
        private static long module;
        /// <summary>Set by UnitVariantValuesRuntime: some type row names a RecruitBuilding (otherwise every call is the Original).</summary>
        internal static volatile bool AnyRecruitBuilding;
        /// <summary>Counters for game tests (read by reflection): parade targets sent to a variant building, and requests of
        /// such units whose player owns no living building of the variant (barracks kept).</summary>
        internal static long EuropeanTargetsRedirected, EuropeanTargetsNoBuilding;
        /// <summary>Parade targets that were not the entrance centre (rank or blocked entrance), and requests that found no accepted
        /// tile around the entrance (the entrance centre was used).</summary>
        internal static long ParadeTilesSpread, ParadeTilesNone;
        /// <summary>Diagnosis: calls while a row names a RecruitBuilding, and where TryRedirect left (caller check, unit, identity, row, mode/AI, tile).</summary>
        internal static long SpawnCalls, LeftCaller, LeftUnit, LeftIdentity, LeftRow, LeftMode, LeftTile;
        internal static bool IsReady => Publication.IsReady;

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(SpawnRva, Displaced, NativeSiteMode.Exclusive),
            new NativeSiteSpan(SpawnRva + Displaced, Entry.Length - Displaced, NativeSiteMode.Observe)
        };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Publication.ThrowIfUnavailable(); if (Publication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("European variant parade targets need the audited native image.");
            if (context.Memory.Length < SpawnRva + Entry.Length) throw new InvalidOperationException("Parade target entry outside image.");
            for (int i = 0; i < Entry.Length; i++)
                if (context.Memory[SpawnRva + i] != Entry[i]) throw new InvalidOperationException("Parade target entry reference bytes differ.");
            module = context.ModuleHandle.ToInt64();
            IntPtr target = context.ModuleHandle + SpawnRva;
            NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)target.ToInt64()), Entry.Length, "European variant parade target", SiteGroup);
            NativeIndirectEntry.VerifyBytes(target, Entry);
            var sites = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            ApiSharedNativeSites.Claim(sites, SiteGroup, Spans(), reason => new InvalidOperationException(reason));
            var candidate = new DetourHandle<SpawnCall>();
            HookTransaction pending = null;
            try
            {
                pending = new HookTransaction(context.Region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                    new HookTransactionOptions { FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true,
                        InstallOnCommit = false, Backend = NativeStartupPatchWindow.Backend(Backend) });
                pending.AddDetour(candidate, HookTarget.FromAddress(unchecked((ulong)target.ToInt64())), (SpawnCall)Spawn);
                CommitResult result = pending.Commit();
                if (!result.IsCompleteSuccess || !candidate.Success) throw new InvalidOperationException("Parade target hook preparation failed.");
                NativeIndirectEntry.Validate(candidate.Hook, target, Entry, Displaced, false);
                Volatile.Write(ref spawnHook, candidate); transaction = pending;
                NativeHookPublication.Enable(pending, result, Publication, typeof(UnitVariantRecruitSpawnNative),
                    () => NativeIndirectEntry.Validate(candidate.Hook, target, Entry, Displaced, true));
                NativeApiLog.Info(log, "European variant parade target hook installed: rva=0xBED20; Indirect/10; process lifetime.");
            }
            catch
            {
                Publication.RollbackUnpublished(pending, () => {
                    ApiSharedNativeSites.Release(sites, SiteGroup);
                    spawnHook = null; transaction = null;
                });
                throw;
            }
        }

        private static int Spawn(IntPtr buildings, int player, int kind, int unitId)
        {
            SpawnCall original = Volatile.Read(ref spawnHook).Original;
            if (!AnyRecruitBuilding || !Publication.IsReady) return original(buildings, player, kind, unitId);
            Interlocked.Increment(ref SpawnCalls);
            try { if (TryRedirect(buildings, player, kind, unitId)) return 1; }
            catch (Exception error)
            {
                RuntimeHealth.Failure(log, "unit-variants/european-parade-target", false, "European variant parade target failed: " + error.Message);
            }
            return original(buildings, player, kind, unitId);
        }

        private static bool TryRedirect(IntPtr buildings, int player, int kind, int unitId)
        {
            if (!UnitVariantSpawnRules.Accepts(buildings.ToInt64() - module, BuildingManagerRva, player, kind)) { Interlocked.Increment(ref LeftCaller); return false; }
            if (!UnitAccess.TryGetById(unitId, out GameUnit* unit, out _) || !UnitAccess.IsReallyAlive(unit) ||
                unit->r_ControllableForPlayerId != player) { Interlocked.Increment(ref LeftUnit); return false; }
            if (!UnitIdentityRuntime.Instance.TryGetAny(unitId, unit->r_GlobalId, out UnitIdentitySnapshot identity)) { Interlocked.Increment(ref LeftIdentity); return false; }
            UnitVariantValues row = UnitVariantValuesRuntime.Row(identity.OwnerGuid, identity.VariantId);
            if (row?.RecruitBuilding == null) { Interlocked.Increment(ref LeftRow); return false; }
            if (MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer == true || !GamePlayerManagerAPI.Instance.IsAIPlayer(player)) { Interlocked.Increment(ref LeftMode); return false; }
            int id = UnitVariantRecruitment.FindBuilding(row.RecruitBuilding, player);
            if (id == 0 || !BuildingAccess.TryGetById(id, out GameBuilding* building, out _) || building == null)
            { Interlocked.Increment(ref EuropeanTargetsNoBuilding); return false; }
            // Entrance centre; buildings without one (e.g. the Bedouin stockade) use their access tile, else the footprint's centre.
            int cx = building->r_EnterCenterTilePositionX, cy = building->r_EnterCenterTilePositionY;
            if (!UnitVariantSpawnRules.ValidTile(cx, cy, MaxTile)) { cx = building->r_TileAccessPositionX; cy = building->r_TileAccessPositionY; }
            if (!UnitVariantSpawnRules.ValidTile(cx, cy, MaxTile))
            {
                int half = (int)building->r_OccupyTileGridSize / 2;
                cx = building->r_TilePositionXBegin + half; cy = building->r_TilePositionYBegin + half;
            }
            if (!UnitVariantSpawnRules.ValidTile(cx, cy, MaxTile))
            {
                if (Interlocked.Increment(ref LeftTile) <= 3)
                    NativeApiLog.Info(log, $"Building {id} of player {player} has no usable parade centre (entrance {building->r_EnterCenterTilePositionX},{building->r_EnterCenterTilePositionY}, access {building->r_TileAccessPositionX},{building->r_TileAccessPositionY}, origin {building->r_TilePositionXBegin},{building->r_TilePositionYBegin}, size {building->r_OccupyTileGridSize}); barracks kept.");
                return false;
            }
            int rank = Rank(identity.OwnerGuid, identity.VariantId, player, unitId);
            int x = cx, y = cy;
            if (TryParadeTile(cx, cy, rank, out int dx, out int dy)) { x = cx + dx; y = cy + dy; if (dx != 0 || dy != 0) Interlocked.Increment(ref ParadeTilesSpread); }
            else Interlocked.Increment(ref ParadeTilesNone);
            *(int*)((byte*)buildings + TargetX) = x;
            *(int*)((byte*)buildings + TargetY) = y;
            if (Interlocked.Increment(ref EuropeanTargetsRedirected) <= 20)
                NativeApiLog.Info(log, $"AI unit {unitId} of player {player} ({identity.OwnerGuid}:{identity.VariantId}, parade kind {kind}): walks to building {id}, parade tile {x},{y} (rank {rank}, entrance {cx},{cy}) instead of the barracks.");
            return true;
        }

        // Number of the player's living (already transformed) units of this variant with a lower unit ID. Every unit, also one away
        // on an attack, keeps its rank, so two units never share a tile while both stand at home (a unit at its place leaves the
        // parade state 0x69, so counting only that state gave nearly every unit rank 0).
        private static int Rank(string owner, string variant, int player, int unitId)
        {
            int rank = 0;
            foreach (UnitIdentitySnapshot member in UnitIdentityRuntime.Instance.Members(owner, variant))
            {
                if (member.UnitId <= 0 || member.UnitId >= unitId || member.IsPendingRecruitment) continue;
                if (!UnitAccess.TryGetById(member.UnitId, out GameUnit* other, out _) || other == null || other->r_GlobalId != member.GlobalId ||
                    !UnitAccess.IsReallyAlive(other) || other->r_ControllableForPlayerId != player) continue;
                rank++;
            }
            return rank;
        }

        // The rank-th accepted tile around the entrance; false when none is accepted.
        private static bool TryParadeTile(int cx, int cy, int rank, out int dx, out int dy)
        {
            GameTileManagerAPI tiles = GameTileManagerAPI.Instance;
            int reference = 0;
            return UnitVariantSpawnRules.TryPick(rank, (ox, oy) =>
            {
                int x = cx + ox, y = cy + oy;
                if (!UnitVariantSpawnRules.ValidTile(x, y, MaxTile) || !tiles.IsTileInsideMapBounds(x, y)) return false;
                int tile = tiles.GetTileId(x, y);
                if (!tiles.IsValidTileId(tile) || !tiles.IsTileWalkableAndUnoccupied(tile)) return false;
                int component = *(short*)(module + PathComponentRva + (long)tile * 2);
                if (component == 0) return false;
                if (reference == 0) reference = component;
                return component == reference;
            }, out dx, out dy);
        }
    }

    // Pure admission rules of the parade target detour.
    internal static class UnitVariantSpawnRules
    {
        // The audited callers pass the building manager, a player 1..8 and a parade kind 0..6.
        internal static bool Accepts(long buildingsRva, int expectedRva, int player, int kind) =>
            buildingsRva == expectedRva && player >= 1 && player <= 8 && kind >= 0 && kind <= UnitVariantRecruitSpawnNative.MaxKind;

        internal static bool ValidTile(int x, int y, int max) => x > 0 && y > 0 && x <= max && y <= max;

        /// <summary>Rings searched around the entrance (ring r = Chebyshev distance r).</summary>
        internal const int MaxRing = 12;
        /// <summary>Parade offsets: the centre, then ring by ring; each ring starts at its top-left corner (-r,-r) and runs along
        /// the top row, down the right column, back along the bottom row and up the left column.</summary>
        internal static readonly (int Dx, int Dy)[] Offsets = BuildOffsets(MaxRing);

        internal static (int, int)[] BuildOffsets(int rings)
        {
            var list = new List<(int, int)> { (0, 0) };
            for (int r = 1; r <= rings; r++)
            {
                for (int x = -r; x < r; x++) list.Add((x, -r));
                for (int y = -r; y < r; y++) list.Add((r, y));
                for (int x = r; x > -r; x--) list.Add((x, r));
                for (int y = r; y > -r; y--) list.Add((-r, y));
            }
            return list.ToArray();
        }

        // The rank-th offset the predicate accepts (in Offsets order); with fewer accepted offsets than rank + 1 the
        // (rank modulo accepted)-th. The predicate is called in Offsets order and must answer the same on the second pass.
        internal static bool TryPick(int rank, Func<int, int, bool> accepts, out int dx, out int dy)
        {
            dx = dy = 0;
            if (rank < 0) rank = 0;
            int accepted = 0;
            foreach (var o in Offsets)
            {
                if (!accepts(o.Dx, o.Dy)) continue;
                if (accepted == rank) { dx = o.Dx; dy = o.Dy; return true; }
                accepted++;
            }
            if (accepted == 0) return false;
            int wanted = rank % accepted, seen = 0;
            foreach (var o in Offsets)
            {
                if (!accepts(o.Dx, o.Dy)) continue;
                if (seen++ == wanted) { dx = o.Dx; dy = o.Dy; return true; }
            }
            return false;
        }
    }
}
