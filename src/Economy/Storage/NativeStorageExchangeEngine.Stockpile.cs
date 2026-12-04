using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using APIShared.Goods;

namespace APIShared.Economy
{
    // Commit aperture of a prepared stockpile change. Everything that can fail runs first:
    // context, wallet, the all-or-none marker precondition check and the #197/#198 capacity
    // reservation. The aperture then performs only raw stores (optional gold, sector markers)
    // and the prebuilt publication. The native tile refresh is the caller's post-commit step.
    internal sealed unsafe partial class NativeStorageExchangeEngine
    {
        private static readonly object stockpileWarmSync = new object();
        private static bool stockpileWarmed;

        internal bool TryPublishStockpile(NativeStorageState.PreparedStockpileChange prepared, object world, int playerId,
            int goldDelta, IStockpileSectorAccess access, out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest;
            reason = string.Empty;
            int* cell = null;
            int target = 0;
            bool commit = false;
            StockpileCapacityPublication.Lease capacityLease = default;
            try
            {
                if (prepared == null || access == null || world == null)
                { reason = "A prepared stockpile change, sector access and world are required."; return false; }
                if (!Context(out object current, out reason) || !ReferenceEquals(current, world))
                { if (reason.Length == 0) reason = "The native world changed before publication."; return false; }
                WarmStockpileCommitPath();
                int before = 0;
                if (goldDelta != 0)
                {
                    if (!backend.TryGetGoldCell(playerId, out cell) || cell == null)
                    { reason = "The checked native wallet pointer is unavailable."; return false; }
                    before = *cell;
                    long after = (long)before + goldDelta;
                    if (after < 0)
                    { status = GoodsTransactionStatus.InsufficientStock; reason = "The exchange would leave negative native gold."; return false; }
                    if (after > int.MaxValue)
                    { status = GoodsTransactionStatus.CapacityExceeded; reason = "The exchange would overflow native signed gold."; return false; }
                    target = (int)after;
                }
                // The sector identities and marker preconditions are rechecked against the live
                // records after every managed preparation step, immediately before the aperture.
                if (!access.TryValidate(prepared.Writes, out reason)) return false;
                if (!prepared.IsPrepared || !Context(out object finalWorld, out reason) || !ReferenceEquals(world, finalWorld) ||
                    (cell != null && *cell != before))
                { reason = "The prepared stockpile/world/wallet context changed before publication."; return false; }
                if (!TryReserveCapacity(out capacityLease, out reason)) return false;
                commit = true;
            }
            catch (Exception error)
            {
                status = GoodsTransactionStatus.InvalidRequest;
                reason = "Stockpile exchange preparation failed: " + error.Message;
            }
            finally
            {
                if (!commit)
                    using (capacityLease) prepared?.Dispose();
            }
            if (!commit) return false;
            // Outside the preparation catch: an invariant violation after a raw store must never
            // be reported as an ordinary rejected transaction.
            using (capacityLease)
            using (prepared) PublishGoldMarkersAndClaims(cell, target, access, prepared);
            status = GoodsTransactionStatus.Applied;
            return true;
        }

        // JIT the commit helper and the publication on private scratch state before real payment.
        internal static void WarmStockpileCommitPath()
        {
            lock (stockpileWarmSync)
            {
                if (stockpileWarmed) return;
                var scratch = new NativeStorageState();
                var good = new CustomGoodId("APIShared.Storage.StockpileWarmup", "scratch");
                if (!scratch.TryRegisterStockpile(good, 1, out string reason)) throw new InvalidOperationException(reason);
                StockpileProbe sector = StockpileProbe.FromCounters(1, 1, 1, new int[25], 0, 0, 0, 0);
                GoodsTransactionStatus status = scratch.PrepareStockpileExchange(good, 1, sector, 1, 0, out var prepared, out reason);
                if (status != GoodsTransactionStatus.Applied || prepared == null) throw new InvalidOperationException(reason);
                var noWrites = new ScratchAccess();
                int scratchGold = 0;
                using (prepared) PublishGoldMarkersAndClaims(&scratchGold, 1, noWrites, prepared);
                stockpileWarmed = true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void PublishGoldMarkersAndClaims(int* cell, int target, IStockpileSectorAccess access,
            NativeStorageState.PreparedStockpileChange prepared)
        {
            if (cell != null) *cell = target;
            access.Store(prepared.Writes);
            prepared.Publish();
        }

        // Scratch access for the warm-up: stores nothing.
        private sealed class ScratchAccess : IStockpileSectorAccess
        {
            public bool TryRead(int slot, out StockpileProbe probe) { probe = default; return false; }
            public bool TryReadPlayer(int playerId, List<StockpileProbe> sectors) => false;
            public bool TryValidate(StockpileMarkerWrite[] writes, out string reason) { reason = string.Empty; return true; }
            public void Store(StockpileMarkerWrite[] writes) { }
            public void Refresh(StockpileMarkerWrite[] writes) { }
        }
    }
}
