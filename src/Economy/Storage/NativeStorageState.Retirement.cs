using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Goods;

namespace APIShared.Economy
{
    internal sealed partial class NativeStorageState
    {
        internal bool HasPreparedPublication => activePlan != null || activeCargoPlan != null || activeStockpilePlan != null;

        // Private activation must prove an existing saved identity with no target stock
        // remaining. Both the decoded original and the current owner use this check.
        internal bool TryValidateRetiredTarget(CustomGoodId good, out string reason) =>
            TryValidateRetiredTarget(good, null, out reason);

        internal bool TryValidateRetiredTarget(CustomGoodId good, StoragePool? requiredPool, out string reason)
        {
            if (!TryValidateRetirementGood(good, out reason)) return false;
            if (requiredPool.HasValue && catalog[good].Kind != requiredPool.Value)
            { reason = "The saved retirement good belongs to a different storage pool."; return false; }
            foreach (Row row in published.Rows)
                if (row.Good.Equals(good))
                { reason = "The storage good still has physical stock."; return false; }
            return true;
        }

        private bool TryValidateRetirementGood(CustomGoodId good, out string reason)
        {
            if (!ValidGood(good) || !catalog.ContainsKey(good))
            { reason = "The saved storage good is unknown or invalid."; return false; }
            if (catalog[good].Kind == StoragePool.Stockpile)
            { reason = "Stockpile-sector goods do not support retirement."; return false; }
            foreach (CargoLot lot in cargo.Lots.Values)
                if (lot.Good.Equals(good) && lot.Remaining > 0)
                { reason = "The storage good still has undelivered cargo."; return false; }
            reason = string.Empty; return true;
        }

        // Catalog identities survive the load, reconciliation, import and retirement
        // paths. Only a never-present good can be seeded for a new loaded-map owner.
        // Build through the paired codec so other owners' stock and receipts survive.
        internal bool TryPrepareNewDormantArmory(CustomGoodId good, out NativeStorageState candidate, out string reason)
        {
            candidate = null;
            if (HasPreparedPublication || !ValidGood(good) || catalog.ContainsKey(good))
            { reason = "Loaded-map Armory initialization requires an idle state and a never-present retired key."; return false; }

            try
            {
                Capture(out byte[] goods, out byte[] stores);
                if (!TryRestore(GetRegistrations(), goods, stores, out var next, out reason) ||
                    !next.TryRegisterDormantArmory(good, out reason)) return false;
                candidate = next;
                reason = string.Empty;
                return true;
            }
            catch (Exception error)
            { reason = "Loaded-map Armory catalogue preparation failed: " + error.Message; return false; }
        }

        // Cold preparation only. The runtime owns source/world admission and publishes the
        // returned candidate after its final checks. Neither this owner nor native stock changes.
        // Keep catalog identities and replay/cargo history: deleting them can invalidate the
        // paired codecs or let an expired operation execute again after a later registration.
        internal bool TryRetire(CustomGoodId good, out NativeStorageState candidate, out Row[] retired, out string reason)
        {
            candidate = null; retired = Array.Empty<Row>(); reason = string.Empty;
            if (HasPreparedPublication)
            { reason = "A storage/cargo publication is already prepared."; return false; }
            if (!TryValidateRetirementGood(good, out reason)) return false;

            Row[] before = published.Rows;
            int count = 0;
            foreach (Row row in before) if (row.Good.Equals(good)) count++;
            if (count == 0) { candidate = this; return true; }

            try
            {
                Capture(out byte[] goods, out byte[] stores);
                if (!TryRestore(GetRegistrations(), goods, stores, out NativeStorageState next, out reason)) return false;
                var removed = new Row[count];
                var remaining = new Row[before.Length - count];
                var quantities = new long[9];
                int removedAt = 0, remainingAt = 0;
                foreach (Row row in before)
                {
                    if (row.Good.Equals(good))
                    {
                        removed[removedAt++] = row;
                        quantities[row.Player] += row.Quantity;
                    }
                    else remaining[remainingAt++] = row;
                }
                next.published = BuildPublished(remaining);
                var changes = new List<GoodsChange>(8);
                for (int player = 1; player <= 8; player++)
                {
                    long quantity = quantities[player];
                    if (quantity == 0) continue;
                    if (quantity < 0 || quantity > int.MaxValue)
                        throw new InvalidDataException("Retired storage quantity exceeds its player ledger bound.");
                    changes.Add(new GoodsChange(good, player, -(int)quantity));
                }
                // Reuse ordinary maintenance sequence/terminal-receipt eviction rules. A late
                // refusal, including sequence exhaustion, discards only this private clone.
                if (!next.ApplyLoss(good.OwnerGuid, changes, out reason)) return false;
                next.ValidateLedgerRows();
                next.Capture(out byte[] retiredGoods, out byte[] retiredStores);
                if (!TryRestore(next.GetRegistrations(), retiredGoods, retiredStores, out NativeStorageState restored, out reason))
                    return false;
                candidate = restored; retired = removed; reason = string.Empty; return true;
            }
            catch (Exception error)
            {
                reason = "Native storage retirement preparation failed: " + error.Message;
                return false;
            }
        }
    }
}
