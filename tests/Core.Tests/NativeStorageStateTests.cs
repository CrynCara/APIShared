using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using APIShared.Economy;
using APIShared.Goods;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    // Actual pure state/Content ledger paths, with native building reads represented by values.
    // These tests do not establish installed native-hook, engine-lock or gold-write correctness.
    [TestClass]
    public class NativeStorageStateTests
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        public void SameSavedCatalogCanHaveDifferentLiveRegistrationAuthority()
        {
            var host = new NativeStorageState();
            var first = Register(host, "one");
            var second = Register(host, "two");
            host.Capture(out var ledger, out var stores);
            Assert.IsTrue(NativeStorageState.TryRestore(new[] { new NativeStorageGoodRegistration(second, StoragePool.Armory) },
                ledger, stores, out var dormant, out string reason), reason);
            CollectionAssert.AreNotEqual(host.CaptureActiveCatalogDigest(), dormant.CaptureActiveCatalogDigest());

            var reordered = new NativeStorageState();
            Register(reordered, second.OwnerGuid);
            Register(reordered, first.OwnerGuid);
            CollectionAssert.AreEqual(host.CaptureActiveCatalogDigest(), reordered.CaptureActiveCatalogDigest());
        }

        private static CustomGoodId Register(NativeStorageState state, string owner, string local = "ore", StoragePool pool = StoragePool.Armory)
        {
            var good = new CustomGoodId(owner, local);
            Assert.IsTrue(state.TryRegister(good, pool, out string reason), reason);
            return good;
        }
        private static NativeStorageProbe Probe(int slot = 1, uint globalId = 10, int player = 1,
            StoragePool kind = StoragePool.Armory, int nativeUsed = 0, int capacity = 50)
            => new NativeStorageProbe(true, slot, globalId, player, kind, nativeUsed, capacity);
        private static void Apply(NativeStorageState state, CustomGoodId good, long sequence, NativeStorageProbe building, int delta, int gold = 0)
        {
            GoodsTransactionStatus status = state.PrepareExchange(good, sequence, building, delta, gold,
                out NativeStorageState.PreparedExchange plan, out string reason);
            Assert.AreEqual(GoodsTransactionStatus.Applied, status, reason);
            using (plan) { Assert.IsTrue(plan.IsPrepared); plan.Publish(); }
        }
        private static GoodsBalance Balance(NativeStorageState state, CustomGoodId good, int player = 1)
        {
            Assert.IsTrue(state.TryGetBalance(good, player, out GoodsBalance result));
            Assert.AreEqual(0, result.Reserved);
            return result;
        }
        private static (byte[] Goods, byte[] Stores) Capture(NativeStorageState state)
        { state.Capture(out byte[] goods, out byte[] stores); return (goods, stores); }
        private static void EqualSnapshot((byte[] Goods, byte[] Stores) expected, NativeStorageState state)
        {
            var actual = Capture(state);
            CollectionAssert.AreEqual(expected.Goods, actual.Goods);
            CollectionAssert.AreEqual(expected.Stores, actual.Stores);
        }

        [TestMethod]
        public void RepairChecksThePreparedRowsWithoutDroppingClaimsOrReceipts()
        {
            var host = new NativeStorageState();
            var good = Register(host, "repair.owner");
            Apply(host, good, 1, Probe(), 3);
            var frozen = Capture(host);
            Assert.IsTrue(NativeStorageState.TryRestore(host.GetRegistrations(),
                frozen.Goods, frozen.Stores, out var candidate, out string reason), reason);

            Assert.IsFalse(candidate.MatchesRepairWorld(_ => Probe(globalId: 11)));
            Assert.IsFalse(candidate.MatchesRepairWorld(_ => Probe(player: 2)));
            Assert.IsTrue(candidate.MatchesRepairWorld(_ => Probe(nativeUsed: 48)));
            EqualSnapshot(frozen, candidate);
            Assert.AreEqual(3, candidate.GetQuantity(good, Probe()));
            Assert.AreEqual(1L, candidate.GetLastSequence(good.OwnerGuid));
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied,
                candidate.PrepareExchange(good, 1, Probe(), 3, 0, out var replay, out reason), reason);
            Assert.IsNull(replay);
        }

        [TestMethod]
        public void PrivateArmoryClaimsConstrainSharedExchangeAndNativeWorkerDelivery()
        {
            var state = new NativeStorageState();
            var active = Register(state, "active.owner");
            var foreign = Register(state, "foreign.owner");
            var live = Probe(nativeUsed: 45);
            Apply(state, foreign, 1, live, 1);
            var frozen = Capture(state);
            Assert.IsTrue(NativeStorageState.TryRestore(state.GetRegistrations().Where(row => row.Good.Equals(active)).ToArray(),
                frozen.Goods, frozen.Stores, out var restored, out string reason), reason);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(
                new[] { new NativeStorageArmoryClaim(1, 10, 1, 4) }, out var index, out reason), reason);
            var before = Capture(restored);

            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded,
                restored.PrepareExchange(active, 1, live, 1, 0, out var exchange, out reason, index), reason);
            Assert.IsNull(exchange);
            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded,
                restored.PrepareDelivery(active, 1, live, new byte[] { 3, 1 }, out var delivery, out reason, index), reason);
            Assert.IsNull(delivery);
            EqualSnapshot(before, restored);

            var reused = Probe(globalId: 11, nativeUsed: 45);
            Assert.IsTrue(restored.Reconcile(slot => slot == 1 ? reused : default, out var reconciled, out reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                reconciled.PrepareDelivery(active, 1, reused, new byte[] { 3, 1 }, out var accepted, out reason, index), reason);
            using (accepted) accepted.Publish();
            Assert.AreEqual(1, reconciled.GetQuantity(active, reused));
        }

        [TestMethod]
        public void PrivateArmoryClaimsConstrainImportWithoutChangingForeignPairs()
        {
            var state = new NativeStorageState();
            var active = Register(state, "active.owner");
            var foreign = Register(state, "foreign.owner");
            var live = Probe(nativeUsed: 40);
            Apply(state, foreign, 1, live, 3);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(
                new[] { new NativeStorageArmoryClaim(1, 10, 1, 6) }, out var index, out string reason), reason);
            var lot = new NativeStorageState.Row(active, live.Slot, live.GlobalId, live.PlayerId, live.Kind, 2);
            var before = Capture(state);
            var noCargo = Array.Empty<NativeStorageState.CargoLot>();
            var intent = new byte[32];

            Assert.IsFalse(state.TryImport(active.OwnerGuid, new[] { lot }, noCargo, intent,
                _ => live, out var bad, out reason, index));
            Assert.IsNull(bad);
            EqualSnapshot(before, state);

            Assert.IsTrue(state.TryImport(active.OwnerGuid, new[] { lot.WithQuantity(1) }, noCargo, intent,
                _ => live, out var imported, out reason, index), reason);
            Assert.AreEqual(1, imported.GetQuantity(active, live));
            Assert.AreEqual(3, imported.GetQuantity(foreign, live));
            EqualSnapshot(before, state);
        }

        [TestMethod]
        public void DisposingPreparationLeavesBothLedgerAndPhysicalRowsUnchanged()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            NativeStorageProbe building = Probe();
            var before = Capture(state);
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, 1, building, 3, -7, out var abandoned, out string reason), reason);
            Assert.IsTrue(abandoned.IsPrepared);
            Assert.IsFalse(state.TryRetire(good, out var retirement, out var retired, out _));
            Assert.IsNull(retirement); Assert.AreEqual(0, retired.Length);
            Assert.IsTrue(abandoned.IsPrepared, "Retirement invalidated the existing exchange preparation.");
            Assert.AreEqual(0, state.GetOccupied(1, 10, 1, StoragePool.Armory));
            abandoned.Dispose();
            EqualSnapshot(before, state);
            Assert.AreEqual(0L, state.GetLastSequence(good.OwnerGuid));
            Apply(state, good, 1, building, 3, -8);
            Assert.IsTrue(state.HasRows); Assert.AreEqual(1, state.RowCount);
            Assert.AreEqual(3, Balance(state, good).Quantity);
            Assert.AreEqual(3, state.GetQuantity(good, building));
            Assert.AreEqual(3, state.GetOccupied(1, 10, 1, StoragePool.Armory));
        }

        [TestMethod]
        public void NativeAndAllOwnersVirtualGoodsShareOnePhysicalPool()
        {
            var state = new NativeStorageState();
            CustomGoodId first = Register(state, "first.owner"), second = Register(state, "second.owner");
            NativeStorageProbe building = Probe(nativeUsed: 30);
            Apply(state, first, 1, building, 12);
            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded, state.PrepareExchange(second, 1, building, 9, 0, out var rejected, out _));
            Assert.IsNull(rejected); Assert.AreEqual(0L, state.GetLastSequence(second.OwnerGuid));
            Apply(state, second, 1, building, 8);
            Assert.AreEqual(20, state.GetOccupied(1, 10, 1, StoragePool.Armory));
            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded, state.PrepareExchange(first, 2, Probe(nativeUsed: 31), 1, 0, out rejected, out _));
            Assert.IsNull(rejected);
            // Existing overfull storage may be drained; it may not accept an increase.
            Apply(state, first, 2, Probe(nativeUsed: 60), -2);
            Assert.AreEqual(10, Balance(state, first).Quantity);
            Assert.AreEqual(8, Balance(state, second).Quantity);
            Assert.AreEqual(18, state.GetOccupied(1, 10, 1, StoragePool.Armory));
        }

        [TestMethod]
        public void ExactPrivateArmoryCapacityCombinesDormantForeignStockAndAdmitsOnlyWholeLots()
        {
            var source = new NativeStorageState();
            CustomGoodId absent = Register(source, "absent.owner");
            var building = Probe(globalId: 0x80000001u, nativeUsed: 43);
            Apply(source, absent, 1, building, 3);
            var saved = Capture(source);
            Assert.IsTrue(NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(),
                saved.Goods, saved.Stores, out var restored, out string reason), reason);
            Assert.AreEqual(0, restored.GetRegistrations().Length);
            int shared = restored.GetOccupied(building.Slot, building.GlobalId, building.PlayerId, building.Kind);
            Assert.AreEqual(3, shared);

            var claims = new[]
            {
                new NativeStorageArmoryClaim(building.Slot, building.GlobalId, building.PlayerId, 1),
                new NativeStorageArmoryClaim(building.Slot, building.GlobalId, building.PlayerId, 1)
            };
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(claims, out var index, out reason), reason);
            claims[0] = default; // The caller can edit or discard its input after preparation.
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(building, shared, index, out var current));
            Assert.AreEqual(5, current.VirtualQuantity);
            Assert.AreEqual(2, current.Available);
            Assert.AreEqual(9, current.AdjustAdmission(9, 2));
            Assert.AreEqual(0, current.AdjustAdmission(9, 3));
            Assert.AreEqual(0, current.AdjustAdmission(0, 1), "Native refusal is final.");
            Assert.AreEqual(2, current.AdjustFree(7));
            Assert.AreEqual(0, current.AdjustFree(4));
            Assert.AreEqual(3, Balance(restored, absent).Quantity);
            Assert.AreEqual(1L, restored.GetLastSequence(absent.OwnerGuid));
            EqualSnapshot(saved, restored);

            // An unexpected co-tenant overfill must remain fully counted, never clipped.
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(building, 50, index, out var combinedOverfill));
            Assert.AreEqual(52, combinedOverfill.VirtualQuantity);
            Assert.AreEqual(0, combinedOverfill.Available);
            Assert.AreEqual(0, combinedOverfill.AdjustAdmission(9, 1));

            var nativeOverfill = Probe(globalId: building.GlobalId, nativeUsed: int.MaxValue);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(nativeOverfill, shared, index, out var overfilled));
            Assert.AreEqual(0, overfilled.Available);
            Assert.AreEqual(0, overfilled.AdjustAdmission(1, int.MaxValue), "Capacity arithmetic must not wrap.");
        }

        [TestMethod]
        public void PrivateArmoryCapacityIgnoresReusedCapturedRetypedAndUnmarkedSlots()
        {
            var claim = new NativeStorageArmoryClaim(1, 17, 2, 4);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(new[] { claim }, out var index, out string reason), reason);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(Probe(globalId: 17, player: 2), 0, index, out var matching));
            Assert.AreEqual(4, matching.VirtualQuantity);
            var replacements = new[]
            {
                Probe(globalId: 18, player: 2),
                Probe(globalId: 17, player: 3),
                Probe(globalId: 17, player: 2, kind: StoragePool.Granary, capacity: 250),
                Probe(slot: 2, globalId: 17, player: 2)
            };
            foreach (var replacement in replacements)
            {
                Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(replacement, 0, index, out var quote));
                Assert.AreEqual(0, quote.VirtualQuantity);
                Assert.AreEqual(7, quote.AdjustAdmission(7, 300), "No match preserves the native decision.");
                Assert.AreEqual(-1, quote.AdjustFree(-1), "No match preserves the native free result.");
            }
            Assert.IsFalse(NativeStoragePrivateArmoryOccupancy.TryQuote(default, 0, index, out _));
        }

        [TestMethod]
        public void LivePrivateArmoryClaimsReplaceAcrossPagesWithAllocationFreeQuotes()
        {
            // Adjacent slots and a distant control catch page-boundary mixups. Keep
            // the assertions on quote behavior so alternative index layouts can pass.
            var left = Probe(slot: 63, globalId: 1063, nativeUsed: 39);
            var right = Probe(slot: 64, globalId: 1064, nativeUsed: 39);
            var untouched = Probe(slot: 62, globalId: 1062, nativeUsed: 39);
            var distant = Probe(slot: 150, globalId: 1150, nativeUsed: 39);
            var archived = new[] { Claim(left, 2), Claim(right, 3), Claim(untouched, 4), Claim(distant, 1) };
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(archived, out var original, out string reason), reason);
            var changes = new[] { Claim(left, 5), Claim(right, 0) };
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryApplyLiveChanges(original, changes, out var current, out reason), reason);
            changes[0] = Claim(left, 9);
            changes[1] = Claim(right, 2);

            Assert.AreEqual(2, QuoteArmoryRepeatedly(left, original, 1));
            Assert.AreEqual(3, QuoteArmoryRepeatedly(right, original, 1));
            Assert.AreEqual(5, QuoteArmoryRepeatedly(left, current, 1));
            Assert.AreEqual(0, QuoteArmoryRepeatedly(right, current, 1));
            Assert.AreEqual(4, QuoteArmoryRepeatedly(untouched, current, 1));
            Assert.AreEqual(1, QuoteArmoryRepeatedly(distant, current, 1));

            const int count = 20000;
            QuoteArmoryRepeatedly(left, current, count);
            QuoteArmoryRepeatedly(left, null, count);
            long before = GC.GetAllocatedBytesForCurrentThread();
            int electedTotal = QuoteArmoryRepeatedly(left, current, count);
            long electedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            int dormantTotal = QuoteArmoryRepeatedly(left, null, count);
            long dormantBytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.AreEqual(5 * count, electedTotal);
            Assert.AreEqual(0, dormantTotal);
            Assert.AreEqual(0L, electedBytes);
            Assert.AreEqual(0L, dormantBytes);
        }

        private static NativeStorageArmoryClaim Claim(NativeStorageProbe probe, int quantity) =>
            new NativeStorageArmoryClaim(probe.Slot, probe.GlobalId, probe.PlayerId, quantity);

        private static int QuoteArmoryRepeatedly(NativeStorageProbe probe, NativeStoragePrivateArmoryOccupancy occupancy, int count)
        {
            const int shared = 2;
            int total = 0;
            for (int index = 0; index < count; index++)
            {
                if (!NativeStoragePrivateArmoryOccupancy.TryQuote(probe, shared, occupancy, out var quote)) return -1;
                total += quote.VirtualQuantity - shared;
            }
            return total;
        }

        [TestMethod]
        public void DetachedArmoryIndexRefusesConflictingOrUnboundedClaims()
        {
            var initial = new NativeStorageArmoryClaim(1, 17, 2, 28);
            var invalid = new[]
            {
                new NativeStorageArmoryClaim(1, 18, 2, 1),
                new NativeStorageArmoryClaim(1, 17, 3, 1),
                new NativeStorageArmoryClaim(1, 17, 2, 23),
                new NativeStorageArmoryClaim(2, 17, 2, int.MaxValue),
                new NativeStorageArmoryClaim(2, 17, 2, 0),
                new NativeStorageArmoryClaim(2, 17, 0, 1),
                new NativeStorageArmoryClaim(2, 0, 2, 1),
                new NativeStorageArmoryClaim(NativeStorageState.BuildingSlots, 17, 2, 1),
                default
            };
            foreach (var failure in invalid)
            {
                Assert.IsFalse(NativeStoragePrivateArmoryOccupancy.TryBuild(new[] { initial, failure }, out var rejected, out _));
                Assert.IsNull(rejected);
            }
            var overBound = new NativeStorageArmoryClaim[NativeStorageState.MaximumRows + 1];
            Assert.IsFalse(NativeStoragePrivateArmoryOccupancy.TryBuild(overBound, out var overBoundResult, out _));
            Assert.IsNull(overBoundResult);
        }

        [TestMethod]
        public void UnoptedArmoryQuoteKeepsSharedOnlyResultsAndDoesNotAllocateOnRepeatedReads()
        {
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(default, out var emptyIndex, out string reason), reason);
            Assert.IsNull(emptyIndex);
            var sharedProbe = Probe(nativeUsed: 43);
            var allocation = new NativeStorageArmoryClaim(2, 17, 2, 4);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryBuild(new[] { allocation }, out var unrelated, out reason), reason);
            Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(sharedProbe, 3, emptyIndex, out var vanillaShared));
            Assert.AreEqual(3, vanillaShared.VirtualQuantity);
            Assert.AreEqual(4, vanillaShared.Available);
            Assert.AreEqual(7, vanillaShared.AdjustAdmission(7, 4));
            Assert.AreEqual(0, vanillaShared.AdjustAdmission(7, 5));
            Assert.AreEqual(4, vanillaShared.AdjustFree(7));
            Assert.IsFalse(NativeStoragePrivateArmoryOccupancy.TryQuote(sharedProbe, -1, emptyIndex, out _));

            int checksum = 0;
            for (int phase = 0; phase < 2; phase++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20000; i++)
                {
                    bool unoptedQuoted = NativeStoragePrivateArmoryOccupancy.TryQuote(sharedProbe, 3, emptyIndex, out var unopted);
                    bool unmarkedQuoted = NativeStoragePrivateArmoryOccupancy.TryQuote(sharedProbe, 3, unrelated, out var unmarked);
                    if (!unoptedQuoted || !unmarkedQuoted)
                        Assert.Fail("Expected valid read-only Armory quotations.");
                    checksum += unopted.Available + unmarked.AdjustFree(7) + unopted.AdjustAdmission(7, 4);
                }
                if (phase == 1)
                    Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.AreEqual(600000, checksum);
        }

        [TestMethod]
        [DataRow(1, 0)]
        [DataRow(1, 51)]
        [DataRow(2, 50)]
        [DataRow(2, 251)]
        public void IncorrectPoolCapacityCannotAdmitANewExchangeOrChangeItsLedger(int pool, int capacity)
        {
            var kind = (StoragePool)pool;
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party", pool: kind);
            int fixedCapacity = kind == StoragePool.Armory ? 50 : 250;
            Apply(state, good, 1, Probe(kind: kind, capacity: fixedCapacity), 1);
            var before = Capture(state);
            NativeStorageProbe wrong = Probe(kind: kind, capacity: capacity);
            Assert.IsFalse(wrong.IsLive);
            Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, state.PrepareExchange(good, 2, wrong, 1, 0, out var rejected, out _));
            Assert.IsNull(rejected); EqualSnapshot(before, state);
            Assert.AreEqual(1L, state.GetLastSequence(good.OwnerGuid));
            // A retained completion is still checked before the now-invalid live probe.
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, state.PrepareExchange(good, 1, wrong, 1, 0, out rejected, out _));
            Assert.IsNull(rejected); EqualSnapshot(before, state);
        }

        [TestMethod]
        [DataRow(1, 50)]
        [DataRow(2, 250)]
        public void ForeignNativeOverfillKeepsValidClaimsAndAllowsThemToDrain(int pool, int capacity)
        {
            var kind = (StoragePool)pool;
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party", pool: kind);
            Apply(state, good, 1, Probe(kind: kind, capacity: capacity), 3);
            NativeStorageProbe overfull = Probe(kind: kind, nativeUsed: capacity + 100, capacity: capacity);
            Assert.IsTrue(overfull.IsLive);
            Assert.IsTrue(state.Reconcile(_ => overfull, out var candidate, out string reason), reason);
            Assert.AreSame(state, candidate);
            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded, state.PrepareExchange(good, 2, overfull, 1, 0, out var rejected, out _));
            Assert.IsNull(rejected);
            Apply(state, good, 2, overfull, -1);
            Assert.AreEqual(2, state.GetOccupied(1, 10, 1, kind));
            Assert.AreEqual(2, Balance(state, good).Quantity);
        }

        [TestMethod]
        public void ReceiptChecksPrecedeLiveBindingAndIncludeBuildingAndGoldIntent()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            Apply(state, good, 1, Probe(), 2, -5);
            var before = Capture(state);
            var gone = new NativeStorageProbe(false, 1, 10, 1, StoragePool.Armory, 0, 0);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, state.PrepareExchange(good, 1, gone, 2, -5, out var retry, out _));
            Assert.IsNull(retry);
            Assert.AreEqual(GoodsTransactionStatus.Conflict, state.PrepareExchange(good, 1, gone, 2, -6, out retry, out _));
            Assert.IsNull(retry);
            Assert.AreEqual(GoodsTransactionStatus.Conflict, state.PrepareExchange(good, 1, Probe(globalId: 11), 2, -5, out retry, out _));
            Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, state.PrepareExchange(good, 2, gone, 2, -5, out retry, out _));
            Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, state.PrepareExchange(good, 2, Probe(globalId: 11), 2, -5, out retry, out _));
            Assert.IsNull(retry);
            EqualSnapshot(before, state);
            Assert.AreEqual(0, state.GetOccupied(1, 11, 1, StoragePool.Armory));
            Assert.AreEqual(0, state.GetOccupied(1, 10, 2, StoragePool.Armory));
            Assert.AreEqual(0, state.GetOccupied(1, 10, 1, StoragePool.Granary));
        }

        [TestMethod]
        public void ABuildingCannotSpendAnotherBuildingsAllocationOfTheSameGood()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            Apply(state, good, 1, Probe(), 3);
            Apply(state, good, 2, Probe(2, 20), 7);
            var before = Capture(state);
            Assert.AreEqual(GoodsTransactionStatus.InsufficientStock, state.PrepareExchange(good, 3, Probe(), -4, 4, out var rejected, out _));
            Assert.IsNull(rejected); EqualSnapshot(before, state);
            Apply(state, good, 3, Probe(), -3, 3);
            Assert.AreEqual(1, state.RowCount);
            Assert.AreEqual(0, state.GetOccupied(1, 10, 1, StoragePool.Armory));
            Assert.AreEqual(7, Balance(state, good).Quantity);
        }

        [TestMethod]
        public void SingleExchangesKeepCanonicalRowsAcrossInsertionReplacementAndDeletion()
        {
            var state = new NativeStorageState();
            CustomGoodId first = Register(state, "a.owner"), last = Register(state, "z.owner");
            NativeStorageProbe low = Probe(1, 10), middle = Probe(101, 20), high = Probe(3999, 30);

            Apply(state, last, 1, middle, 3);
            Apply(state, first, 1, high, 2);
            Apply(state, first, 2, low, 5);
            Apply(state, first, 3, middle, 7);
            Apply(state, last, 2, high, 4);
            Apply(state, first, 4, middle, 1);
            Apply(state, first, 5, high, -2);
            Apply(state, last, 3, high, -4);

            var saved = Capture(state);
            Assert.IsTrue(NativeStorageState.TryRestore(state.GetRegistrations(), saved.Goods, saved.Stores,
                out var restored, out string reason), reason);
            EqualSnapshot(saved, restored);
            Assert.AreEqual(3, restored.RowCount);
            Assert.AreEqual(5, restored.GetQuantity(first, low));
            Assert.AreEqual(8, restored.GetQuantity(first, middle));
            Assert.AreEqual(3, restored.GetQuantity(last, middle));
            Assert.AreEqual(11, restored.GetOccupied(middle.Slot, middle.GlobalId, middle.PlayerId, middle.Kind));
            Assert.AreEqual(0, restored.GetOccupied(high.Slot, high.GlobalId, high.PlayerId, high.Kind));
        }

        [TestMethod]
        public void RestoreUnionsTheSavedCatalogAndKeepsAbsentOwnersDormantButOccupied()
        {
            var source = new NativeStorageState();
            CustomGoodId first = Register(source, "first.owner"), absent = Register(source, "absent.owner");
            Apply(source, first, 1, Probe(), 3); Apply(source, absent, 1, Probe(), 4);
            var saved = Capture(source);
            var active = new[] { new NativeStorageGoodRegistration(first, StoragePool.Armory) };
            Assert.IsTrue(NativeStorageState.TryRestore(active, saved.Goods, saved.Stores, out var restored, out string reason), reason);
            Assert.AreEqual(1, restored.GetRegistrations().Length);
            Assert.AreEqual(2, restored.GetRegistrations(false).Length);
            Assert.AreEqual(7, restored.GetOccupied(1, 10, 1, StoragePool.Armory));
            Assert.AreEqual(4, Balance(restored, absent).Quantity);
            Assert.AreEqual(GoodsTransactionStatus.UnknownGood, restored.PrepareExchange(absent, 2, Probe(), 1, 0, out var rejected, out _));
            Assert.IsNull(rejected);
            Assert.AreEqual(GoodsTransactionStatus.CapacityExceeded, restored.PrepareExchange(first, 2, Probe(nativeUsed: 40), 4, 0, out rejected, out _));
            Apply(restored, first, 2, Probe(nativeUsed: 40), 3);
            Assert.IsFalse(restored.TryRegister(absent, StoragePool.Granary, out _));
            Assert.IsTrue(restored.TryRegister(absent, StoragePool.Armory, out reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, restored.PrepareExchange(absent, 1, Probe(), 4, 0, out rejected, out _));
            Assert.AreEqual(6, Balance(restored, first).Quantity);
            Assert.AreEqual(4, Balance(restored, absent).Quantity);
            Assert.AreEqual(10, restored.GetOccupied(1, 10, 1, StoragePool.Armory));
            EqualSnapshot(saved, source);
        }

        [TestMethod]
        public void RestoreRejectsCrossEntryBalanceMismatchesAndPrivateLedgerHolds()
        {
            var source = new NativeStorageState();
            CustomGoodId good = Register(source, "third.party");
            Apply(source, good, 1, Probe(), 3);
            var earlier = Capture(source);
            Apply(source, good, 2, Probe(), 2);
            var later = Capture(source);
            var active = source.GetRegistrations();
            Assert.IsFalse(NativeStorageState.TryRestore(active, earlier.Goods, later.Stores, out var rejected, out _));
            Assert.IsNull(rejected);
            Assert.IsFalse(NativeStorageState.TryRestore(active, later.Goods, earlier.Stores, out rejected, out _));
            Assert.IsNull(rejected);

            var foreignLedger = new CustomGoodsInventory();
            CustomGoodsClient client = foreignLedger.ForOwner(good.OwnerGuid);
            Assert.IsTrue(client.TryRegister(good.LocalId, int.MaxValue, out _, out _));
            Assert.AreEqual(GoodsTransactionStatus.Applied, client.Apply(1, new[] { new GoodsChange(good, 1, 5) }));
            Assert.AreEqual(GoodsTransactionStatus.Reserved, client.Reserve(2, new[] { new GoodsChange(good, 1, -1) }, out _));
            Assert.IsFalse(NativeStorageState.TryRestore(active, foreignLedger.Capture(), later.Stores, out rejected, out _));
            Assert.IsNull(rejected);
            EqualSnapshot(later, source);
        }

        [TestMethod]
        [DataRow(1, 1000, 0)]
        [DataRow(1, 30, 30)]
        [DataRow(2, 1000, 0)]
        [DataRow(2, 150, 150)]
        public void RestoreRejectsImpossibleVirtualClaimsEvenWhenTheLedgerMatches(int pool, int firstQuantity, int secondQuantity)
        {
            var kind = (StoragePool)pool;
            var first = new CustomGoodId("third.party", "a");
            var second = new CustomGoodId("third.party", "b");
            var active = new[] { new NativeStorageGoodRegistration(first, kind), new NativeStorageGoodRegistration(second, kind) };
            (byte[] Goods, byte[] Stores) Snapshot(int a, int b)
            {
                var inventory = new CustomGoodsInventory();
                CustomGoodsClient client = inventory.ForOwner(first.OwnerGuid);
                Assert.IsTrue(client.TryRegister(first.LocalId, int.MaxValue, out _, out _));
                Assert.IsTrue(client.TryRegister(second.LocalId, int.MaxValue, out _, out _));
                var changes = new List<GoodsChange> { new GoodsChange(first, 1, a) };
                if (b != 0) changes.Add(new GoodsChange(second, 1, b));
                Assert.AreEqual(GoodsTransactionStatus.Applied, client.Apply(1, changes));
                // Synthetic schema-1 storage bytes deliberately bypass exchange validation.
                // Exact wire fields are necessary here: a matching, otherwise valid ledger
                // must not make an impossible persisted physical allocation trustworthy.
                using (var stream = new MemoryStream())
                {
                    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
                    {
                        writer.Write(0x3153474E); writer.Write(1); writer.Write(2);
                        writer.Write(first.OwnerGuid); writer.Write(first.LocalId); writer.Write((byte)kind);
                        writer.Write(second.OwnerGuid); writer.Write(second.LocalId); writer.Write((byte)kind);
                        writer.Write(b == 0 ? 1 : 2);
                        void Row(int goodIndex, int quantity)
                        {
                            writer.Write(goodIndex); writer.Write(1); writer.Write(10u);
                            writer.Write((byte)1); writer.Write((byte)kind); writer.Write(quantity);
                        }
                        Row(0, a);
                        if (b != 0) Row(1, b);
                    }
                    return (inventory.Capture(), stream.ToArray());
                }
            }
            int capacity = kind == StoragePool.Armory ? 50 : 250;
            var valid = Snapshot(capacity / 2, capacity - capacity / 2);
            Assert.IsTrue(NativeStorageState.TryRestore(active, valid.Goods, valid.Stores, out var existing, out string reason), reason);
            Assert.AreEqual(capacity, existing.GetOccupied(1, 10, 1, kind));
            var before = Capture(existing);
            var impossible = Snapshot(firstQuantity, secondQuantity);
            Assert.IsFalse(NativeStorageState.TryRestore(active, impossible.Goods, impossible.Stores, out var rejected, out reason));
            Assert.IsNull(rejected); Assert.IsFalse(string.IsNullOrEmpty(reason));
            EqualSnapshot(before, existing);
        }

        [TestMethod]
        public void SnapshotRoundtripIsCanonicalAndCorruptOrIncompatibleDataDoesNotProduceACandidate()
        {
            var source = new NativeStorageState();
            CustomGoodId first = Register(source, "z.owner", "a"), second = Register(source, "a.owner", "z", StoragePool.Granary);
            Apply(source, first, 1, Probe(), 3);
            Apply(source, second, 1, Probe(2, 20, kind: StoragePool.Granary, capacity: 250), 4);
            var saved = Capture(source);
            var active = source.GetRegistrations().Reverse().ToArray();
            Assert.IsTrue(NativeStorageState.TryRestore(active, saved.Goods, saved.Stores, out var restored, out string reason), reason);
            EqualSnapshot(saved, restored);
            var wrongKind = new[] { new NativeStorageGoodRegistration(first, StoragePool.Granary) };
            Assert.IsFalse(NativeStorageState.TryRestore(wrongKind, saved.Goods, saved.Stores, out var rejected, out _));
            Assert.IsNull(rejected);
            byte[] badMagic = (byte[])saved.Stores.Clone(); badMagic[0] ^= 0xFF;
            foreach (byte[] invalid in new[] { null, Array.Empty<byte>(), badMagic, saved.Stores.Take(saved.Stores.Length - 1).ToArray(),
                saved.Stores.Concat(new byte[] { 0 }).ToArray(), new byte[NativeStorageState.MaximumSnapshotBytes + 1] })
            {
                Assert.IsFalse(NativeStorageState.TryRestore(active, saved.Goods, invalid, out rejected, out reason));
                Assert.IsNull(rejected); Assert.IsFalse(string.IsNullOrEmpty(reason));
            }
            EqualSnapshot(saved, source);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        [DataRow(3)]
        public void ReconciliationLosesStockForDestroyedReusedCapturedOrRetypedBuildings(int change)
        {
            var source = new NativeStorageState();
            CustomGoodId good = Register(source, "third.party");
            Apply(source, good, 1, Probe(), 3); Apply(source, good, 2, Probe(2, 20), 4);
            NativeStorageProbe first = change switch {
                0 => new NativeStorageProbe(false, 1, 10, 1, StoragePool.Armory, 0, 50),
                1 => Probe(globalId: 11),
                2 => Probe(player: 2),
                _ => Probe(kind: StoragePool.Granary, capacity: 250) };
            int calls = 0;
            NativeStorageProbe Read(int slot) { calls++; return slot == 1 ? first : Probe(2, 20); }
            var before = Capture(source);
            Assert.IsTrue(source.Reconcile(Read, out var candidate, out string reason), reason);
            Assert.AreNotSame(source, candidate);
            Assert.AreEqual(2, calls);
            Assert.AreEqual(1, candidate.RowCount);
            Assert.AreEqual(0, candidate.GetOccupied(1, 10, 1, StoragePool.Armory));
            Assert.AreEqual(4, candidate.GetOccupied(2, 20, 1, StoragePool.Armory));
            Assert.AreEqual(4, Balance(candidate, good).Quantity);
            Assert.AreEqual(3L, candidate.GetLastSequence(good.OwnerGuid));
            EqualSnapshot(before, source);
        }

        [TestMethod]
        public void RestoredStorageReconciliationReadsEachOccupiedSlotOnceInAscendingOrder()
        {
            var source = new NativeStorageState();
            CustomGoodId first = Register(source, "z.owner"), second = Register(source, "a.owner");
            NativeStorageProbe low = Probe(1, 10), middle = Probe(101, 20), high = Probe(3999, 30);
            Apply(source, first, 1, high, 3);
            Apply(source, first, 2, middle, 4);
            Apply(source, second, 1, low, 5);
            Apply(source, second, 2, high, 2);
            var saved = Capture(source);
            Assert.IsTrue(NativeStorageState.TryRestore(source.GetRegistrations(), saved.Goods, saved.Stores,
                out var restored, out string reason), reason);

            var calls = new List<int>();
            bool reuseMiddleSlot = false;
            NativeStorageProbe Read(int slot)
            {
                calls.Add(slot);
                if (slot == low.Slot) return low;
                if (slot == middle.Slot) return reuseMiddleSlot ? Probe(101, 21) : middle;
                return high;
            }

            Assert.IsTrue(restored.Reconcile(Read, out var unchanged, out reason), reason);
            Assert.AreSame(restored, unchanged);
            CollectionAssert.AreEqual(new[] { 1, 101, 3999 }, calls);
            calls.Clear();
            reuseMiddleSlot = true;
            Assert.IsTrue(restored.Reconcile(Read, out var candidate, out reason), reason);
            Assert.AreNotSame(restored, candidate);
            CollectionAssert.AreEqual(new[] { 1, 101, 3999 }, calls);
            Assert.AreEqual(3, candidate.RowCount);
            Assert.AreEqual(5, candidate.GetOccupied(high.Slot, high.GlobalId, high.PlayerId, high.Kind));
            Assert.AreEqual(0, candidate.GetQuantity(first, middle));
            Assert.AreEqual(3L, candidate.GetLastSequence(first.OwnerGuid));
            Assert.AreEqual(2L, candidate.GetLastSequence(second.OwnerGuid));
            EqualSnapshot(saved, restored);

            calls.Clear();
            Assert.IsTrue(candidate.Reconcile(Read, out unchanged, out reason), reason);
            Assert.AreSame(candidate, unchanged);
            CollectionAssert.AreEqual(new[] { 1, 3999 }, calls);
        }

        [TestMethod]
        public void ReconciliationBatchesLargeLossesAndLeavesTheOriginalWorldUntouchedOnFailure()
        {
            var source = new NativeStorageState();
            var goods = new List<CustomGoodId>();
            for (int i = 0; i < 40; i++)
            {
                CustomGoodId good = Register(source, "third.party", "good-" + i);
                goods.Add(good); Apply(source, good, i + 1, Probe(), 1);
            }
            Assert.IsTrue(source.Reconcile(_ => default, out var candidate, out string reason), reason);
            Assert.IsFalse(candidate.HasRows);
            Assert.AreEqual(42L, candidate.GetLastSequence("third.party"));
            foreach (CustomGoodId good in goods) Assert.AreEqual(0, Balance(candidate, good).Quantity);
            Assert.AreEqual(40, source.GetOccupied(1, 10, 1, StoragePool.Armory));
            var before = Capture(source);
            Assert.IsFalse(source.Reconcile(_ => throw new InvalidOperationException("probe failed"), out var failed, out reason));
            Assert.AreSame(source, failed); EqualSnapshot(before, source);
        }

        [TestMethod]
        public void ExhaustedMaintenanceSequencesDoNotPartiallyDiscardRows()
        {
            var source = new NativeStorageState();
            CustomGoodId good = Register(source, "third.party");
            Apply(source, good, long.MaxValue, Probe(), 3);
            var before = Capture(source);
            Assert.IsFalse(source.Reconcile(_ => default, out var candidate, out string reason));
            Assert.AreSame(source, candidate); Assert.IsFalse(string.IsNullOrEmpty(reason));
            EqualSnapshot(before, source);
            object publication = source.PublicationIdentity;
            Assert.IsFalse(source.TryRetire(good, out candidate, out var retired, out reason));
            Assert.IsNull(candidate); Assert.AreEqual(0, retired.Length);
            Assert.IsFalse(string.IsNullOrEmpty(reason));
            Assert.AreSame(publication, source.PublicationIdentity);
            EqualSnapshot(before, source);
        }

        [TestMethod]
        public void RetirementDrainsOnlyTheExactDormantGoodAndReturnsIndependentBuildingValues()
        {
            var source = new NativeStorageState();
            CustomGoodId target = Register(source, "target.owner"), sibling = Register(source, "target.owner", "other"),
                foreign = Register(source, "foreign.owner");
            NativeStorageProbe first = Probe(), second = Probe(2, 20, 2);
            Apply(source, target, 1, first, 3); Apply(source, target, 2, second, 4);
            Apply(source, sibling, 3, first, 2); Apply(source, foreign, 1, first, 5);
            var saved = Capture(source);
            var registrations = source.GetRegistrations().Where(entry => !entry.Good.Equals(target)).ToArray();
            Assert.IsTrue(NativeStorageState.TryRestore(registrations, saved.Goods, saved.Stores, out var loaded, out string reason), reason);
            var before = Capture(loaded);
            object publication = loaded.PublicationIdentity, cargoPublication = loaded.CargoPublicationIdentity;

            Assert.IsTrue(loaded.TryRetire(target, out var candidate, out var retired, out reason), reason);
            Assert.AreNotSame(loaded, candidate);
            Assert.IsTrue(retired.Select(row => (row.Good, row.Slot, row.GlobalId, row.Player, row.Kind, row.Quantity)).SequenceEqual(new[] {
                (target, 1, 10u, 1, StoragePool.Armory, 3), (target, 2, 20u, 2, StoragePool.Armory, 4) }));
            Assert.AreSame(publication, loaded.PublicationIdentity);
            Assert.AreSame(cargoPublication, loaded.CargoPublicationIdentity);
            EqualSnapshot(before, loaded); EqualSnapshot(saved, source);
            Assert.AreEqual(0, Balance(candidate, target, 1).Quantity);
            Assert.AreEqual(0, Balance(candidate, target, 2).Quantity);
            Assert.AreEqual(2, Balance(candidate, sibling).Quantity);
            Assert.AreEqual(5, Balance(candidate, foreign).Quantity);
            Assert.AreEqual(7, candidate.GetOccupied(1, 10, 1, StoragePool.Armory));
            Assert.AreEqual(0, candidate.GetOccupied(2, 20, 2, StoragePool.Armory));
            Assert.AreEqual(4L, candidate.GetLastSequence(target.OwnerGuid));
            Assert.AreEqual(1L, candidate.GetLastSequence(foreign.OwnerGuid));
            Assert.AreEqual(3, candidate.GetRegistrations(false).Length);
            Assert.AreEqual(2, candidate.GetRegistrations().Length);
            Assert.IsFalse(candidate.TryGetQuantity(target, first, out _, out _), "Retirement activated the dormant target.");
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied,
                candidate.PrepareExchange(sibling, 3, first, 2, 0, out var replay, out _));
            Assert.IsNull(replay);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied,
                candidate.PrepareExchange(foreign, 1, first, 5, 0, out replay, out _));
            Assert.IsNull(replay);

            var retiredSave = Capture(candidate);
            Assert.IsTrue(NativeStorageState.TryRestore(candidate.GetRegistrations(), retiredSave.Goods, retiredSave.Stores,
                out var restored, out reason), reason);
            EqualSnapshot(retiredSave, restored);
            Assert.IsTrue(candidate.TryRetire(target, out var empty, out var noRows, out reason), reason);
            Assert.AreSame(candidate, empty); Assert.AreEqual(0, noRows.Length);
            Assert.AreEqual(4L, empty.GetLastSequence(target.OwnerGuid));
            retired[0] = default; // The caller owns these values, never either state's published rows.
            EqualSnapshot(retiredSave, candidate); EqualSnapshot(before, loaded);
        }

        [TestMethod]
        public void CreatedArmoryCatalogIdentityRoundTripsDormantWithoutChangingForeignStock()
        {
            var source = new NativeStorageState();
            var target = new CustomGoodId("created.private.owner", "armor");
            var foreign = Register(source, "foreign.owner");
            var building = Probe();
            Apply(source, foreign, 1, building, 2);

            Assert.IsTrue(source.TryRegisterDormantArmory(target, out string reason), reason);
            Assert.IsTrue(source.TryRegisterDormantArmory(target, out reason), reason);
            Assert.IsFalse(source.TryRegisterDormantArmory(foreign, out _));
            var saved = Capture(source);
            Assert.IsTrue(NativeStorageState.TryRestore(source.GetRegistrations(), saved.Goods, saved.Stores,
                out var reopened, out reason), reason);

            Assert.IsTrue(reopened.TryValidateRetiredTarget(target, out reason), reason);
            Assert.AreEqual(StoragePool.Armory, reopened.GetRegistrations(false).Single(row => row.Good.Equals(target)).Kind);
            Assert.IsFalse(reopened.GetRegistrations().Any(row => row.Good.Equals(target)));
            Assert.IsFalse(reopened.TryGetQuantity(target, building, out _, out _));
            Assert.AreEqual(0, Balance(reopened, target, 1).Quantity);
            Assert.AreEqual(0L, reopened.GetLastSequence(target.OwnerGuid));
            Assert.AreEqual(2, Balance(reopened, foreign, 1).Quantity);
            Assert.AreEqual(1L, reopened.GetLastSequence(foreign.OwnerGuid));
            EqualSnapshot(saved, reopened);
        }

        [TestMethod]
        public void RetirementOfAKnownEmptyGoodIsANoOpAndUnknownGoodsCannotInventAuthority()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            var before = Capture(state);
            object publication = state.PublicationIdentity, cargoPublication = state.CargoPublicationIdentity;
            Assert.IsTrue(state.TryRetire(good, out var candidate, out var retired, out string reason), reason);
            Assert.AreSame(state, candidate); Assert.AreEqual(0, retired.Length);
            Assert.AreEqual(0L, state.GetLastSequence(good.OwnerGuid));
            foreach (CustomGoodId unknown in new[] { default(CustomGoodId), new CustomGoodId(good.OwnerGuid, "unknown") })
            {
                Assert.IsFalse(state.TryRetire(unknown, out candidate, out retired, out reason));
                Assert.IsNull(candidate); Assert.AreEqual(0, retired.Length); Assert.IsFalse(string.IsNullOrEmpty(reason));
            }
            Assert.AreSame(publication, state.PublicationIdentity);
            Assert.AreSame(cargoPublication, state.CargoPublicationIdentity);
            EqualSnapshot(before, state);
        }

        [TestMethod]
        public void RetirementRefusesPreparedAndUndeliveredCargoEvenWithoutPhysicalRows()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            var empty = Capture(state);
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                state.PrepareCreateCargo(good, 1, 1, 8, out var create, out var lot, out string reason), reason);
            Assert.IsFalse(state.TryRetire(good, out var candidate, out var retired, out _));
            Assert.IsNull(candidate); Assert.AreEqual(0, retired.Length); Assert.IsTrue(create.IsPrepared);
            create.Dispose(); EqualSnapshot(empty, state);

            Assert.AreEqual(GoodsTransactionStatus.Applied,
                state.PrepareCreateCargo(good, 1, 1, 8, out create, out lot, out reason), reason);
            using (create) create.Publish();
            var issued = Capture(state);
            Assert.AreEqual(0, state.RowCount);
            Assert.IsFalse(state.TryRetire(good, out candidate, out retired, out reason));
            Assert.IsNull(candidate); Assert.AreEqual(0, retired.Length); Assert.IsFalse(string.IsNullOrEmpty(reason));
            EqualSnapshot(issued, state);
            Assert.AreEqual(0L, state.GetLastSequence(good.OwnerGuid));
            Assert.IsTrue(state.TryGetCargo(good.OwnerGuid, 1, out var retained)); Assert.AreEqual(8, retained.Remaining);

            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareDiscardCargo(lot, out var discard, out _, out reason), reason);
            using (discard) discard.Publish();
            var terminal = Capture(state);
            Assert.IsTrue(state.TryRetire(good, out candidate, out retired, out reason), reason);
            Assert.AreSame(state, candidate); Assert.AreEqual(0, retired.Length);
            Assert.IsTrue(candidate.HasCargoHistory); Assert.AreEqual(1L, candidate.GetLastCargoSequence(good.OwnerGuid));
            Assert.IsTrue(NativeStorageState.TryRestore(candidate.GetRegistrations(), terminal.Goods, terminal.Stores,
                out var restored, out reason), reason);
            EqualSnapshot(terminal, restored);
        }

        [TestMethod]
        public void RetirementKeepsTerminalAndForeignCargoReplayThroughThePairedCodec()
        {
            var source = new NativeStorageState();
            CustomGoodId target = Register(source, "target.owner"), foreign = Register(source, "foreign.owner");
            Apply(source, target, 1, Probe(), 3);
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                source.PrepareCreateCargo(target, 1, 1, 8, out var create, out var targetLot, out string reason), reason);
            using (create) create.Publish();
            Assert.AreEqual(GoodsTransactionStatus.Applied, source.PrepareDiscardCargo(targetLot, out var discard, out _, out reason), reason);
            using (discard) discard.Publish();
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                source.PrepareCreateCargo(foreign, 1, 1, 8, out create, out var foreignLot, out reason), reason);
            using (create) create.Publish();
            Assert.AreEqual(GoodsTransactionStatus.Applied,
                source.PrepareDepositCargo(foreignLot, Probe(), 3, out var deposit, out _, out reason), reason);
            using (deposit) deposit.Publish();
            var saved = Capture(source);
            var registrations = new[] { new NativeStorageGoodRegistration(foreign, StoragePool.Armory) };
            Assert.IsTrue(NativeStorageState.TryRestore(registrations, saved.Goods, saved.Stores, out var loaded, out reason), reason);
            Assert.IsTrue(loaded.TryRetire(target, out var candidate, out var retired, out reason), reason);
            Assert.AreEqual(1, retired.Length); Assert.AreEqual(3, retired[0].Quantity);
            Assert.AreEqual(2, candidate.GetRegistrations(false).Length); Assert.AreEqual(1, candidate.GetRegistrations().Length);
            Assert.IsTrue(candidate.HasCargoHistory); Assert.AreEqual(2, candidate.StoresSchema);
            Assert.AreEqual(2, candidate.CargoRecordCount);
            Assert.AreEqual(1L, candidate.GetLastCargoSequence(target.OwnerGuid));
            Assert.AreEqual(1L, candidate.GetLastCargoSequence(foreign.OwnerGuid));
            Assert.IsTrue(candidate.TryGetCargo(target.OwnerGuid, 1, out var terminal));
            Assert.AreEqual(0, terminal.Remaining); Assert.AreEqual(NativeStorageState.CargoReceiptKind.Discard, terminal.Receipt.Kind);
            var retiredSave = Capture(candidate);
            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied,
                candidate.PrepareDepositCargo(foreignLot, Probe(), 3, out var replay, out var retained, out reason), reason);
            Assert.IsNull(replay); Assert.AreEqual(5, retained.Remaining); Assert.AreEqual(3, Balance(candidate, foreign).Quantity);
            Assert.AreEqual(0, Balance(candidate, target).Quantity);
            EqualSnapshot(retiredSave, candidate); EqualSnapshot(saved, loaded); EqualSnapshot(saved, source);
            Assert.IsTrue(NativeStorageState.TryRestore(candidate.GetRegistrations(), retiredSave.Goods, retiredSave.Stores,
                out var restored, out reason), reason);
            EqualSnapshot(retiredSave, restored);
        }

        [TestMethod]
        public void WarmUnchangedReconciliationAndMarkedReadsAllocateNothing()
        {
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            NativeStorageProbe building = Probe();
            Apply(state, good, 1, building, 3);
            Func<int, NativeStorageProbe> read = _ => building;
            for (int i = 0; i < 100; i++) state.Reconcile(read, out _, out _);
            NativeStorageState candidate = null;
            bool success = true; int occupied = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                success &= state.Reconcile(read, out candidate, out _);
                occupied += state.GetOccupied(1, 10, 1, StoragePool.Armory);
                occupied += state.GetOccupied(2, 20, 1, StoragePool.Armory);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsTrue(success); Assert.AreSame(state, candidate);
            Assert.AreEqual(3000, occupied); Assert.AreEqual(0L, allocated);

            // Timing is separate from allocation measurement. This synthetic .NET 10 fixture
            // has one claimed store and does not measure installed hooks, Unity/Mono or FPS.
            const int timingIterations = 10000;
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < timingIterations; i++)
            {
                success &= state.Reconcile(read, out candidate, out _);
                occupied += state.GetOccupied(1, 10, 1, StoragePool.Armory);
                occupied += state.GetOccupied(2, 20, 1, StoragePool.Armory);
            }
            double milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            TestContext.WriteLine("STORAGE_STATE_TIMING runtime={0}; synthetic_claimed_stores=1; iterations={1}; reconciliation_and_two_reads_ms={2:F3}",
                System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, timingIterations, milliseconds);
            Assert.IsTrue(success); Assert.AreSame(state, candidate);
            Assert.AreEqual(33000, occupied);
        }

        [TestMethod]
        public void WarmPreparedPublicationAllocatesNothing()
        {
            NativeStorageState.WarmPublication();
            var state = new NativeStorageState();
            CustomGoodId good = Register(state, "third.party");
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, 1, Probe(), 3, -1, out var plan, out string reason), reason);
            long before = GC.GetAllocatedBytesForCurrentThread();
            plan.Publish();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            plan.Dispose();
            Assert.AreEqual(0L, allocated);
            Assert.AreEqual(3, Balance(state, good).Quantity);
        }
    }
}
