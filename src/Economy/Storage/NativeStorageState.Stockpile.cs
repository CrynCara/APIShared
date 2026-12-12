using System;
using System.Collections.Generic;
using System.IO;
using APIShared.Goods;

namespace APIShared.Economy
{
    // Whole-sector stockpile claims share this owner's ledger, catalog, owner sequence streams,
    // receipt journal and save record with the pooled Armory/Granary rows, but use their own
    // immutable claim table. A claim is one (good, sector) pair: one good of one owner per
    // goods-yard sector, never mixed with native goods. Every method here is pure; the runtime
    // supplies StockpileProbe reads and performs the returned marker writes. The engine monitor
    // serializes all mutation; only IsStockpileClaimed/GetStockpileClaim are lock-free reads.
    internal sealed partial class NativeStorageState
    {
        internal const int MaximumStockpileSectorsPerExchange = 64;
        // Stockpile data is an optional section of the one storage schema, not a new schema:
        // the stores entry keeps schema 1 (no cargo) or 2 (cargo) and appends the stockpile
        // section only when the catalog holds a stockpile good. Such a record declares 4/4 so
        // older readers report TooNew; worlds without one stay byte-identical at 1/1 or 2/2,
        // and the protected cohort stays 3/3 (it refuses stockpile data).
        private volatile StockpileTable stockpile = StockpileTable.Empty;
        private PreparedStockpileChange activeStockpilePlan;

        internal bool HasStockpileClaims => stockpile.Claims.Length != 0;
        // Record version that marks a stores entry carrying the STK1 section. Older readers
        // (reader 2 and the protected reader 3) then report TooNew and keep the bytes.
        internal const int StockpileRecordVersion = 4;
        // The protected writer's container: 3/3 without the stockpile section, 5/5 with it. Both
        // the ordinary reader (4) and an older protected reader (3) report 5 TooNew and keep it.
        internal const int ProtectedRecordVersion = 3, ProtectedStockpileRecordVersion = 5;
        internal int ProtectedContainerVersion => HasStockpileCatalog ? ProtectedStockpileRecordVersion : ProtectedRecordVersion;
        // Version/minimum reader this state needs: 4/4 with the stockpile section, else the stores schema.
        internal int RecordVersion => HasStockpileCatalog ? StockpileRecordVersion : StoresSchema;
        // Whether the restored stores bytes carried the STK1 section (before current registrations).
        internal bool RestoredStockpileSection { get; private set; }
        // Whether the saved stores entry carries the stockpile section (claims need a catalog entry).
        internal bool HasStockpileCatalog
        {
            get
            {
                foreach (CatalogEntry entry in catalog.Values) if (entry.Kind == StoragePool.Stockpile) return true;
                return false;
            }
        }
        internal bool HasStockpileData
        {
            get
            {
                if (stockpile.Claims.Length != 0) return true;
                foreach (CatalogEntry entry in catalog.Values) if (entry.Kind == StoragePool.Stockpile) return true;
                return false;
            }
        }
        internal int StockpileClaimCount => stockpile.Claims.Length;
        internal object StockpilePublicationIdentity => stockpile;

        // Initialized-startup registration. The stack size (1..1000 units per sector) is fixed for
        // the process: re-registering an active good with another size refuses. A saved (dormant)
        // entry adopts the current size; quantities above it stay as overfull claims.
        internal bool TryRegisterStockpile(CustomGoodId good, int stackSize, out string reason) =>
            TryRegisterStockpile(good, stackSize, StockpileMarker.PadVisualCode, out reason);

        // The visual code (2..258, the visible marker's MAX) is fixed for the process like the
        // stack size; a saved dormant entry adopts the current code and the load activation
        // rewrites intact markers of that good to it.
        internal bool TryRegisterStockpile(CustomGoodId good, int stackSize, int visualCode, out string reason)
        {
            if (HasPreparedPublication) { reason = "An exchange is prepared."; return false; }
            if (!ValidGood(good)) { reason = "Invalid storage good."; return false; }
            if (stackSize < StockpileMarker.MinimumStackSize || stackSize > StockpileMarker.MaximumStackSize)
            { reason = "The stockpile stack size must be 1 to 1000 units per sector."; return false; }
            if (!StockpileMarker.IsLookCode(visualCode))
            { reason = "The stockpile look must be a visual code of 2 to 258 or a fill look."; return false; }
            if (catalog.TryGetValue(good, out CatalogEntry prior))
            {
                if (prior.Kind != StoragePool.Stockpile) { reason = "The storage pool for this good changed."; return false; }
                if (prior.Active && prior.StackSize != stackSize) { reason = "The stockpile stack size for this good changed."; return false; }
                if (prior.Active && prior.VisualCode != visualCode) { reason = "The stockpile look for this good changed."; return false; }
                catalog[good] = new CatalogEntry(StoragePool.Stockpile, true, stackSize, visualCode); reason = string.Empty; return true;
            }
            return TryAddCatalogGood(good, StoragePool.Stockpile, true, out reason, stackSize, visualCode);
        }

        internal bool TryGetStockpileStackSize(CustomGoodId good, out int stackSize)
        {
            bool found = catalog.TryGetValue(good, out CatalogEntry entry) && entry.Kind == StoragePool.Stockpile;
            stackSize = found ? entry.StackSize : 0;
            return found;
        }

        // Current (or saved, for a dormant good) visual code; the pad for an unknown good.
        // A fill look resolves to the level of `quantity` (default: a full sector).
        internal int GetStockpileVisualCode(CustomGoodId good, int quantity = int.MaxValue) =>
            catalog.TryGetValue(good, out CatalogEntry entry) && entry.Kind == StoragePool.Stockpile &&
            StockpileMarker.IsLookCode(entry.VisualCode) ? StockpileMarker.ResolveLook(entry.VisualCode, quantity, entry.StackSize) : StockpileMarker.PadVisualCode;

        // Committed quantity of this good in the exact sector (slot, GlobalId, owner); zero for
        // an unclaimed sector or another good's claim. False only for an unregistered good.
        internal bool TryGetStockpileQuantity(CustomGoodId good, StockpileProbe sector, out int quantity, out string reason)
        {
            quantity = 0;
            if (!catalog.TryGetValue(good, out CatalogEntry entry) || entry.Kind != StoragePool.Stockpile)
            { reason = "This stockpile good is not registered."; return false; }
            if (TryGetStockpileClaim(sector.Slot, out StockpileClaim claim) && claim.Good.Equals(good) &&
                claim.GlobalId == sector.GlobalId && claim.Player == sector.PlayerId)
                quantity = claim.Quantity;
            reason = string.Empty; return true;
        }

        // Retained-receipt check before maintenance (as ProbeExchangeReceipt for pooled rows):
        // a sequence at or below the watermark is answered by the ledger alone. True when the
        // ledger decided (AlreadyApplied, Conflict, ExpiredOperation); nothing is prepared.
        internal bool ProbeStockpileReceipt(CustomGoodId good, long ownerSequence, StockpileProbe sector, int? playerId,
            int quantityDelta, int goldDelta, out GoodsTransactionStatus status, out string reason)
        {
            status = GoodsTransactionStatus.InvalidRequest; reason = string.Empty;
            if (ownerSequence <= 0 || ownerSequence > ledger.LastSequence(good.OwnerGuid)) return false;
            PreparedStockpileChange unpublished;
            status = playerId.HasValue
                ? PrepareStockpilePlayerExchange(good, ownerSequence, playerId.Value, quantityDelta, goldDelta,
                    Array.Empty<StockpileProbe>(), out unpublished, out reason)
                : PrepareStockpileExchange(good, ownerSequence, sector, quantityDelta, goldDelta, out unpublished, out reason);
            unpublished?.Dispose();
            return status == GoodsTransactionStatus.AlreadyApplied || status == GoodsTransactionStatus.Conflict ||
                status == GoodsTransactionStatus.ExpiredOperation;
        }

        // Lock-free hook read: the 4000-entry table is immutable after publication.
        internal bool IsStockpileClaimed(int slot) =>
            slot > 0 && slot < BuildingSlots && stockpile.Index[slot].Quantity != 0;

        // Lock-free hook read of one exact sector (slot and GlobalId). A slot that was reused for a
        // new building since the claim was published is not claimed; the tick reconciles it.
        internal bool IsStockpileClaimed(int slot, uint globalId)
        {
            if (slot <= 0 || slot >= BuildingSlots || globalId == 0) return false;
            StockpileTable table = stockpile;
            StockpileIndexEntry entry = table.Index[slot];
            return entry.Quantity != 0 && table.Claims[entry.Position].GlobalId == globalId;
        }

        internal bool TryGetStockpileClaim(int slot, out StockpileClaim claim)
        {
            claim = default;
            if (slot <= 0 || slot >= BuildingSlots) return false;
            StockpileTable table = stockpile;
            int position = table.Index[slot].Position;
            if (table.Index[slot].Quantity == 0) return false;
            claim = table.Claims[position]; return true;
        }

        internal StockpileClaim[] GetStockpileClaims() => (StockpileClaim[])stockpile.Claims.Clone();

        // ------------------------------------------------------------------ sector exchange

        // Exact sector. +quantity deposits (first claiming an unclaimed NativeEmpty sector of
        // the sector's owner), -quantity withdraws; reaching zero releases the claim. The whole
        // lot or nothing. The ledger decides retry/conflict/expiry before live validation.
        internal GoodsTransactionStatus PrepareStockpileExchange(CustomGoodId good, long ownerSequence, StockpileProbe sector,
            int quantityDelta, int goldDelta, out PreparedStockpileChange prepared, out string reason)
        {
            prepared = null; reason = string.Empty;
            if (!StockpileCanPrepare(good, quantityDelta, out CatalogEntry registration, out GoodsTransactionStatus refusal, out reason)) return refusal;
            var changes = new[] { new GoodsChange(good, sector.PlayerId, quantityDelta) };
            GoodsTransactionStatus status = ledger.ForOwner(good.OwnerGuid).PrepareNative(ownerSequence, changes,
                SectorIntent(sector, goldDelta), out CustomGoodsInventory.PreparedGoodsCommit lease);
            if (status != GoodsTransactionStatus.Applied) { lease?.Dispose(); return status; }
            try
            {
                if (lease == null || !lease.IsPrepared)
                    return Reject(GoodsTransactionStatus.InvalidRequest, "The ledger did not prepare an exchange.", out reason);
                StockpileTable before = stockpile;
                var delta = new SectorDelta(sector, quantityDelta);
                status = ResolveSector(good, registration.StackSize, before, ref delta, out reason);
                if (status != GoodsTransactionStatus.Applied) return status;
                return Commit(before, new[] { delta }, ref lease, out prepared, out reason);
            }
            finally { lease?.Dispose(); }
        }

        // ------------------------------------------------------------------ player exchange

        // Player-level, native-like distribution over the caller's current probes of that
        // player's goods-yard sectors. Deposit: partial claims of this good, then unclaimed
        // NativeEmpty sectors, each in ascending slot. Withdraw: smallest claimed piles first,
        // then ascending slot. All or none; at most 64 sectors. The receipt identity is the
        // request (player, signed quantity, gold), not the resolved distribution, so an
        // identical retry after publication returns AlreadyApplied even though the sectors moved.
        internal GoodsTransactionStatus PrepareStockpilePlayerExchange(CustomGoodId good, long ownerSequence, int playerId,
            int quantityDelta, int goldDelta, IReadOnlyList<StockpileProbe> sectors, out PreparedStockpileChange prepared, out string reason)
        {
            prepared = null; reason = string.Empty;
            if (!StockpileCanPrepare(good, quantityDelta, out CatalogEntry registration, out GoodsTransactionStatus refusal, out reason)) return refusal;
            if (playerId < 1 || playerId > 8)
                return Reject(GoodsTransactionStatus.InvalidRequest, "A player 1-8 is required.", out reason);
            var changes = new[] { new GoodsChange(good, playerId, quantityDelta) };
            GoodsTransactionStatus status = ledger.ForOwner(good.OwnerGuid).PrepareNative(ownerSequence, changes,
                PlayerIntent(playerId, goldDelta), out CustomGoodsInventory.PreparedGoodsCommit lease);
            if (status != GoodsTransactionStatus.Applied) { lease?.Dispose(); return status; }
            try
            {
                if (lease == null || !lease.IsPrepared)
                    return Reject(GoodsTransactionStatus.InvalidRequest, "The ledger did not prepare an exchange.", out reason);
                if (sectors == null) return Reject(GoodsTransactionStatus.InvalidRequest, "Current sector probes are required.", out reason);
                StockpileTable before = stockpile;
                status = Distribute(good, registration.StackSize, playerId, quantityDelta, sectors, before, out SectorDelta[] deltas, out reason);
                if (status != GoodsTransactionStatus.Applied) return status;
                return Commit(before, deltas, ref lease, out prepared, out reason);
            }
            finally { lease?.Dispose(); }
        }

        private GoodsTransactionStatus Distribute(CustomGoodId good, int stack, int playerId, int quantityDelta,
            IReadOnlyList<StockpileProbe> sectors, StockpileTable before, out SectorDelta[] deltas, out string reason)
        {
            deltas = null;
            var own = new List<Candidate>();
            var empty = new List<Candidate>();
            var seen = new HashSet<int>();
            for (int i = 0; i < sectors.Count; i++)
            {
                StockpileProbe sector = sectors[i];
                if (!sector.IsLive || sector.PlayerId != playerId) continue;
                if (!seen.Add(sector.Slot))
                    return Reject(GoodsTransactionStatus.InvalidRequest, "A goods-yard sector appears more than once.", out reason);
                StockpileIndexEntry entry = before.Index[sector.Slot];
                if (entry.Quantity != 0)
                {
                    StockpileClaim claim = before.Claims[entry.Position];
                    if (!claim.Good.Equals(good)) continue;
                    if (!sector.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) || !sector.HasMarker)
                        return Reject(GoodsTransactionStatus.InvalidRequest, "A claimed sector requires reconciliation.", out reason);
                    own.Add(new Candidate(sector, claim.Quantity));
                }
                else if (sector.State == StockpileSectorState.NativeEmpty) empty.Add(new Candidate(sector, 0));
            }
            var result = new List<SectorDelta>();
            long remaining = Math.Abs((long)quantityDelta);
            if (quantityDelta > 0)
            {
                own.Sort(CandidateBySlot.Instance); empty.Sort(CandidateBySlot.Instance);
                foreach (Candidate candidate in own)
                {
                    if (remaining == 0) break;
                    long room = stack - (long)candidate.Quantity;
                    if (room <= 0) continue;
                    int moved = (int)Math.Min(room, remaining);
                    result.Add(new SectorDelta(candidate.Sector, moved)); remaining -= moved;
                }
                foreach (Candidate candidate in empty)
                {
                    if (remaining == 0) break;
                    int moved = (int)Math.Min(stack, remaining);
                    result.Add(new SectorDelta(candidate.Sector, moved)); remaining -= moved;
                }
                if (remaining != 0)
                    return Reject(GoodsTransactionStatus.CapacityExceeded, "The player's goods-yard sectors cannot hold this deposit.", out reason);
            }
            else
            {
                own.Sort(CandidateBySmallestPile.Instance);
                foreach (Candidate candidate in own)
                {
                    if (remaining == 0) break;
                    int moved = (int)Math.Min(candidate.Quantity, remaining);
                    result.Add(new SectorDelta(candidate.Sector, -moved)); remaining -= moved;
                }
                if (remaining != 0)
                    return Reject(GoodsTransactionStatus.InsufficientStock, "The player's claimed sectors do not contain enough of the good.", out reason);
            }
            if (result.Count > MaximumStockpileSectorsPerExchange)
                return Reject(GoodsTransactionStatus.LimitReached, "A player exchange may change at most 64 sectors.", out reason);
            deltas = new SectorDelta[result.Count];
            for (int i = 0; i < deltas.Length; i++)
            {
                SectorDelta delta = result[i];
                GoodsTransactionStatus status = ResolveSector(good, stack, before, ref delta, out reason);
                if (status != GoodsTransactionStatus.Applied) return status;
                deltas[i] = delta;
            }
            reason = string.Empty; return GoodsTransactionStatus.Applied;
        }

        // Validates one sector change against the published claim and the live native state and
        // decides the marker write. Applies to exact-sector and distributed player changes.
        private GoodsTransactionStatus ResolveSector(CustomGoodId good, int stack, StockpileTable before,
            ref SectorDelta delta, out string reason)
        {
            StockpileProbe sector = delta.Sector;
            StockpileSectorState state = sector.State;
            if (state == StockpileSectorState.Unavailable)
                return Reject(GoodsTransactionStatus.InvalidRequest, "The sector is not a live, owned goods-yard sector.", out reason);
            StockpileIndexEntry entry = before.Index[sector.Slot];
            if (entry.Quantity != 0)
            {
                StockpileClaim claim = before.Claims[entry.Position];
                if (!sector.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) || !sector.HasMarker)
                    return Reject(GoodsTransactionStatus.InvalidRequest, "The claimed sector requires reconciliation.", out reason);
                if (!claim.Good.Equals(good))
                    return Reject(GoodsTransactionStatus.InvalidRequest, "Another good owns this stockpile sector.", out reason);
                long next = (long)claim.Quantity + delta.Quantity;
                if (next < 0)
                    return Reject(GoodsTransactionStatus.InsufficientStock, "This sector does not contain enough of the good.", out reason);
                // Overfull claims (a smaller stack size than when they were saved) only drain.
                if (delta.Quantity > 0 && next > stack)
                    return Reject(GoodsTransactionStatus.CapacityExceeded, "The sector's stack size does not hold this deposit.", out reason);
                // A fill look rewrites MAX when the quantity crosses a level.
                StockpileMarkerOperation op = next == 0 ? StockpileMarkerOperation.Release :
                    GetStockpileVisualCode(good, claim.Quantity) != GetStockpileVisualCode(good, (int)next) ? StockpileMarkerOperation.Visual :
                    StockpileMarkerOperation.None;
                delta = delta.Resolved(good, (int)next, op);
                reason = string.Empty; return GoodsTransactionStatus.Applied;
            }
            if (delta.Quantity < 0)
                return Reject(GoodsTransactionStatus.InsufficientStock, "This sector does not contain the good.", out reason);
            switch (state)
            {
                case StockpileSectorState.NativeEmpty:
                    if (delta.Quantity > stack)
                        return Reject(GoodsTransactionStatus.CapacityExceeded, "The sector's stack size does not hold this deposit.", out reason);
                    delta = delta.Resolved(good, delta.Quantity, StockpileMarkerOperation.Apply);
                    reason = string.Empty; return GoodsTransactionStatus.Applied;
                case StockpileSectorState.NativeGoods:
                    return Reject(GoodsTransactionStatus.CapacityExceeded, "Native goods occupy this sector.", out reason);
                default:
                    return Reject(GoodsTransactionStatus.InvalidRequest, "The sector carries unknown or unpublished marker data.", out reason);
            }
        }

        private GoodsTransactionStatus Commit(StockpileTable before, SectorDelta[] deltas,
            ref CustomGoodsInventory.PreparedGoodsCommit lease, out PreparedStockpileChange prepared, out string reason)
        {
            prepared = null;
            var changed = new Dictionary<int, SectorDelta>(deltas.Length);
            var writes = new List<StockpileMarkerWrite>(deltas.Length);
            var claims = new List<StockpileClaim>(before.Claims.Length + deltas.Length);
            foreach (SectorDelta delta in deltas)
            {
                if (changed.ContainsKey(delta.Sector.Slot))
                    return Reject(GoodsTransactionStatus.InvalidRequest, "A sector appears more than once.", out reason);
                changed.Add(delta.Sector.Slot, delta);
                // A new claim carries its good's visible marker; a release clears every form.
                if (delta.Operation == StockpileMarkerOperation.Apply || delta.Operation == StockpileMarkerOperation.Visual)
                    writes.Add(StockpileMarkerWrite.For(delta.Sector, delta.Operation, GetStockpileVisualCode(delta.Good, delta.Next)));
                else if (delta.Operation != StockpileMarkerOperation.None) writes.Add(StockpileMarkerWrite.For(delta.Sector, delta.Operation));
                if (delta.Operation == StockpileMarkerOperation.Apply)
                    claims.Add(new StockpileClaim(delta.Good, delta.Sector.Slot, delta.Sector.GlobalId, delta.Sector.PlayerId, delta.Next));
            }
            foreach (StockpileClaim claim in before.Claims)
            {
                if (!changed.TryGetValue(claim.Slot, out SectorDelta delta)) claims.Add(claim);
                else if (delta.Next != 0) claims.Add(claim.WithQuantity(delta.Next));
            }
            if (claims.Count >= BuildingSlots)
                return Reject(GoodsTransactionStatus.LimitReached, "The stockpile claim table is full.", out reason);
            claims.Sort(ClaimBySlot.Instance);
            writes.Sort(WriteBySlot.Instance);
            StockpileTable next = StockpileTable.Build(claims.ToArray());
            prepared = new PreparedStockpileChange(this, lease, next, writes.ToArray());
            activeStockpilePlan = prepared; lease = null; reason = string.Empty;
            return GoodsTransactionStatus.Applied;
        }

        // Prepared marker writes plus one ledger/claim publication. The runtime performs Writes
        // (raw stores, no native helper) and then Publish inside the same engine-monitor scope.
        internal sealed class PreparedStockpileChange : IDisposable
        {
            private readonly NativeStorageState owner;
            private readonly StockpileTable next;
            private CustomGoodsInventory.PreparedGoodsCommit lease;
            private bool completed;
            internal PreparedStockpileChange(NativeStorageState owner, CustomGoodsInventory.PreparedGoodsCommit lease,
                StockpileTable next, StockpileMarkerWrite[] writes)
            { this.owner = owner; this.lease = lease; this.next = next; Writes = writes; }
            // Ascending slot. Empty when only quantities of existing claims change.
            internal StockpileMarkerWrite[] Writes { get; }
            internal bool IsPrepared => !completed && lease != null && lease.IsPrepared && ReferenceEquals(owner.activeStockpilePlan, this);
            internal void Publish()
            {
                if (!IsPrepared) throw new InvalidOperationException("This stockpile change is not prepared.");
                lease.Publish();
                owner.stockpile = next;
                owner.activeStockpilePlan = null;
                completed = true;
            }
            public void Dispose()
            {
                if (ReferenceEquals(owner.activeStockpilePlan, this)) owner.activeStockpilePlan = null;
                CustomGoodsInventory.PreparedGoodsCommit prior = lease;
                lease = null; completed = true;
                prior?.Dispose();
            }
        }

        private bool StockpileCanPrepare(CustomGoodId good, int quantityDelta, out CatalogEntry registration,
            out GoodsTransactionStatus status, out string reason)
        {
            registration = default;
            if (HasPreparedPublication) { status = Reject(GoodsTransactionStatus.InvalidRequest, "An exchange is already prepared.", out reason); return false; }
            if (!catalog.TryGetValue(good, out registration) || !registration.Active || registration.Kind != StoragePool.Stockpile)
            { status = Reject(GoodsTransactionStatus.UnknownGood, "This stockpile good is not currently registered.", out reason); return false; }
            if (quantityDelta == 0)
            { status = Reject(GoodsTransactionStatus.InvalidRequest, "An exchange must change its goods quantity.", out reason); return false; }
            status = GoodsTransactionStatus.Applied; reason = string.Empty; return true;
        }

        // Same layout as the pooled single-store intent, with pool kind 3.
        private static byte[] SectorIntent(StockpileProbe sector, int goldDelta)
        {
            using (var stream = new MemoryStream(22))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((byte)2); writer.Write((byte)1);
                writer.Write(sector.Slot); writer.Write(sector.GlobalId);
                writer.Write(sector.PlayerId); writer.Write((int)StoragePool.Stockpile); writer.Write(goldDelta);
                return stream.ToArray();
            }
        }

        // Kind 6: player-level stockpile exchange request.
        private static byte[] PlayerIntent(int playerId, int goldDelta)
        {
            using (var stream = new MemoryStream(14))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((byte)6); writer.Write((byte)1);
                writer.Write(playerId); writer.Write((int)StoragePool.Stockpile); writer.Write(goldDelta);
                return stream.ToArray();
            }
        }

        // ------------------------------------------------------------------ space and finders

        // Mirrors native C5AD0 for one custom good: -1 when the player owns no live goods-yard
        // sector; otherwise the room in own partial claims plus stack x unclaimed NativeEmpty
        // sectors. Sectors with native goods, foreign data or other claims contribute 0.
        internal bool TryGetStockpileFreeSpace(CustomGoodId good, int playerId, IReadOnlyList<StockpileProbe> sectors,
            out int space, out string reason)
        {
            space = 0;
            if (!TryGetActiveStockpileGood(good, out int stack, out reason)) return false;
            if (sectors == null || playerId < 1 || playerId > 8) { reason = "A player 1-8 and sector probes are required."; return false; }
            StockpileTable table = stockpile;
            bool any = false; long total = 0;
            for (int i = 0; i < sectors.Count; i++)
            {
                StockpileProbe sector = sectors[i];
                if (!sector.IsLive || sector.PlayerId != playerId) continue;
                any = true;
                total += Room(good, stack, table, sector);
            }
            space = !any ? -1 : (int)Math.Min(int.MaxValue, total);
            reason = string.Empty; return true;
        }

        // Read-only, no reservation. Prefers a claimed sector of this good with room for the
        // whole amount, then an unclaimed NativeEmpty sector. With a reference tile, nearer
        // sectors (Chebyshev distance from the sector origin) win within each group; ties and
        // the no-reference case use ascending slot. Reachability is the caller's decision.
        internal bool TryFindStockpileDepositSector(CustomGoodId good, int playerId, int amount, int? fromTileX, int? fromTileY,
            IReadOnlyList<StockpileProbe> sectors, out StockpileProbe found, out string reason)
        {
            found = default;
            if (!TryGetActiveStockpileGood(good, out int stack, out reason)) return false;
            if (!ValidFinderRequest(playerId, amount, fromTileX, fromTileY, sectors, out reason)) return false;
            StockpileTable table = stockpile;
            bool haveClaim = false, haveEmpty = false;
            StockpileProbe bestClaim = default, bestEmpty = default;
            for (int i = 0; i < sectors.Count; i++)
            {
                StockpileProbe sector = sectors[i];
                if (!sector.IsLive || sector.PlayerId != playerId) continue;
                StockpileIndexEntry entry = table.Index[sector.Slot];
                if (entry.Quantity != 0)
                {
                    StockpileClaim claim = table.Claims[entry.Position];
                    if (!claim.Good.Equals(good) || !sector.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) ||
                        !sector.HasMarker || stack - (long)claim.Quantity < amount) continue;
                    if (!haveClaim || Closer(sector, bestClaim, fromTileX, fromTileY)) { bestClaim = sector; haveClaim = true; }
                }
                else if (sector.State == StockpileSectorState.NativeEmpty && amount <= stack &&
                    (!haveEmpty || Closer(sector, bestEmpty, fromTileX, fromTileY))) { bestEmpty = sector; haveEmpty = true; }
            }
            if (haveClaim) { found = bestClaim; return true; }
            if (haveEmpty) { found = bestEmpty; return true; }
            reason = "No goods-yard sector has room for this amount."; return false;
        }

        // Claimed sector of this good holding at least the amount; same ordering as deposit.
        internal bool TryFindStockpileWithdrawSector(CustomGoodId good, int playerId, int amount, int? fromTileX, int? fromTileY,
            IReadOnlyList<StockpileProbe> sectors, out StockpileProbe found, out string reason)
        {
            found = default;
            if (!TryGetActiveStockpileGood(good, out _, out reason)) return false;
            if (!ValidFinderRequest(playerId, amount, fromTileX, fromTileY, sectors, out reason)) return false;
            StockpileTable table = stockpile;
            bool have = false;
            for (int i = 0; i < sectors.Count; i++)
            {
                StockpileProbe sector = sectors[i];
                if (!sector.IsLive || sector.PlayerId != playerId) continue;
                StockpileIndexEntry entry = table.Index[sector.Slot];
                if (entry.Quantity == 0) continue;
                StockpileClaim claim = table.Claims[entry.Position];
                if (!claim.Good.Equals(good) || !sector.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) ||
                    !sector.HasMarker || claim.Quantity < amount) continue;
                if (!have || Closer(sector, found, fromTileX, fromTileY)) { found = sector; have = true; }
            }
            if (!have) reason = "No claimed sector holds this amount.";
            return have;
        }

        private static long Room(CustomGoodId good, int stack, StockpileTable table, StockpileProbe sector)
        {
            StockpileIndexEntry entry = table.Index[sector.Slot];
            if (entry.Quantity != 0)
            {
                StockpileClaim claim = table.Claims[entry.Position];
                return claim.Good.Equals(good) && sector.SameIdentity(claim.Slot, claim.GlobalId, claim.Player) && sector.HasMarker
                    ? Math.Max(0, stack - (long)claim.Quantity) : 0;
            }
            return sector.State == StockpileSectorState.NativeEmpty ? stack : 0;
        }

        private static bool ValidFinderRequest(int playerId, int amount, int? x, int? y, IReadOnlyList<StockpileProbe> sectors, out string reason)
        {
            reason = playerId < 1 || playerId > 8 || amount < 1 || sectors == null || x.HasValue != y.HasValue
                ? "A player 1-8, a positive amount, sector probes and a complete or absent reference tile are required."
                : string.Empty;
            return reason.Length == 0;
        }

        private static bool Closer(StockpileProbe candidate, StockpileProbe best, int? x, int? y)
        {
            if (x.HasValue)
            {
                int a = Distance(candidate, x.Value, y.Value), b = Distance(best, x.Value, y.Value);
                if (a != b) return a < b;
            }
            return candidate.Slot < best.Slot;
        }

        private static int Distance(StockpileProbe sector, int x, int y) =>
            Math.Max(Math.Abs(sector.TileX - x), Math.Abs(sector.TileY - y));

        internal bool TryGetActiveStockpileStackSize(CustomGoodId good, out int stack) => TryGetActiveStockpileGood(good, out stack, out _);

        private bool TryGetActiveStockpileGood(CustomGoodId good, out int stack, out string reason)
        {
            bool found = catalog.TryGetValue(good, out CatalogEntry entry) && entry.Active && entry.Kind == StoragePool.Stockpile;
            stack = found ? entry.StackSize : 0;
            reason = found ? string.Empty : "This stockpile good is not currently registered.";
            return found;
        }

        // ------------------------------------------------------------------ values and tables

        internal readonly struct StockpileClaim
        {
            internal readonly CustomGoodId Good;
            internal readonly int Slot, Player, Quantity;
            internal readonly uint GlobalId;
            internal StockpileClaim(CustomGoodId good, int slot, uint globalId, int player, int quantity)
            { Good = good; Slot = slot; GlobalId = globalId; Player = player; Quantity = quantity; }
            internal StockpileClaim WithQuantity(int quantity) => new StockpileClaim(Good, Slot, GlobalId, Player, quantity);
        }

        internal readonly struct StockpileIndexEntry
        {
            internal readonly int Position, Quantity;
            internal StockpileIndexEntry(int position, int quantity) { Position = position; Quantity = quantity; }
        }

        // Claims in ascending slot order (one claim per slot) and a 4000-entry slot index.
        internal sealed class StockpileTable
        {
            internal static readonly StockpileTable Empty = new StockpileTable(Array.Empty<StockpileClaim>(), new StockpileIndexEntry[BuildingSlots]);
            internal readonly StockpileClaim[] Claims;
            internal readonly StockpileIndexEntry[] Index;
            private StockpileTable(StockpileClaim[] claims, StockpileIndexEntry[] index) { Claims = claims; Index = index; }

            internal static StockpileTable Build(StockpileClaim[] claims)
            {
                if (claims.Length == 0) return Empty;
                var index = new StockpileIndexEntry[BuildingSlots];
                for (int i = 0; i < claims.Length; i++)
                {
                    StockpileClaim claim = claims[i];
                    if (claim.Slot <= 0 || claim.Slot >= BuildingSlots || claim.GlobalId == 0 || claim.Player < 1 || claim.Player > 8 ||
                        claim.Quantity <= 0 || !ValidGood(claim.Good) || (i != 0 && claims[i - 1].Slot >= claim.Slot))
                        throw new InvalidDataException("Invalid or noncanonical stockpile claim.");
                    index[claim.Slot] = new StockpileIndexEntry(i, claim.Quantity);
                }
                return new StockpileTable(claims, index);
            }
        }

        private readonly struct SectorDelta
        {
            internal readonly StockpileProbe Sector;
            internal readonly CustomGoodId Good;
            internal readonly int Quantity, Next;
            internal readonly StockpileMarkerOperation Operation;
            internal SectorDelta(StockpileProbe sector, int quantity) : this(sector, default, quantity, 0, StockpileMarkerOperation.None) { }
            private SectorDelta(StockpileProbe sector, CustomGoodId good, int quantity, int next, StockpileMarkerOperation operation)
            { Sector = sector; Good = good; Quantity = quantity; Next = next; Operation = operation; }
            internal SectorDelta Resolved(CustomGoodId good, int next, StockpileMarkerOperation operation) =>
                new SectorDelta(Sector, good, Quantity, next, operation);
        }

        private readonly struct Candidate
        {
            internal readonly StockpileProbe Sector;
            internal readonly int Quantity;
            internal Candidate(StockpileProbe sector, int quantity) { Sector = sector; Quantity = quantity; }
        }
        private sealed class CandidateBySlot : IComparer<Candidate>
        {
            internal static readonly CandidateBySlot Instance = new CandidateBySlot();
            public int Compare(Candidate left, Candidate right) => left.Sector.Slot.CompareTo(right.Sector.Slot);
        }
        private sealed class CandidateBySmallestPile : IComparer<Candidate>
        {
            internal static readonly CandidateBySmallestPile Instance = new CandidateBySmallestPile();
            public int Compare(Candidate left, Candidate right)
            { int order = left.Quantity.CompareTo(right.Quantity); return order != 0 ? order : left.Sector.Slot.CompareTo(right.Sector.Slot); }
        }
        private sealed class ClaimBySlot : IComparer<StockpileClaim>
        {
            internal static readonly ClaimBySlot Instance = new ClaimBySlot();
            public int Compare(StockpileClaim left, StockpileClaim right) => left.Slot.CompareTo(right.Slot);
        }
        private sealed class WriteBySlot : IComparer<StockpileMarkerWrite>
        {
            internal static readonly WriteBySlot Instance = new WriteBySlot();
            public int Compare(StockpileMarkerWrite left, StockpileMarkerWrite right) => left.Slot.CompareTo(right.Slot);
        }
    }
}
