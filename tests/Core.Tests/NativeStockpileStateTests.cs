using System;
using System.Collections.Generic;
using System.Linq;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    // Actual pure stockpile-sector state, codec and load decisions with the Content ledger.
    // Native sector reads are represented by StockpileProbe values and the planned marker
    // writes are only inspected: these tests do not establish native record layout, the
    // BD490/AddGood hooks, engine-monitor ordering or any in-game repaint behavior.
    [TestClass]
    public class NativeStockpileStateTests
    {
        private const string Owner = "stockpile.owner";

        private static CustomGoodId Register(NativeStorageState state, string local = "wax", int stack = 48, string owner = Owner)
        {
            var good = new CustomGoodId(owner, local);
            Assert.IsTrue(state.TryRegisterStockpile(good, stack, out string reason), reason);
            return good;
        }

        private static int[] Counters(int good = 0, int quantity = 0)
        {
            var counters = new int[25];
            if (quantity != 0) counters[good] = quantity;
            return counters;
        }
        private static StockpileProbe Empty(int slot, int player = 1, int x = 0, int y = 0, uint? globalId = null) =>
            StockpileProbe.FromCounters(slot, globalId ?? (uint)(slot * 10), player, Counters(), 0, 0, 0, 0, tileX: x, tileY: y);
        private static StockpileProbe Marked(int slot, int player = 1, int x = 0, int y = 0, uint? globalId = null, int reserved = 1) =>
            StockpileProbe.FromCounters(slot, globalId ?? (uint)(slot * 10), player, Counters(), 1, 1, 0, reserved, tileX: x, tileY: y);
        private static StockpileProbe Native(int slot, int good, int quantity, int player = 1) =>
            StockpileProbe.FromCounters(slot, (uint)(slot * 10), player, Counters(good, quantity), quantity, 48, good, 0);

        private static NativeStorageState.PreparedStockpileChange Prepare(NativeStorageState state, CustomGoodId good, long sequence,
            StockpileProbe sector, int delta, GoodsTransactionStatus expected = GoodsTransactionStatus.Applied)
        {
            GoodsTransactionStatus status = state.PrepareStockpileExchange(good, sequence, sector, delta, 0, out var plan, out string reason);
            Assert.AreEqual(expected, status, reason);
            if (expected != GoodsTransactionStatus.Applied) Assert.IsNull(plan);
            return plan;
        }
        private static StockpileMarkerWrite[] Apply(NativeStorageState state, CustomGoodId good, long sequence, StockpileProbe sector, int delta)
        {
            using (var plan = Prepare(state, good, sequence, sector, delta))
            {
                StockpileMarkerWrite[] writes = plan.Writes;
                plan.Publish();
                return writes;
            }
        }
        private static int Quantity(NativeStorageState state, int slot) =>
            state.TryGetStockpileClaim(slot, out var claim) ? claim.Quantity : 0;
        private static int Balance(NativeStorageState state, CustomGoodId good, int player = 1)
        {
            Assert.IsTrue(state.TryGetBalance(good, player, out GoodsBalance balance));
            return balance.Quantity;
        }
        private static (byte[] Goods, byte[] Stores) Capture(NativeStorageState state)
        { state.Capture(out byte[] goods, out byte[] stores); return (goods, stores); }
        private static NativeStorageState Restore(NativeStorageState state, IReadOnlyList<NativeStorageGoodRegistration> registrations = null)
        {
            var snapshot = Capture(state);
            Assert.IsTrue(NativeStorageState.TryRestore(registrations ?? state.GetRegistrations(), snapshot.Goods, snapshot.Stores,
                out var restored, out string reason), reason);
            return restored;
        }
        private static void AssertWrite(StockpileMarkerWrite write, int slot, StockpileMarkerOperation operation)
        {
            Assert.AreEqual(slot, write.Slot);
            Assert.AreEqual(operation, write.Operation);
        }

        // ------------------------------------------------------------------ 1.1 registration

        [TestMethod]
        public void RegisterStockpileGoodStoresStackSizeAndRefusesOutOfRange()
        {
            var state = new NativeStorageState();
            var wax = new CustomGoodId(Owner, "wax");
            Assert.IsFalse(state.TryRegisterStockpile(wax, 0, out _));
            Assert.IsFalse(state.TryRegisterStockpile(wax, 1001, out _));
            Assert.AreEqual(0, state.GetRegistrations().Length);
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, out string reason), reason);
            Assert.IsTrue(state.TryGetStockpileStackSize(wax, out int stack));
            Assert.AreEqual(48, stack);
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, out reason), "An identical repeat is idempotent: " + reason);
            Assert.IsFalse(state.TryRegisterStockpile(wax, 32, out reason));
            StringAssert.Contains(reason, "stack size");
            var registration = state.GetRegistrations().Single();
            Assert.AreEqual(StoragePool.Stockpile, registration.Kind);
            Assert.AreEqual(48, registration.StackSize);
        }

        [TestMethod]
        public void PooledRegistrationRefusesStockpileKind()
        {
            var state = new NativeStorageState();
            var good = new CustomGoodId(Owner, "wax");
            Assert.IsFalse(state.TryRegister(good, StoragePool.Stockpile, out _));
            Assert.AreEqual(0, state.GetRegistrations().Length);
            // A stockpile good is not a pooled good either: pooled registration and pooled
            // exchanges must not reinterpret it.
            Register(state);
            Assert.IsFalse(state.TryRegister(good, StoragePool.Granary, out _));
            var granary = new NativeStorageProbe(true, 3, 30, 1, StoragePool.Granary, 0, 250);
            Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, state.PrepareExchange(good, 1, granary, 1, 0, out var pooled, out _));
            Assert.IsNull(pooled);
            Assert.AreEqual(0, state.GetLastSequence(Owner), "The refused pooled exchange keeps no receipt.");
            Assert.AreEqual(GoodsTransactionStatus.InvalidRequest,
                state.PrepareCreateCargo(good, 1, 1, 1, out var cargo, out _, out string reason), reason);
            Assert.IsNull(cargo);
            Assert.IsFalse(state.TryRetire(good, out _, out _, out reason));
        }

        // ------------------------------------------------------------------ 1.2 classifier

        [TestMethod]
        public void ClassifiesPristineEmptyClaimedNativeAndForeignSectors()
        {
            var cases = new (StockpileProbe Probe, StockpileSectorState Expected, string Name)[]
            {
                (Empty(1), StockpileSectorState.NativeEmpty, "all zero"),
                (Marked(1), StockpileSectorState.Marked, "marker"),
                (Marked(1, reserved: 0), StockpileSectorState.MarkedWithoutReservation, "marker without RES"),
                (Native(1, 3, 5), StockpileSectorState.NativeGoods, "hops 5"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(), 1, 2, 0, 1), StockpileSectorState.Foreign, "AGG 1, MAX 2"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(), 1, 1, 7, 1), StockpileSectorState.Foreign, "AGG 1, TYPE 7"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(), 0, 0, 0, 2), StockpileSectorState.Foreign, "lone reservation"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(0, 4), 4, 0, 0, 0), StockpileSectorState.Foreign, "counter 0"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(), 0, 0, 0, 0, alive: false), StockpileSectorState.Unavailable, "dead"),
                (StockpileProbe.FromCounters(1, 10, 1, Counters(), 0, 0, 0, 0, buildingType: 0x13), StockpileSectorState.Unavailable, "granary"),
                (StockpileProbe.FromCounters(1, 10, 9, Counters(), 0, 0, 0, 0), StockpileSectorState.Unavailable, "player 9"),
            };
            foreach (var test in cases) Assert.AreEqual(test.Expected, test.Probe.State, test.Name);
            Assert.AreEqual(3, Native(1, 3, 5).NativeGood);
            Assert.AreEqual(5, Native(1, 3, 5).NativeQuantity);
            Assert.AreEqual(0, Marked(1).NativeGood);
        }

        // ------------------------------------------------------------------ 1.3 sector exchange

        [TestMethod]
        public void DepositIntoEmptySectorClaimsItAndPlansMarkerWrite()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            using (var plan = Prepare(state, wax, 1, Empty(7), 5))
            {
                var write = plan.Writes.Single();
                AssertWrite(write, 7, StockpileMarkerOperation.Apply);
                Assert.AreEqual(70u, write.GlobalId);
                // Default look: the visible marker with the pad code (AGG 1, MAX 2, TYPE 0, RES 0).
                Assert.AreEqual((1, StockpileMarker.PadVisualCode, (int?)0, 0), (write.Aggregate, write.MaxStack, write.GoodType, write.Reserved));
                Assert.IsFalse(state.IsStockpileClaimed(7), "Preparation must not publish the claim.");
                plan.Publish();
            }
            Assert.IsTrue(state.IsStockpileClaimed(7));
            Assert.AreEqual(5, Quantity(state, 7));
            Assert.AreEqual(5, Balance(state, wax));
            Assert.AreEqual(0, Apply(state, wax, 2, Marked(7), 3).Length, "Depositing into an existing claim writes nothing.");
            Assert.AreEqual(8, Quantity(state, 7));
        }

        [TestMethod]
        public void DepositAboveStackRefusesWholeLot()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var before = Capture(state);
            Prepare(state, wax, 1, Empty(7), 49, GoodsTransactionStatus.CapacityExceeded);
            Assert.IsFalse(state.IsStockpileClaimed(7));
            Assert.AreEqual(0, Balance(state, wax));
            CollectionAssert.AreEqual(before.Stores, Capture(state).Stores);
            Apply(state, wax, 2, Empty(7), 48);
            Prepare(state, wax, 3, Marked(7), 1, GoodsTransactionStatus.CapacityExceeded);
            Assert.AreEqual(48, Quantity(state, 7));
        }

        [TestMethod]
        public void OtherGoodCannotUseClaimedSector()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var candles = Register(state, "candles", 32);
            Apply(state, wax, 1, Empty(7), 5);
            Prepare(state, candles, 2, Marked(7), 1, GoodsTransactionStatus.InvalidRequest);
            // The ledger refuses a debit of an empty balance before any sector is considered.
            Prepare(state, candles, 2, Marked(7), -1, GoodsTransactionStatus.InsufficientStock);
            Assert.AreEqual(0, Balance(state, candles));
            Assert.AreEqual(5, Quantity(state, 7));
        }

        [TestMethod]
        public void OtherOwnerCannotUseClaimedSector()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var foreign = Register(state, "wax", 48, "foreign.owner");
            Apply(state, wax, 1, Empty(7), 5);
            Prepare(state, foreign, 1, Marked(7), 1, GoodsTransactionStatus.InvalidRequest);
            Assert.AreEqual(0, Balance(state, foreign));
            Assert.AreEqual(0, state.GetLastSequence("foreign.owner"), "A refused live change keeps no receipt.");
        }

        [TestMethod]
        public void WithdrawToZeroReleasesClaimAndPlansClear()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(7), 5);
            var write = Apply(state, wax, 2, Marked(7), -5).Single();
            AssertWrite(write, 7, StockpileMarkerOperation.Release);
            Assert.AreEqual((0, 0, (int?)null, 0), (write.Aggregate, write.MaxStack, write.GoodType, write.Reserved));
            Assert.IsFalse(state.IsStockpileClaimed(7));
            Assert.AreEqual(0, Balance(state, wax));
            Assert.AreEqual(0, state.StockpileClaimCount);
        }

        [TestMethod]
        public void PartialWithdrawKeepsClaim()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(7), 5);
            Assert.AreEqual(0, Apply(state, wax, 2, Marked(7), -3).Length);
            Assert.AreEqual(2, Quantity(state, 7));
            Prepare(state, wax, 3, Marked(7), -3, GoodsTransactionStatus.InsufficientStock);
            Prepare(state, wax, 3, Empty(8), -1, GoodsTransactionStatus.InsufficientStock);
            Assert.AreEqual(2, Balance(state, wax));
        }

        [TestMethod]
        public void OverfullSectorAllowsWithdrawRefusesDeposit()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(7), 48);
            // The next session registers a smaller stack: saved quantities are not truncated.
            var smaller = new[] { new NativeStorageGoodRegistration(wax, StoragePool.Stockpile, 32) };
            NativeStorageState restored = Restore(state, smaller);
            Assert.IsTrue(restored.TryGetStockpileStackSize(wax, out int stack));
            Assert.AreEqual(32, stack);
            Assert.AreEqual(48, Quantity(restored, 7));
            Prepare(restored, wax, 2, Marked(7), 1, GoodsTransactionStatus.CapacityExceeded);
            Apply(restored, wax, 3, Marked(7), -10);
            Assert.AreEqual(38, Quantity(restored, 7));
            Prepare(restored, wax, 4, Marked(7), 1, GoodsTransactionStatus.CapacityExceeded);
        }

        [TestMethod]
        public void NativeGoodsSectorRefusesDeposit()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Prepare(state, wax, 1, Native(7, 2, 10), 1, GoodsTransactionStatus.CapacityExceeded);
            Assert.AreEqual(0, state.StockpileClaimCount);
            Assert.AreEqual(0, state.GetLastSequence(Owner));
        }

        [TestMethod]
        public void ForeignMarkerSectorRefusesDeposit()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            // A marker without a published claim (another process, a stale save) is not ours.
            Prepare(state, wax, 1, Marked(7), 1, GoodsTransactionStatus.InvalidRequest);
            Prepare(state, wax, 1, StockpileProbe.FromCounters(7, 70, 1, Counters(), 1, 2, 0, 1), 1, GoodsTransactionStatus.InvalidRequest);
            Assert.AreEqual(0, state.StockpileClaimCount);
            // A claimed sector whose marker vanished must be reconciled before further use.
            Apply(state, wax, 2, Empty(8), 1);
            Prepare(state, wax, 3, Empty(8), 1, GoodsTransactionStatus.InvalidRequest);
        }

        // ------------------------------------------------------------------ 1.4 player level

        private static NativeStorageState.PreparedStockpileChange PreparePlayer(NativeStorageState state, CustomGoodId good, long sequence,
            int delta, IReadOnlyList<StockpileProbe> sectors, GoodsTransactionStatus expected = GoodsTransactionStatus.Applied, int player = 1)
        {
            GoodsTransactionStatus status = state.PrepareStockpilePlayerExchange(good, sequence, player, delta, 0, sectors, out var plan, out string reason);
            Assert.AreEqual(expected, status, reason);
            if (expected != GoodsTransactionStatus.Applied) Assert.IsNull(plan);
            return plan;
        }

        [TestMethod]
        public void PlayerDepositFillsPartialClaimsThenEmptySectorsInAscendingSlotOrder()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(9), 40);
            var sectors = new[] { Empty(7), Marked(9), Native(3, 2, 4), Empty(5) };
            using (var plan = PreparePlayer(state, wax, 2, 60, sectors))
            {
                CollectionAssert.AreEqual(new[] { 5, 7 }, plan.Writes.Select(write => write.Slot).ToArray());
                Assert.IsTrue(plan.Writes.All(write => write.Operation == StockpileMarkerOperation.Apply));
                plan.Publish();
            }
            Assert.AreEqual(48, Quantity(state, 9));
            Assert.AreEqual(48, Quantity(state, 5));
            Assert.AreEqual(4, Quantity(state, 7));
            Assert.AreEqual(100, Balance(state, wax));
        }

        [TestMethod]
        public void PlayerWithdrawDrainsSmallestPilesFirstThenSlot()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(2), 30);
            Apply(state, wax, 2, Empty(4), 10);
            Apply(state, wax, 3, Empty(6), 10);
            var sectors = new[] { Marked(6), Marked(2), Marked(4) };
            using (var plan = PreparePlayer(state, wax, 4, -25, sectors))
            {
                CollectionAssert.AreEqual(new[] { 4, 6 }, plan.Writes.Select(write => write.Slot).ToArray());
                Assert.IsTrue(plan.Writes.All(write => write.Operation == StockpileMarkerOperation.Release));
                plan.Publish();
            }
            Assert.AreEqual(25, Quantity(state, 2));
            Assert.IsFalse(state.IsStockpileClaimed(4));
            Assert.IsFalse(state.IsStockpileClaimed(6));
        }

        [TestMethod]
        public void PlayerExchangeAboveSixtyFourSectorsRefuses()
        {
            var state = new NativeStorageState();
            var unit = Register(state, "relic", 1);
            var sectors = Enumerable.Range(1, 65).Select(slot => Empty(slot)).ToArray();
            PreparePlayer(state, unit, 1, 65, sectors, GoodsTransactionStatus.LimitReached);
            Assert.AreEqual(0, state.StockpileClaimCount);
            using (var plan = PreparePlayer(state, unit, 2, 64, sectors))
            {
                Assert.AreEqual(64, plan.Writes.Length);
                plan.Publish();
            }
            Assert.AreEqual(64, state.StockpileClaimCount);
        }

        [TestMethod]
        public void PlayerExchangeIsAllOrNone()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var before = Capture(state);
            var sectors = new[] { Empty(1), Empty(2), Empty(3, player: 2) };
            PreparePlayer(state, wax, 1, 97, sectors, GoodsTransactionStatus.CapacityExceeded);
            PreparePlayer(state, wax, 1, -1, sectors, GoodsTransactionStatus.InsufficientStock);
            CollectionAssert.AreEqual(before.Goods, Capture(state).Goods);
            CollectionAssert.AreEqual(before.Stores, Capture(state).Stores);
            using (var plan = PreparePlayer(state, wax, 2, 96, sectors)) plan.Publish();
            Assert.IsFalse(state.IsStockpileClaimed(3), "Another player's sector never takes this player's goods.");
        }

        [TestMethod]
        public void PlayerRetryWithSameIntentReturnsAlreadyApplied()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            using (var plan = PreparePlayer(state, wax, 1, 60, new[] { Empty(1), Empty(2) })) plan.Publish();
            // After publication the sectors are claimed, so the distribution would differ. The
            // receipt identifies the request, not that distribution.
            PreparePlayer(state, wax, 1, 60, new[] { Marked(1), Marked(2) }, GoodsTransactionStatus.AlreadyApplied);
            Assert.AreEqual(60, Balance(state, wax));
            Assert.AreEqual(2, state.StockpileClaimCount);
        }

        [TestMethod]
        public void ChangedQuantityConflicts()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            using (var plan = PreparePlayer(state, wax, 1, 60, new[] { Empty(1), Empty(2) })) plan.Publish();
            PreparePlayer(state, wax, 1, 61, new[] { Marked(1), Marked(2), Empty(3) }, GoodsTransactionStatus.Conflict);
            Assert.AreEqual(GoodsTransactionStatus.Conflict,
                state.PrepareStockpilePlayerExchange(wax, 1, 1, 60, 5, new[] { Marked(1), Marked(2) }, out var gold, out _),
                "A changed gold intent is another request.");
            Assert.IsNull(gold);
            Assert.AreEqual(60, Balance(state, wax));
        }

        // ------------------------------------------------------------------ 1.5 integrity

        [TestMethod]
        public void IntactSignatureNeedsNoActionAndAllocatesNothing()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            for (int slot = 1; slot <= 8; slot++) Apply(state, wax, slot, Empty(slot), slot);
            // Probes are prebuilt: the helper's counter array would otherwise be the allocation.
            StockpileProbe[] marked = Enumerable.Range(0, 9).Select(slot => Marked(slot)).ToArray();
            Func<int, StockpileProbe> probe = slot => marked[slot];
            Assert.IsTrue(state.ReconcileStockpile(probe, out var warm, out var warmWrites, out string reason), reason);
            long before = GC.GetAllocatedBytesForCurrentThread();
            bool ok = state.ReconcileStockpile(probe, out var candidate, out var writes, out reason);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsTrue(ok, reason);
            Assert.AreSame(state, candidate);
            Assert.AreEqual(0, writes.Length);
            Assert.AreEqual(0, allocated, "The intact-signature path must not allocate.");
            Assert.AreSame(warm, candidate);
            Assert.AreEqual(0, warmWrites.Length);
        }

        [TestMethod]
        public void ClearedReservationPlansReservationRewriteOnly()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 9);
            long sequence = state.GetLastSequence(Owner);
            Assert.IsTrue(state.ReconcileStockpile(slot => Marked(slot, reserved: 0), out var candidate, out var writes, out string reason), reason);
            Assert.AreSame(state, candidate);
            AssertWrite(writes.Single(), 4, StockpileMarkerOperation.Reservation);
            Assert.IsFalse(writes[0].WritesAggregate || writes[0].WritesMax);
            Assert.AreEqual(sequence, state.GetLastSequence(Owner));
            Assert.AreEqual(9, Quantity(state, 4));
        }

        [TestMethod]
        public void ErasedPristineMarkerPlansRepairWithoutLoss()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 9);
            long sequence = state.GetLastSequence(Owner);
            // C05B0/SE UpdateVisuals: AGG and MAX zeroed; an SE setter may also leave TYPE changed.
            var erased = new[] { Empty(4), StockpileProbe.FromCounters(4, 40, 1, Counters(), 0, 0, 9, 1) };
            foreach (StockpileProbe current in erased)
            {
                Assert.IsTrue(state.ReconcileStockpile(_ => current, out var candidate, out var writes, out string reason), reason);
                Assert.AreSame(state, candidate);
                AssertWrite(writes.Single(), 4, StockpileMarkerOperation.Apply);
                Assert.AreEqual(sequence, state.GetLastSequence(Owner), "A repair consumes no owner sequence.");
                Assert.AreEqual(9, Balance(state, wax));
            }
        }

        [TestMethod]
        public void NativeGoodInClaimedSectorReconcilesAsLossWithoutMarkerWrite()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 9);
            Apply(state, wax, 2, Empty(5), 3);
            Assert.IsTrue(state.ReconcileStockpile(slot => slot == 4 ? Native(4, 2, 1) : Marked(slot), out var candidate, out var writes, out string reason), reason);
            Assert.AreNotSame(state, candidate);
            Assert.AreEqual(0, writes.Length);
            Assert.IsFalse(candidate.IsStockpileClaimed(4));
            Assert.AreEqual(3, Quantity(candidate, 5));
            Assert.AreEqual(3, Balance(candidate, wax));
            Assert.AreEqual(3, candidate.GetLastSequence(Owner), "The loss consumes the owner's next sequence.");
            Assert.AreEqual(9, Quantity(state, 4), "The current owner is unchanged until the caller swaps.");
        }

        [TestMethod]
        public void GlobalIdChangeOrDeathReconcilesAsLoss()
        {
            var cases = new Func<int, StockpileProbe>[]
            {
                slot => Marked(slot, globalId: 999),
                slot => StockpileProbe.FromCounters(slot, (uint)(slot * 10), 1, Counters(), 1, 1, 0, 1, alive: false),
                slot => StockpileProbe.FromCounters(slot, (uint)(slot * 10), 1, Counters(), 1, 1, 0, 1, buildingType: 0x13),
            };
            foreach (var probe in cases)
            {
                var state = new NativeStorageState();
                var wax = Register(state);
                Apply(state, wax, 1, Empty(4), 9);
                Assert.IsTrue(state.ReconcileStockpile(probe, out var candidate, out var writes, out string reason), reason);
                Assert.AreEqual(0, writes.Length, "A reused or dead record is never written.");
                Assert.AreEqual(0, candidate.StockpileClaimCount);
                Assert.AreEqual(0, Balance(candidate, wax));
            }
        }

        [TestMethod]
        public void OwnerChangeLosesStockAndPlansRelease()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 9);
            Assert.IsTrue(state.ReconcileStockpile(slot => Marked(slot, player: 2), out var candidate, out var writes, out string reason), reason);
            var write = writes.Single();
            AssertWrite(write, 4, StockpileMarkerOperation.Release);
            Assert.AreEqual(2, write.PlayerId, "The writer validates the new owner of the same record.");
            Assert.AreEqual(0, Balance(candidate, wax));
            Assert.AreEqual(0, Balance(candidate, wax, 2), "Capture loses the goods; nothing is transferred.");
            // Without an intact marker (the new owner already stored goods) nothing is written.
            Assert.IsTrue(state.ReconcileStockpile(slot => Native(slot, 2, 5, player: 2), out _, out writes, out reason), reason);
            Assert.AreEqual(0, writes.Length);
        }

        [TestMethod]
        public void ReconcileOrderIsSlotThenOwnerThenGood()
        {
            var state = new NativeStorageState();
            var bWax = Register(state, "wax", 48, "b.owner");
            var aWax = Register(state, "wax", 48, "a.owner");
            var aCandle = Register(state, "candle", 32, "a.owner");
            Apply(state, bWax, 1, Empty(3), 1);
            Apply(state, aWax, 1, Empty(8), 2);
            Apply(state, aCandle, 2, Empty(5), 4);
            Apply(state, aWax, 3, Empty(2), 8);
            Apply(state, aWax, 4, Empty(4), 16);
            Apply(state, bWax, 2, Empty(9), 32);
            var current = new Dictionary<int, StockpileProbe>
            {
                [2] = Empty(2),                       // erased: repair
                [3] = Marked(3, globalId: 1),         // reused: loss
                [4] = Marked(4, reserved: 0),         // RES cleared
                [5] = Marked(5, globalId: 2),         // reused: loss
                [8] = Native(8, 4, 1),                // native good entered: loss
                [9] = Marked(9, player: 3),           // captured: loss + release
            };
            var order = new List<int>();
            Assert.IsTrue(state.ReconcileStockpile(slot => { order.Add(slot); return current[slot]; },
                out var candidate, out var writes, out string reason), reason);
            CollectionAssert.AreEqual(new[] { 2, 3, 4, 5, 8, 9 }, order, "Each claim is read once, in ascending slot order.");
            CollectionAssert.AreEqual(new[] { 2, 4, 9 }, writes.Select(write => write.Slot).ToArray());
            CollectionAssert.AreEqual(new[] { StockpileMarkerOperation.Apply, StockpileMarkerOperation.Reservation, StockpileMarkerOperation.Release },
                writes.Select(write => write.Operation).ToArray());
            Assert.AreEqual(5, candidate.GetLastSequence("a.owner"), "One maintenance batch for both a.owner goods.");
            Assert.AreEqual(3, candidate.GetLastSequence("b.owner"));
            Assert.AreEqual(24, Balance(candidate, aWax));
            Assert.AreEqual(0, Balance(candidate, aCandle));
            Assert.AreEqual(0, Balance(candidate, bWax));
            CollectionAssert.AreEqual(new[] { 2, 4 }, candidate.GetStockpileClaims().Select(claim => claim.Slot).ToArray());
        }

        // ------------------------------------------------------------------ 1.6 space, finders

        [TestMethod]
        public void FreeSpaceMatchesNativeC5AD0RulesAndReturnsMinusOneWithoutSectors()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var candles = Register(state, "candles", 32);
            Apply(state, wax, 1, Empty(2), 40);
            Apply(state, wax, 2, Empty(3), 48);
            Apply(state, candles, 3, Empty(6), 1);
            var sectors = new[]
            {
                Marked(2), Marked(3), Empty(4), Native(5, 2, 10), Marked(6),
                StockpileProbe.FromCounters(7, 70, 1, Counters(), 3, 9, 0, 0), Empty(8, player: 2),
            };
            Assert.IsTrue(state.TryGetStockpileFreeSpace(wax, 1, sectors, out int space, out string reason), reason);
            Assert.AreEqual(8 + 48, space);
            Assert.IsTrue(state.TryGetStockpileFreeSpace(candles, 1, sectors, out space, out reason), reason);
            Assert.AreEqual(31 + 32, space);
            Assert.IsTrue(state.TryGetStockpileFreeSpace(wax, 3, sectors, out space, out reason), reason);
            Assert.AreEqual(-1, space, "No live goods-yard sector of that player.");
            Assert.IsTrue(state.TryGetStockpileFreeSpace(wax, 1, new[] { Marked(3), Marked(6) }, out space, out reason), reason);
            Assert.AreEqual(0, space, "Only full or foreign-claimed sectors: no space, not 'no stockpile'.");
        }

        [TestMethod]
        public void DepositFinderPrefersPartialClaimThenNearestEmptyWithSlotTieBreak()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(9), 40);
            var sectors = new[] { Empty(5, x: 10, y: 10), Marked(9, x: 50, y: 50), Empty(7, x: 2, y: 2), Empty(3, x: 2, y: -2), Native(1, 2, 1) };
            Assert.IsTrue(state.TryFindStockpileDepositSector(wax, 1, 5, 0, 0, sectors, out var found, out string reason), reason);
            Assert.AreEqual(9, found.Slot, "A partial claim with room wins over nearer empty sectors.");
            Assert.IsTrue(state.TryFindStockpileDepositSector(wax, 1, 9, 0, 0, sectors, out found, out reason), reason);
            Assert.AreEqual(3, found.Slot, "Equal distance: ascending slot.");
            Assert.IsTrue(state.TryFindStockpileDepositSector(wax, 1, 9, 10, 9, sectors, out found, out reason), reason);
            Assert.AreEqual(5, found.Slot);
            Assert.IsTrue(state.TryFindStockpileDepositSector(wax, 1, 9, null, null, sectors, out found, out reason), reason);
            Assert.AreEqual(3, found.Slot);
            Assert.IsFalse(state.TryFindStockpileDepositSector(wax, 1, 49, null, null, sectors, out _, out _));
            Assert.IsFalse(state.TryFindStockpileDepositSector(wax, 1, 1, 0, null, sectors, out _, out _));
        }

        [TestMethod]
        public void WithdrawFinderRequiresAmountAndIgnoresOtherGoods()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var candles = Register(state, "candles", 32);
            Apply(state, wax, 1, Empty(4), 3);
            Apply(state, wax, 2, Empty(6), 10);
            Apply(state, candles, 3, Empty(2), 30);
            var sectors = new[] { Marked(2), Marked(4), Marked(6) };
            Assert.IsTrue(state.TryFindStockpileWithdrawSector(wax, 1, 5, null, null, sectors, out var found, out string reason), reason);
            Assert.AreEqual(6, found.Slot);
            Assert.IsTrue(state.TryFindStockpileWithdrawSector(wax, 1, 3, null, null, sectors, out found, out reason), reason);
            Assert.AreEqual(4, found.Slot);
            Assert.IsFalse(state.TryFindStockpileWithdrawSector(wax, 1, 11, null, null, sectors, out _, out _));
            Assert.IsFalse(state.TryFindStockpileWithdrawSector(wax, 1, 1, null, null, new[] { Marked(2) }, out _, out _));
            Assert.IsFalse(state.TryFindStockpileWithdrawSector(wax, 1, 1, null, null, new[] { Empty(6) }, out _, out _),
                "A claimed sector whose marker vanished is not offered.");
        }

        // ------------------------------------------------------------------ 2.1 codec

        // Captured from the unchanged pre-stockpile codec (develop 0c716a6 + bcf3b1b) for two
        // pooled rows. Pooled-only worlds must keep these exact schema-1 bytes.
        private const string Schema1Goods =
            "Q0dJMQIAAAACAAAADWZpeHR1cmUub3duZXIFZ3JhaW7///9/BQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAANZml4dHVyZS5vd25lcgNvcmX///9/AAAAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAADWZpeHR1cmUub3duZXICAAAAAAAAAAIAAAANZml4dHVyZS5vd25lcgEAAAAAAAAAAAABAAAAAQAAAAIDAAAAFgAAAAIBBwAAAEYAAAACAAAAAQAAAAAAAAANZml4dHVyZS5vd25lcgIAAAAAAAAAAAABAAAAAAAAAAEFAAAAFgAAAAIBCQAAAFoAAAABAAAAAgAAAAAAAAA=";
        private const string Schema1Stores =
            "TkdTMQEAAAACAAAADWZpeHR1cmUub3duZXIFZ3JhaW4CDWZpeHR1cmUub3duZXIDb3JlAQIAAAAAAAAACQAAAFoAAAABAgUAAAABAAAABwAAAEYAAAACAQMAAAA=";

        [TestMethod]
        public void WorldWithoutStockpileRowsWritesUnchangedSchema1Bytes()
        {
            var state = new NativeStorageState();
            var ore = new CustomGoodId("fixture.owner", "ore");
            var grain = new CustomGoodId("fixture.owner", "grain");
            Assert.IsTrue(state.TryRegister(ore, StoragePool.Armory, out string reason), reason);
            Assert.IsTrue(state.TryRegister(grain, StoragePool.Granary, out reason), reason);
            foreach (var (good, sequence, probe, delta) in new[]
            {
                (ore, 1L, new NativeStorageProbe(true, 7, 70, 2, StoragePool.Armory, 0, 50), 3),
                (grain, 2L, new NativeStorageProbe(true, 9, 90, 1, StoragePool.Granary, 0, 250), 5),
            })
            {
                Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, sequence, probe, delta, 0, out var plan, out reason), reason);
                using (plan) plan.Publish();
            }
            Assert.AreEqual(1, state.StoresSchema);
            var snapshot = Capture(state);
            CollectionAssert.AreEqual(Convert.FromBase64String(Schema1Goods), snapshot.Goods);
            CollectionAssert.AreEqual(Convert.FromBase64String(Schema1Stores), snapshot.Stores);
            // A develop (pre-stockpile) record of this shape still restores and recaptures unchanged.
            Assert.IsTrue(NativeStorageState.TryRestore(state.GetRegistrations(), Convert.FromBase64String(Schema1Goods),
                Convert.FromBase64String(Schema1Stores), out var restored, out reason), reason);
            var again = Capture(restored);
            CollectionAssert.AreEqual(snapshot.Goods, again.Goods);
            CollectionAssert.AreEqual(snapshot.Stores, again.Stores);
        }

        private static NativeStorageState StockpileWorld(out CustomGoodId wax, out CustomGoodId candles)
        {
            var state = new NativeStorageState();
            wax = Register(state);
            candles = Register(state, "candles", 32, "z.owner");
            var ore = new CustomGoodId(Owner, "ore");
            Assert.IsTrue(state.TryRegister(ore, StoragePool.Armory, out string reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                state.PrepareExchange(ore, 1, new NativeStorageProbe(true, 20, 200, 1, StoragePool.Armory, 0, 50), 2, 0, out var pooled, out reason), reason);
            using (pooled) pooled.Publish();
            Apply(state, wax, 2, Empty(5), 12);
            Apply(state, candles, 1, Empty(6, player: 2), 7);
            return state;
        }

        private const int StockpileSectionTag = 0x314B5453;

        [TestMethod]
        public void StockpileRowsAndStackSizesRoundTripAsAnOptionalSectionOfTheSameSchema()
        {
            var state = new NativeStorageState();
            Register(state);
            Assert.AreEqual(1, state.StoresSchema, "A stockpile catalog entry never selects another schema.");
            // An empty claim section (tag, count 0) closes the stores entry of such a world.
            var empty = Capture(state);
            Assert.AreEqual(1, BitConverter.ToInt32(empty.Stores, 4));
            Assert.AreEqual(StockpileSectionTag, BitConverter.ToInt32(empty.Stores, empty.Stores.Length - 8));
            Assert.AreEqual(0, BitConverter.ToInt32(empty.Stores, empty.Stores.Length - 4));
            state = StockpileWorld(out var wax, out var candles);
            var snapshot = Capture(state);
            Assert.AreEqual(1, BitConverter.ToInt32(snapshot.Stores, 4));
            Assert.AreEqual(1, state.StoresSchema);
            NativeStorageState restored = Restore(state);
            CollectionAssert.AreEqual(new[] { 5, 6 }, restored.GetStockpileClaims().Select(claim => claim.Slot).ToArray());
            Assert.AreEqual(12, Quantity(restored, 5));
            Assert.AreEqual(7, Quantity(restored, 6));
            Assert.IsTrue(restored.TryGetStockpileStackSize(candles, out int stack));
            Assert.AreEqual(32, stack);
            Assert.AreEqual(7, Balance(restored, candles, 2));
            Assert.AreEqual(1, restored.RowCount, "The pooled Armory row is retained beside the claims.");
            var again = Capture(restored);
            CollectionAssert.AreEqual(snapshot.Goods, again.Goods);
            CollectionAssert.AreEqual(snapshot.Stores, again.Stores);
            // Without current registrations the saved catalog keeps its stack size (dormant).
            NativeStorageState dormant = Restore(state, Array.Empty<NativeStorageGoodRegistration>());
            Assert.IsTrue(dormant.TryGetStockpileStackSize(wax, out stack));
            Assert.AreEqual(48, stack);
            CollectionAssert.AreEqual(snapshot.Stores, Capture(dormant).Stores);
        }

        private static void AssertRejected(NativeStorageState source, Action<byte[]> corrupt)
        {
            var snapshot = Capture(source);
            byte[] stores = (byte[])snapshot.Stores.Clone();
            corrupt(stores);
            Assert.IsFalse(NativeStorageState.TryRestore(source.GetRegistrations(), snapshot.Goods, stores, out var restored, out string reason));
            Assert.IsNull(restored);
            StringAssert.Contains(reason, "Invalid native storage snapshot");
        }

        // The last claim record is 17 bytes: good index, slot, GlobalId, player byte, quantity.
        private static void WriteInt(byte[] data, int offset, int value) => BitConverter.GetBytes(value).CopyTo(data, offset);

        [TestMethod]
        public void DuplicateStockpileSlotAcrossOwnersRejectsWholeRecord()
        {
            NativeStorageState state = StockpileWorld(out _, out _);
            AssertRejected(state, stores => WriteInt(stores, stores.Length - 17 + 4, 5));
            // The same slot may not also hold a pooled allocation.
            AssertRejected(state, stores => WriteInt(stores, stores.Length - 17 + 4, 20));
        }

        [TestMethod]
        public void ZeroQuantityStockpileRowRejects()
        {
            NativeStorageState state = StockpileWorld(out _, out _);
            AssertRejected(state, stores => WriteInt(stores, stores.Length - 4, 0));
            // Schema 2 expects a cargo section where the stockpile tag stands.
            AssertRejected(state, stores => WriteInt(stores, 4, 2));
        }

        [TestMethod]
        public void StockpileSectionIsRequiredExactlyWithAStockpileCatalog()
        {
            NativeStorageState state = StockpileWorld(out _, out _);
            int section = Capture(state).Stores.Length - 4 - 2 * 17 - 4;
            AssertRejected(state, stores => WriteInt(stores, section, 0x334B5453));
            // A stockpile catalog without its section (truncated after the body) rejects.
            var snapshot = Capture(state);
            byte[] truncated = new byte[section];
            Array.Copy(snapshot.Stores, truncated, section);
            Assert.IsFalse(NativeStorageState.TryRestore(state.GetRegistrations(), snapshot.Goods, truncated, out _, out _));
            // The unreleased 8649a0b layout (stores schema 3) is not carried forward.
            AssertRejected(state, stores => WriteInt(stores, 4, 3));
            // A pooled-only world never carries the section: an appended one is trailing data.
            var pooled = new NativeStorageState();
            Assert.IsTrue(pooled.TryRegister(new CustomGoodId(Owner, "ore"), StoragePool.Armory, out string reason), reason);
            var plain = Capture(pooled);
            byte[] appended = new byte[plain.Stores.Length + 8];
            plain.Stores.CopyTo(appended, 0);
            WriteInt(appended, plain.Stores.Length, StockpileSectionTag);
            Assert.IsFalse(NativeStorageState.TryRestore(pooled.GetRegistrations(), plain.Goods, appended, out _, out reason));
            StringAssert.Contains(reason, "Trailing storage bytes");
        }

        [TestMethod]
        public void CargoWorldWithStockpileKeepsSchema2AndAppendsTheSection()
        {
            var state = new NativeStorageState();
            var grain = new CustomGoodId(Owner, "grain");
            Assert.IsTrue(state.TryRegister(grain, StoragePool.Granary, out string reason), reason);
            var wax = Register(state);
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareCreateCargo(grain, 1, 1, 3, out var cargo, out _, out reason), reason);
            using (cargo) cargo.Publish();
            Apply(state, wax, 2, Empty(5), 4);
            Assert.AreEqual(2, state.StoresSchema);
            var snapshot = Capture(state);
            Assert.AreEqual(2, BitConverter.ToInt32(snapshot.Stores, 4));
            Assert.AreEqual(StockpileSectionTag, BitConverter.ToInt32(snapshot.Stores, snapshot.Stores.Length - 4 - 17 - 4));
            NativeStorageState restored = Restore(state);
            Assert.IsTrue(restored.HasCargoHistory);
            Assert.AreEqual(4, Quantity(restored, 5));
            var again = Capture(restored);
            CollectionAssert.AreEqual(snapshot.Goods, again.Goods);
            CollectionAssert.AreEqual(snapshot.Stores, again.Stores);
        }

        // ------------------------------------------------------------------ 2.2 activation

        private static NativeStorageState LoadedWorld(out CustomGoodId wax)
        {
            var state = new NativeStorageState();
            wax = Register(state);
            Apply(state, wax, 1, Empty(5), 12);
            Apply(state, wax, 2, Empty(6), 3);
            return Restore(state);
        }

        private static StockpileActivation Plan(StockpileLoadKind kind, NativeStorageState restored, Func<int, StockpileProbe> probe)
        {
            Assert.IsTrue(NativeStorageState.TryPlanStockpileActivation(kind, restored, probe, out var plan, out string reason), reason);
            return plan;
        }

        // Every other slot reads as a dead record, as an unused building slot does.
        private static Func<int, StockpileProbe> World(params StockpileProbe[] sectors)
        {
            var map = sectors.ToDictionary(sector => sector.Slot);
            return slot => map.TryGetValue(slot, out var sector) ? sector :
                StockpileProbe.FromCounters(slot, 0, 0, Counters(), 0, 0, 0, 0, alive: false);
        }

        [TestMethod]
        public void BindsIntactClaim()
        {
            NativeStorageState restored = LoadedWorld(out var wax);
            var plan = Plan(StockpileLoadKind.Restored, restored, World(Pad(5), Pad(6), Native(7, 2, 3)));
            Assert.IsFalse(plan.Blocked);
            Assert.AreSame(restored, plan.Candidate);
            Assert.AreEqual(0, plan.Writes.Length, "An intact marker with the good's look needs no write.");
            Assert.AreEqual((2, 0, 0, 0), (plan.Bound, plan.Reapplied, plan.Lost, plan.Released));
            Assert.AreEqual(15, Balance(plan.Candidate, wax));
        }

        [TestMethod]
        public void ReappliesMarkerOnPristineSector()
        {
            NativeStorageState restored = LoadedWorld(out _);
            var plan = Plan(StockpileLoadKind.Restored, restored, World(Empty(5), Marked(6, reserved: 0)));
            Assert.AreSame(restored, plan.Candidate);
            // The hidden marker without its reservation adopts the good's visible look.
            CollectionAssert.AreEqual(new[] { StockpileMarkerOperation.Apply, StockpileMarkerOperation.Visual },
                plan.Writes.Select(write => write.Operation).ToArray());
            Assert.IsTrue(plan.Writes.All(write => write.VisualCode == StockpileMarker.PadVisualCode));
            Assert.AreEqual((2, 1, 0), (plan.Bound, plan.Reapplied, plan.Lost));
            Assert.AreEqual(12, Quantity(plan.Candidate, 5));
        }

        [TestMethod]
        public void LosesClaimOnIdentityChange()
        {
            NativeStorageState restored = LoadedWorld(out var wax);
            long sequence = restored.GetLastSequence(Owner);
            var plan = Plan(StockpileLoadKind.Restored, restored, World(Marked(5, globalId: 77), Native(6, 2, 4)));
            Assert.AreNotSame(restored, plan.Candidate);
            // Slot 5 now carries a marker that no saved claim binds: it is released as an orphan.
            AssertWrite(plan.Writes.Single(), 5, StockpileMarkerOperation.Release);
            Assert.AreEqual((0, 2, 1), (plan.Bound, plan.Lost, plan.Released));
            Assert.AreEqual(0, plan.Candidate.StockpileClaimCount);
            Assert.AreEqual(0, Balance(plan.Candidate, wax));
            Assert.AreEqual(sequence + 1, plan.Candidate.GetLastSequence(Owner));
            Assert.AreEqual(15, Balance(restored, wax), "The loaded candidate itself is unchanged.");
        }

        [TestMethod]
        public void ReleasesOrphanSignatureOnNoRecord()
        {
            var empty = new NativeStorageState();
            Register(empty);
            var plan = Plan(StockpileLoadKind.Absent, empty, World(Marked(12), Marked(30, player: 4, reserved: 0), Empty(13), Native(14, 2, 1)));
            CollectionAssert.AreEqual(new[] { 12, 30 }, plan.Writes.Select(write => write.Slot).ToArray());
            Assert.IsTrue(plan.Writes.All(write => write.Operation == StockpileMarkerOperation.Release));
            Assert.AreEqual(2, plan.Released);
            Assert.AreSame(empty, plan.Candidate);
            Assert.IsFalse(NativeStorageState.TryPlanStockpileActivation(StockpileLoadKind.Absent, LoadedWorld(out _), World(), out _, out _),
                "An absent record cannot come with saved claims.");
        }

        // Visible form (plan 16): RES 0 and MAX = visual code. The tick must not "repair" it back to
        // the hidden form, and an orphaned visible marker is released like a hidden one.
        private static StockpileProbe Visible(int slot, int code, int player = 1) =>
            StockpileProbe.FromCounters(slot, (uint)(slot * 10), player, Counters(), 1, code, 0, 0);
        private static StockpileProbe Pad(int slot, int player = 1) => Visible(slot, StockpileMarker.PadVisualCode, player);

        [TestMethod]
        public void HookReadClaimsOnlyTheExactPublishedSector()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Assert.IsFalse(state.IsStockpileClaimed(4, 40), "nothing is claimed before a deposit");
            Apply(state, wax, 1, Empty(4), 9);
            Assert.IsTrue(state.IsStockpileClaimed(4, 40));
            Assert.IsFalse(state.IsStockpileClaimed(4, 41), "a reused slot with a new GlobalId is not the claimed sector");
            Assert.IsFalse(state.IsStockpileClaimed(5, 50));
            Assert.IsFalse(state.IsStockpileClaimed(4, 0));
            Assert.IsFalse(state.IsStockpileClaimed(0, 40));
            Assert.IsFalse(state.IsStockpileClaimed(4000, 40));
            Apply(state, wax, 2, Marked(4), -9);
            Assert.IsFalse(state.IsStockpileClaimed(4, 40), "a released sector is open to native goods again");
        }

        [TestMethod]
        public void TickAcceptsAVisibleMarkerWithoutWrites()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 9);
            Assert.IsTrue(state.ReconcileStockpile(slot => Visible(slot, 159), out var candidate, out var writes, out string reason), reason);
            Assert.AreSame(state, candidate);
            Assert.AreEqual(0, writes.Length);
            Assert.AreEqual(9, Quantity(state, 4));
        }

        [TestMethod]
        public void LoadReleasesOrphanVisibleMarkers()
        {
            var empty = new NativeStorageState();
            Register(empty);
            var plan = Plan(StockpileLoadKind.Absent, empty, World(Visible(12, 159), Visible(13, StockpileMarker.PadVisualCode)));
            CollectionAssert.AreEqual(new[] { 12, 13 }, plan.Writes.Select(write => write.Slot).ToArray());
            Assert.IsTrue(plan.Writes.All(write => write.Operation == StockpileMarkerOperation.Release));
        }

        [TestMethod]
        public void BlockedRecordPlansNoNativeWrite()
        {
            int reads = 0;
            var plan = Plan(StockpileLoadKind.Blocked, null, slot => { reads++; return Marked(slot); });
            Assert.IsTrue(plan.Blocked);
            Assert.IsNull(plan.Candidate);
            Assert.AreEqual(0, plan.Writes.Length);
            Assert.AreEqual(0, reads, "A blocked record must not even inspect native markers.");
        }

        [TestMethod]
        public void DormantOwnerKeepsMarkerAndRow()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(5), 12);
            NativeStorageState restored = Restore(state, Array.Empty<NativeStorageGoodRegistration>());
            var plan = Plan(StockpileLoadKind.Restored, restored, World(Pad(5)));
            Assert.AreSame(restored, plan.Candidate);
            Assert.AreEqual(0, plan.Writes.Length);
            Assert.AreEqual(1, plan.Bound);
            Assert.AreEqual(12, Quantity(plan.Candidate, 5));
            Assert.IsTrue(plan.Candidate.IsStockpileClaimed(5), "The dormant claim keeps consuming its sector.");
            Prepare(plan.Candidate, wax, 2, Marked(5), -1, GoodsTransactionStatus.UnknownGood);
        }

        // ------------------------------------------------------------------ Phase 3: look, receipts, versions

        private const int HopsFull = 147; // hops (base 585, stack 16) at level 16: (585 - 1) / 4 + 1

        [TestMethod]
        public void VanillaPileCodesAddressTheNativePileFrames()
        {
            // The LagerSpike 0.3.0 measurement drew hops level L with MAX = 163 - L.
            for (int level = 1; level <= 16; level++)
            {
                Assert.IsTrue(StockpileMarker.TryVanillaPileCode(3, level, out int code));
                Assert.AreEqual(163 - level, code);
            }
            Assert.IsTrue(StockpileMarker.TryVanillaPileCode(16, 1, out int last));
            Assert.AreEqual(StockpileMarker.MaximumVisualCode, last, "flour level 1 is the last addressable frame group");
            Assert.IsTrue(StockpileMarker.TryVanillaPileCode(2, 48, out int planks));
            Assert.AreEqual(3, planks);
            Assert.IsFalse(StockpileMarker.TryVanillaPileCode(1, 1, out _), "logs have no own stockpile frames");
            Assert.IsFalse(StockpileMarker.TryVanillaPileCode(3, 0, out _));
            Assert.IsFalse(StockpileMarker.TryVanillaPileCode(3, 17, out _));
            Assert.IsFalse(StockpileMarker.TryVanillaPileCode(25, 1, out _));
            Assert.AreEqual(0, StockpileMarker.PileLevels(10), "bread is a Granary good");
        }

        [TestMethod]
        public void RegisteredLookIsWrittenOnClaimAndFixedWhileActive()
        {
            var state = new NativeStorageState();
            var wax = new CustomGoodId(Owner, "wax");
            Assert.IsFalse(state.TryRegisterStockpile(wax, 48, 1, out _), "code 1 is the hidden form, not a look");
            Assert.IsFalse(state.TryRegisterStockpile(wax, 48, 259, out _));
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, HopsFull, out string reason), reason);
            Assert.IsFalse(state.TryRegisterStockpile(wax, 48, StockpileMarker.PadVisualCode, out reason));
            StringAssert.Contains(reason, "look");
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, HopsFull, out reason), reason);
            var write = Apply(state, wax, 1, Empty(3), 2).Single();
            Assert.AreEqual((StockpileMarkerOperation.Apply, HopsFull, HopsFull, 0), (write.Operation, write.VisualCode, write.MaxStack, write.Reserved));
            Assert.AreEqual(HopsFull, state.GetRegistrations().Single().VisualCode);
        }

        [TestMethod]
        public void LookRoundTripsAndADormantEntryAdoptsTheCurrentLook()
        {
            var state = new NativeStorageState();
            var wax = new CustomGoodId(Owner, "wax");
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, HopsFull, out string reason), reason);
            Apply(state, wax, 1, Empty(5), 4);
            NativeStorageState same = Restore(state);
            Assert.AreEqual(HopsFull, same.GetStockpileVisualCode(wax));
            NativeStorageState dormant = Restore(state, Array.Empty<NativeStorageGoodRegistration>());
            Assert.AreEqual(HopsFull, dormant.GetStockpileVisualCode(wax), "a dormant entry keeps its saved look");
            var current = new[] { new NativeStorageGoodRegistration(wax, StoragePool.Stockpile, 48, StockpileMarker.PadVisualCode) };
            NativeStorageState changed = Restore(state, current);
            Assert.AreEqual(StockpileMarker.PadVisualCode, changed.GetStockpileVisualCode(wax));
            // The intact saved marker still shows hops: activation rewrites only its look.
            var plan = Plan(StockpileLoadKind.Restored, changed, World(Visible(5, HopsFull)));
            var write = plan.Writes.Single();
            Assert.AreEqual((5, StockpileMarkerOperation.Visual, StockpileMarker.PadVisualCode), (write.Slot, write.Operation, write.VisualCode));
            Assert.AreEqual((1, 0, 0), (plan.Bound, plan.Reapplied, plan.Lost));
        }

        [TestMethod]
        public void FillLookResolvesToTheVanillaLevelOfTheQuantity()
        {
            int stone = StockpileMarker.FillLookBase + 4, flour = StockpileMarker.FillLookBase + 16;
            Assert.IsFalse(StockpileMarker.IsFillLook(StockpileMarker.FillLookBase + 1));
            Assert.IsTrue(StockpileMarker.IsLookCode(stone) && StockpileMarker.IsLookCode(HopsFull) && !StockpileMarker.IsLookCode(259));
            // Stone: 48 levels, codes 67 (full) .. 114 (one unit).
            Assert.AreEqual(114, StockpileMarker.ResolveLook(stone, 1, 48));
            Assert.AreEqual(91, StockpileMarker.ResolveLook(stone, 24, 48));
            Assert.AreEqual(67, StockpileMarker.ResolveLook(stone, 48, 48));
            Assert.AreEqual(67, StockpileMarker.ResolveLook(stone, 60, 48), "an overfull claim shows the full pile");
            Assert.AreEqual(114, StockpileMarker.ResolveLook(stone, 0, 48), "an empty claim shows the lowest level");
            // Flour: 32 levels, codes 227 .. 258; a 64-unit stack rounds up onto them.
            Assert.AreEqual(258, StockpileMarker.ResolveLook(flour, 1, 32));
            Assert.AreEqual(243, StockpileMarker.ResolveLook(flour, 16, 32));
            Assert.AreEqual(258, StockpileMarker.ResolveLook(flour, 2, 64));
            Assert.AreEqual(257, StockpileMarker.ResolveLook(flour, 3, 64));
            Assert.AreEqual(HopsFull, StockpileMarker.ResolveLook(HopsFull, 1, 48), "a fixed look ignores the quantity");
        }

        [TestMethod]
        public void FillLookRewritesTheMarkerOnlyWhenTheLevelChanges()
        {
            var state = new NativeStorageState();
            var candles = new CustomGoodId(Owner, "candles");
            int flour = StockpileMarker.FillLookBase + 16;
            Assert.IsTrue(state.TryRegisterStockpile(candles, 64, flour, out string reason), reason);
            var write = Apply(state, candles, 1, Empty(3), 2).Single();
            Assert.AreEqual((StockpileMarkerOperation.Apply, 258, 258, 0), (write.Operation, write.VisualCode, write.MaxStack, write.Reserved));
            write = Apply(state, candles, 2, Visible(3, 258), 1).Single();
            Assert.AreEqual((StockpileMarkerOperation.Visual, 257), (write.Operation, write.VisualCode), "3 of 64 reaches level 2");
            Assert.AreEqual(0, Apply(state, candles, 3, Visible(3, 257), 1).Length, "4 of 64 stays on level 2");
            write = Apply(state, candles, 4, Visible(3, 257), -3).Single();
            Assert.AreEqual((StockpileMarkerOperation.Visual, 258), (write.Operation, write.VisualCode));
            Assert.AreEqual(flour, state.GetRegistrations().Single().VisualCode, "the catalog keeps the fill look");
            // Load: the saved fill look round-trips and an intact marker of another level adopts the current one.
            NativeStorageState restored = Restore(state);
            Assert.AreEqual(258, restored.GetStockpileVisualCode(candles, 1));
            var plan = Plan(StockpileLoadKind.Restored, restored, World(Visible(3, 227)));
            write = plan.Writes.Single();
            Assert.AreEqual((3, StockpileMarkerOperation.Visual, 258), (write.Slot, write.Operation, write.VisualCode));
            write = Apply(state, candles, 5, Visible(3, 258), -1).Single();
            Assert.AreEqual(StockpileMarkerOperation.Release, write.Operation, "the last unit releases the sector");
        }

        [TestMethod]
        public void TickRepairOfAnErasedMarkerUsesTheGoodsLook()
        {
            var state = new NativeStorageState();
            var wax = new CustomGoodId(Owner, "wax");
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, HopsFull, out string reason), reason);
            Apply(state, wax, 1, Empty(4), 9);
            long sequence = state.GetLastSequence(Owner);
            // SE UpdateVisuals / C05B0 cleared AGG and MAX: counter-free, identity unchanged.
            Assert.IsTrue(state.ReconcileStockpile(slot => Empty(slot), out var candidate, out var writes, out reason), reason);
            Assert.AreSame(state, candidate, "a repair is no loss");
            var write = writes.Single();
            Assert.AreEqual((4, StockpileMarkerOperation.Apply, HopsFull), (write.Slot, write.Operation, write.VisualCode));
            Assert.AreEqual(sequence, state.GetLastSequence(Owner));
        }

        [TestMethod]
        public void RetainedStockpileReceiptsAnswerBeforeMaintenance()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            Apply(state, wax, 1, Empty(4), 5);
            Assert.IsFalse(state.ProbeStockpileReceipt(wax, 2, Empty(4), null, 5, 0, out _, out _), "a new sequence needs normal preparation");
            Assert.IsTrue(state.ProbeStockpileReceipt(wax, 1, Empty(4), null, 5, 0, out var status, out string reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
            Assert.IsTrue(state.ProbeStockpileReceipt(wax, 1, Empty(4), null, 6, 0, out status, out reason));
            Assert.AreEqual(GoodsTransactionStatus.Conflict, status);
            Assert.IsFalse(state.HasPreparedPublication, "a probe leaves nothing prepared");

            using (var plan = PreparePlayer(state, wax, 2, 1, 3, new[] { Pad(4), Empty(5) })) plan.Publish();
            Assert.IsTrue(state.ProbeStockpileReceipt(wax, 2, default, 1, 3, 0, out status, out reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status, "the player receipt identifies the request");
            Assert.IsTrue(state.ProbeStockpileReceipt(wax, 2, default, 2, 3, 0, out status, out _));
            Assert.AreEqual(GoodsTransactionStatus.Conflict, status);
        }

        private static NativeStorageState.PreparedStockpileChange PreparePlayer(NativeStorageState state, CustomGoodId good, long sequence,
            int player, int delta, IReadOnlyList<StockpileProbe> sectors)
        {
            GoodsTransactionStatus status = state.PrepareStockpilePlayerExchange(good, sequence, player, delta, 0, sectors, out var plan, out string reason);
            Assert.AreEqual(GoodsTransactionStatus.Applied, status, reason);
            return plan;
        }

        [TestMethod]
        public void SectorQuantityReadsOnlyTheExactClaimOfThatGood()
        {
            var state = new NativeStorageState();
            var wax = Register(state);
            var candles = Register(state, "candles", 32);
            Apply(state, wax, 1, Empty(4), 7);
            Assert.IsTrue(state.TryGetStockpileQuantity(wax, Pad(4), out int quantity, out string reason), reason);
            Assert.AreEqual(7, quantity);
            Assert.IsTrue(state.TryGetStockpileQuantity(candles, Pad(4), out quantity, out reason), reason);
            Assert.AreEqual(0, quantity, "another good's claim");
            Assert.IsTrue(state.TryGetStockpileQuantity(wax, Empty(4, globalId: 41), out quantity, out reason));
            Assert.AreEqual(0, quantity, "a reused slot is another sector");
            Assert.IsTrue(state.TryGetStockpileQuantity(wax, Pad(4, player: 2), out quantity, out reason));
            Assert.AreEqual(0, quantity, "a captured sector is another owner's");
            Assert.IsFalse(state.TryGetStockpileQuantity(new CustomGoodId(Owner, "unknown"), Pad(4), out _, out _));
        }

    }
}
