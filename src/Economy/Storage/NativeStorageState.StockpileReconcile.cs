using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Economy
{
    // How the APIShared record of a loaded world was delivered, for stockpile activation.
    internal enum StockpileLoadKind
    {
        // A readable record of the matching mission session; its claims are authoritative.
        Restored = 1,
        // NoRecord/OutOfScope of the matching session: this world has no claims at all.
        Absent = 2,
        // Unreadable, TooNew, corrupt or another session: nothing may be decided or written.
        Blocked = 3,
    }

    // Result of a load-time decision. Writes are in ascending slot order. Candidate is null
    // only for a blocked record, which must keep every native marker untouched.
    internal sealed class StockpileActivation
    {
        internal static readonly StockpileActivation BlockedRecord = new StockpileActivation(null, Array.Empty<StockpileMarkerWrite>(), 0, 0, 0, 0, true);
        internal StockpileActivation(NativeStorageState candidate, StockpileMarkerWrite[] writes, int bound, int reapplied, int lost, int released, bool blocked)
        { Candidate = candidate; Writes = writes; Bound = bound; Reapplied = reapplied; Lost = lost; Released = released; Blocked = blocked; }
        internal NativeStorageState Candidate { get; }
        internal StockpileMarkerWrite[] Writes { get; }
        internal int Bound { get; }
        internal int Reapplied { get; }
        internal int Lost { get; }
        internal int Released { get; }
        internal bool Blocked { get; }
    }

    internal sealed partial class NativeStorageState
    {
        private static readonly StockpileMarkerWrite[] NoMarkerWrites = Array.Empty<StockpileMarkerWrite>();

        // Per-tick integrity pass over the published claims, ascending slot. The common case
        // (every signature intact) allocates nothing and returns this owner without writes.
        //   intact marker                         -> nothing
        //   marker with RES cleared               -> rewrite RES only, no loss
        //   same identity, all counters zero      -> repair (rewrite the marker), no loss
        //   same identity, any counter nonzero    -> loss, claim removed, no native write
        //   same GlobalId/slot, another owner     -> loss; release the marker if still intact
        //   dead, other type or other GlobalId    -> loss, no native write
        // Losses consume owner sequences exactly like pooled reconciliation (one per owner
        // batch, ordinal owner, then good, then player); repairs consume none.
        internal bool ReconcileStockpile(Func<int, StockpileProbe> probe, out NativeStorageState candidate,
            out StockpileMarkerWrite[] writes, out string reason)
        {
            candidate = this; writes = NoMarkerWrites; reason = string.Empty;
            if (HasPreparedPublication) { reason = "An exchange is prepared."; return false; }
            if (probe == null) { reason = "A native sector probe is required."; return false; }
            StockpileClaim[] claims = stockpile.Claims;
            try
            {
                for (int i = 0; i < claims.Length; i++)
                {
                    StockpileClaim claim = claims[i];
                    StockpileProbe current = probe(claim.Slot);
                    if (!current.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) || current.State != StockpileSectorState.Marked)
                        return ReconcileStockpileChanged(probe, i, current, out candidate, out writes, out reason);
                }
                return true;
            }
            catch (Exception error)
            { candidate = this; writes = NoMarkerWrites; reason = "Stockpile reconciliation failed: " + error.Message; return false; }
        }

        private bool ReconcileStockpileChanged(Func<int, StockpileProbe> probe, int first, StockpileProbe firstProbe,
            out NativeStorageState candidate, out StockpileMarkerWrite[] writes, out string reason)
        {
            candidate = this; writes = NoMarkerWrites;
            StockpileClaim[] claims = stockpile.Claims;
            var kept = new List<StockpileClaim>(claims.Length);
            var planned = new List<StockpileMarkerWrite>();
            var losses = new SortedDictionary<GoodPlayer, long>(GoodPlayerOrder.Instance);
            for (int i = 0; i < claims.Length; i++)
            {
                StockpileClaim claim = claims[i];
                if (i < first) { kept.Add(claim); continue; }
                // The warm pass already read the first changed slot; never read it twice.
                StockpileProbe current = i == first ? firstProbe : probe(claim.Slot);
                if (current.SameIdentity(claim.Slot, claim.GlobalId, claim.Player))
                {
                    StockpileSectorState state = current.State;
                    if (state == StockpileSectorState.Marked) { kept.Add(claim); continue; }
                    if (state == StockpileSectorState.MarkedWithoutReservation)
                    { kept.Add(claim); planned.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Reservation)); continue; }
                    if (current.CounterTotal == 0)
                    {
                        kept.Add(claim);
                        planned.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Apply, GetStockpileVisualCode(claim.Good, claim.Quantity)));
                        continue;
                    }
                }
                else if (current.IsLive && current.Slot == claim.Slot && current.GlobalId == claim.GlobalId && current.HasMarker)
                    planned.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Release));
                AddLoss(losses, claim);
            }
            if (losses.Count == 0) { writes = planned.ToArray(); reason = string.Empty; return true; }
            if (!TryCloneWithStockpileLosses(kept, losses, out candidate, out reason)) { candidate = this; return false; }
            writes = planned.ToArray(); return true;
        }

        // Load-time decision for the activated world (matching mission session, before the first
        // tick, under the engine monitor). restored is the validated candidate for Restored, an
        // empty registered state for Absent, and ignored for Blocked. Every goods-yard slot is
        // probed once (cold path).
        //   saved claim, same identity, marker intact      -> bind (RES rewrite if cleared)
        //   saved claim, same identity, NativeEmpty        -> re-apply marker, bind
        //   saved claim, anything else                     -> loss (sequence consumed)
        //   marker without a bound saved claim             -> orphan: release
        //   blocked record                                 -> no decision and no native write
        // Claims of owners not registered in this session (dormant) are bound the same way:
        // their marker and row remain and keep consuming the sector.
        internal static bool TryPlanStockpileActivation(StockpileLoadKind kind, NativeStorageState restored,
            Func<int, StockpileProbe> probe, out StockpileActivation plan, out string reason)
        {
            plan = null; reason = string.Empty;
            if (kind == StockpileLoadKind.Blocked) { plan = StockpileActivation.BlockedRecord; return true; }
            if ((kind != StockpileLoadKind.Restored && kind != StockpileLoadKind.Absent) || restored == null || probe == null)
            { reason = "A restored or empty state and a sector probe are required."; return false; }
            if (restored.HasPreparedPublication) { reason = "An exchange is prepared."; return false; }
            if (kind == StockpileLoadKind.Absent && (restored.HasStockpileClaims || restored.HasRows))
            { reason = "An absent record cannot carry physical claims."; return false; }
            try
            {
                StockpileClaim[] claims = restored.stockpile.Claims;
                var bound = new bool[BuildingSlots];
                var kept = new List<StockpileClaim>(claims.Length);
                var writes = new List<StockpileMarkerWrite>();
                var losses = new SortedDictionary<GoodPlayer, long>(GoodPlayerOrder.Instance);
                int reapplied = 0, released = 0;
                foreach (StockpileClaim claim in claims)
                {
                    StockpileProbe current = probe(claim.Slot);
                    if (current.SameIdentity(claim.Slot, claim.GlobalId, claim.Player))
                    {
                        StockpileSectorState state = current.State;
                        if (state == StockpileSectorState.Marked || state == StockpileSectorState.MarkedWithoutReservation ||
                            state == StockpileSectorState.NativeEmpty)
                        {
                            kept.Add(claim); bound[claim.Slot] = true;
                            int code = restored.GetStockpileVisualCode(claim.Good, claim.Quantity);
                            if (state == StockpileSectorState.NativeEmpty)
                            { writes.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Apply, code)); reapplied++; }
                            // A hidden marker (with or without its reservation) or a visible
                            // marker of another look adopts the good's current look.
                            else if (current.VisualCode != code)
                                writes.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Visual, code));
                            continue;
                        }
                    }
                    AddLoss(losses, claim);
                }
                for (int slot = 1; slot < BuildingSlots; slot++)
                {
                    if (bound[slot]) continue;
                    StockpileProbe current = probe(slot);
                    if (current.Slot == slot && current.HasMarker)
                    { writes.Add(StockpileMarkerWrite.For(current, StockpileMarkerOperation.Release)); released++; }
                }
                writes.Sort(WriteBySlot.Instance);
                NativeStorageState candidate = restored;
                if (losses.Count != 0 && !restored.TryCloneWithStockpileLosses(kept, losses, out candidate, out reason)) return false;
                int lost = claims.Length - kept.Count;
                plan = new StockpileActivation(candidate, writes.ToArray(), kept.Count, reapplied, lost, released, false);
                return true;
            }
            catch (Exception error)
            { reason = "Stockpile activation failed: " + error.Message; return false; }
        }

        private static void AddLoss(SortedDictionary<GoodPlayer, long> losses, StockpileClaim claim)
        {
            var key = new GoodPlayer(claim.Good, claim.Player);
            losses.TryGetValue(key, out long quantity); losses[key] = quantity + claim.Quantity;
        }

        // Cold path shared by tick reconciliation and activation: a private clone through the
        // paired codec, the reduced claim table and owner-batched ledger losses.
        private bool TryCloneWithStockpileLosses(List<StockpileClaim> kept, SortedDictionary<GoodPlayer, long> losses,
            out NativeStorageState candidate, out string reason)
        {
            candidate = null;
            Capture(out byte[] goods, out byte[] stores);
            if (!TryRestore(GetRegistrations(), goods, stores, out NativeStorageState next, out reason)) return false;
            next.stockpile = StockpileTable.Build(kept.ToArray());
            if (!next.ApplyLosses(losses, out reason)) return false;
            next.ValidateLedgerRows();
            candidate = next; reason = string.Empty; return true;
        }
    }
}
