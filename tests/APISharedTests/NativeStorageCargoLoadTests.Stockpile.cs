using System;
using System.Collections.Generic;
using System.Reflection;
using APIShared.Economy;
using APIShared.Goods;
using APIShared;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    // Stockpile sectors on the actual Runtime.Prepare/Loaded/Capture callbacks, the actual
    // registry and the actual mission clock (public handles route to the process runtime, so
    // the runtime's internal entry points are called directly). The sector access is a recording double: these
    // tests establish which marker writes the runtime plans and when it refuses, not the native
    // record layout, the BD490 hook or any in-game behavior.
    public sealed partial class NativeStorageCargoLoadTests
    {
        private const string StockpileOwner = "stockpile.owner";
        private const BindingFlags RuntimeFields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private sealed class RecordingSectors : IStockpileSectorAccess
        {
            internal readonly List<string> Calls = new List<string>();
            internal readonly Dictionary<int, StockpileProbe> Sectors = new Dictionary<int, StockpileProbe>();
            public bool TryRead(int slot, out StockpileProbe probe) => Sectors.TryGetValue(slot, out probe);
            public bool TryReadPlayer(int playerId, List<StockpileProbe> sectors)
            {
                foreach (var sector in Sectors.Values) if (sector.PlayerId == playerId) sectors.Add(sector);
                return true;
            }
            public bool TryValidate(StockpileMarkerWrite[] writes, out string reason)
            { Calls.Add("validate:" + writes.Length); reason = string.Empty; return true; }
            public void Store(StockpileMarkerWrite[] writes) => Calls.Add("store:" + writes.Length);
            public void Refresh(StockpileMarkerWrite[] writes) => Calls.Add("refresh:" + writes.Length);
        }

        // Visible EmptyPad marker (AGG 1, MAX 2, TYPE 0, RES 0) on a counter-free sector.
        private static StockpileProbe PadMarker(int slot) =>
            StockpileProbe.FromCounters(slot, (uint)(slot * 10), 1, new int[25], 1, StockpileMarker.PadVisualCode, 0, 0);

        // Registers wax as a stockpile good in the saved state and optionally claims slot 5 with 7 units.
        private static Action<NativeStorageState, CustomGoodId> SeedWax(bool claim) => (stock, _) =>
        {
            var wax = new CustomGoodId(StockpileOwner, "wax");
            Assert.IsTrue(stock.TryRegisterStockpile(wax, 48, out string reason), reason);
            if (!claim) return;
            Assert.AreEqual(GoodsTransactionStatus.Applied, stock.PrepareStockpileExchange(wax, 1,
                StockpileProbe.FromCounters(5, 50, 1, new int[25], 0, 0, 0, 0), 7, 0, out var plan, out reason), reason);
            using (plan) plan.Publish();
        };

        // The registered handle and the native seams; startup/hook installation is not executed.
        private static Action<RuntimeBinding> InstallWax(RecordingSectors sectors, Action<NativeStockpileGood> handle = null) => fixture =>
        {
            var good = new NativeStockpileGood(new CustomGoodId(StockpileOwner, "wax"), 48, StockpileMarker.PadVisualCode);
            typeof(NativeStorageRuntime).GetField("stockpileHandles", RuntimeFields).SetValue(fixture.Runtime, new[] { good });
            typeof(NativeStorageRuntime).GetField("stockpileCohortInstalled", RuntimeFields).SetValue(fixture.Runtime, true);
            fixture.Runtime.StockpileCohortAvailable = () => true;
            fixture.Runtime.StockpileAccess = sectors;
            handle?.Invoke(good);
        };

        [TestMethod]
        public void MultiplayerWorldRefusesEveryStockpilePathAndWritesNoMarker()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[9] = PadMarker(9);                       // orphan marker without a saved claim
            sectors.Sectors[6] = StockpileProbe.FromCounters(6, 60, 1, new int[25], 0, 0, 0, 0);
            NativeStockpileGood wax = null;
            using (var fixture = new RuntimeBinding(false, cargo: false, seedStock: SeedWax(false),
                configure: InstallWax(sectors, good => wax = good)))
            lock (fixture.Gate)
            {
                // Control: the single-player activation in the constructor released the orphan.
                CollectionAssert.AreEqual(new[] { "validate:1", "store:1", "refresh:1" }, sectors.Calls);
                Assert.IsTrue(fixture.Runtime.TryObserveStockpileSector(6, out var observed, out string reason), reason);
                Assert.AreEqual(NativeStockpileSectorState.NativeEmpty, observed.State);
                sectors.Calls.Clear();
                fixture.RefreshMode(true);
                Assert.IsFalse(fixture.Runtime.TryObserveStockpileSector(6, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryGetStockpileStock(wax, 1, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryGetStockpileQuantity(wax, observed, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryGetStockpileFreeSpace(wax, 1, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryFindStockpileSector(wax, true, 1, 1, null, null, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryFindStockpileSector(wax, false, 1, 1, null, null, out _, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.IsFalse(fixture.Runtime.TryExchangeStockpile(wax, observed, 1, 1, 0, out var status, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                Assert.IsFalse(fixture.Runtime.TryExchangeStockpilePlayer(wax, 1, 1, 1, 0, out status, out reason));
                Assert.AreEqual(NativeStorageRuntime.StockpileMultiplayerRefusal, reason);
                Assert.AreEqual(0L, fixture.CurrentState.GetLastSequence(StockpileOwner), "No refused path consumed a sequence.");
                Assert.AreEqual(0, sectors.Calls.Count, "Multiplayer never validates, stores or refreshes a marker.");
                // The pooled good of the same world stays usable in multiplayer.
                Assert.IsTrue(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out reason), reason);
                fixture.RefreshMode(false);
                Assert.IsTrue(fixture.Runtime.TryGetStockpileStock(wax, 1, out var balance, out reason), reason);
                Assert.AreEqual(0, balance.Quantity);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void MultiplayerLoadOfSavedClaimsStaysBlockedWithoutMarkerWrites(bool multiplayer)
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);                       // the saved claim's intact marker
            sectors.Sectors[9] = PadMarker(9);                       // an orphan marker
            NativeStockpileGood wax = null;
            using (var fixture = new RuntimeBinding(false, cargo: false, activate: false, seedStock: SeedWax(true),
                configure: InstallWax(sectors, good => wax = good)))
            lock (fixture.Gate)
            {
                fixture.RefreshMode(multiplayer);
                bool active = fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out string reason);
                Assert.AreEqual(!multiplayer, active, reason);
                if (multiplayer)
                {
                    StringAssert.Contains(reason, "multiplayer world cannot activate stockpile-sector claims");
                    Assert.IsNull(fixture.BoundWorld);
                    Assert.AreEqual(0, sectors.Calls.Count, "No marker is planned, validated or written.");
                    Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady, "The blocked world stays passive.");
                    Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _), "The block persists for this world.");
                    Assert.AreEqual(0, sectors.Calls.Count);
                }
                else
                {
                    // Single player binds the claim and releases only the orphan.
                    CollectionAssert.AreEqual(new[] { "validate:1", "store:1", "refresh:1" }, sectors.Calls);
                    Assert.IsTrue(fixture.Runtime.TryGetStockpileStock(wax, 1, out var balance, out reason), reason);
                    Assert.AreEqual(7, balance.Quantity);
                }
            }
        }

        [TestMethod]
        public void OrdinaryCaptureWithStockpileDataWritesRecordFourWithReaderFour()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);
            using (var fixture = new RuntimeBinding(false, cargo: false, seedStock: SeedWax(true), configure: InstallWax(sectors)))
            lock (fixture.Gate)
            {
                Assert.IsTrue(fixture.CurrentState.HasStockpileClaims);
                byte[] written = fixture.SaveCurrent();
                Assert.IsNotNull(written);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.TooNew, VersionedSaveRecordCodec.Decode(written, 2).Status,
                    "Reader 2 (develop) reports TooNew.");
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.TooNew, VersionedSaveRecordCodec.Decode(written, 3).Status,
                    "The protected reader 3 reports TooNew.");
                var decoded = VersionedSaveRecordCodec.Decode(written, 4);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
                Assert.AreEqual(4, decoded.RecordVersion, "The stockpile section declares record 4.");
                Assert.AreEqual(4, decoded.MinimumReaderVersion, "Older readers cannot read STK1.");
                CollectionAssert.AreEqual(new[] { "ledger", "stores" }, new List<string>(decoded.Entries.Names));
                Assert.IsTrue(decoded.Entries.TryGet("stores", out byte[] stores));
                Assert.AreEqual(1, BitConverter.ToInt32(stores, 4));
                Assert.AreEqual(0x314B5453, BitConverter.ToInt32(stores, stores.Length - 4 - 17 - 4), "The claim section follows the body.");
            }
        }

        // The protected cohort may only activate its own kind of world: an ordinary
        // record that carries stockpile data stays inactive there, without any marker activity.
        [TestMethod]
        public void ProtectedCohortKeepsAnOrdinaryStockpileRecordPassive()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedWax(true), configure: InstallWax(sectors)))
            lock (fixture.Gate)
            {
                // An ordinary stockpile record is 4/4: the protected reader reports it TooNew and keeps it passive.
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out string reason));
                Assert.AreEqual("The original storage cohort record must remain passive.", reason);
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord, "The bytes are kept.");
                Assert.IsNull(fixture.BoundWorld);
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.AreEqual(0, sectors.Calls.Count);
            }
        }
        // A protected cohort activates stockpile sectors together with its world: the planned marker
        // writes run once, inside the publication lease, and the stock is usable afterward.
        [TestMethod]
        public void ProtectedCohortActivatesStockpileSectorsWithItsWorld()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[9] = PadMarker(9);                       // an orphan marker
            NativeStockpileGood wax = null;
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedWax(false), configure: InstallWax(sectors, good => wax = good)))
            lock (fixture.Gate)
            {
                Assert.AreEqual(0, sectors.Calls.Count);
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);                 // an existing world without a storage record
                Assert.IsTrue(fixture.Runtime.TryGetStockpileStock(wax, 1, out var balance, out string reason), reason);
                Assert.AreEqual(0, balance.Quantity);
                CollectionAssert.AreEqual(new[] { "validate:1", "store:1", "refresh:1" }, sectors.Calls);
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsNotNull(fixture.BoundWorld);
                fixture.Ready();
            }
        }

        // The lease is refused (retained origin revoked): no marker is stored.
        [TestMethod]
        public void ProtectedCohortStoresNoMarkerWhenItsPublicationIsRefused()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[9] = PadMarker(9);
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedWax(false), configure: InstallWax(sectors)))
            lock (fixture.Gate)
            {
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);
                fixture.Registry.Unload();
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out _));
                Assert.IsFalse(sectors.Calls.Contains("store:1"));
                Assert.IsNull(fixture.BoundWorld);
                fixture.Ready();
            }
        }

            // #196 numbering: a stores entry with the STK1 section is record 4/4.
        private static NativeStorageState StockpileState(int visualCode = StockpileMarker.PadVisualCode)
        {
            var state = State(false, out _);
            Assert.IsTrue(state.TryRegisterStockpile(new CustomGoodId("stockpile.owner", "wax"), 48, visualCode, out string reason), reason);
            return state;
        }

        // An older build (develop: ordinary reader 2) reports a stockpile record TooNew and keeps it byte for byte.
        [TestMethod]
        public void OlderReaderTwoKeepsAStockpileRecordPassiveAndByteExact()
        {
            var state = StockpileState();
            Assert.AreEqual(4, state.RecordVersion);
            byte[] original = VersionedSaveRecordCodec.Encode(4, 4, Entries(state));
            var binding = new Binding(state.GetRegistrations());              // reader 2, as on develop
            binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked);
            Assert.IsNull(binding.Prepared.State);
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord);
            CollectionAssert.AreEqual(original, binding.SaveCurrent());
        }

        // The STK1 section under a lower record version or reader floor is refused; the bytes stay.
        [TestMethod]
        [DataRow(1, 1)]
        [DataRow(2, 2)]
        [DataRow(4, 2)]
        public void StockpileSectionBelowRecordFourStaysBlockedAndByteExact(int recordVersion, int minimumReader)
        {
            var state = StockpileState();
            byte[] original = VersionedSaveRecordCodec.Encode(recordVersion, minimumReader, Entries(state));
            var binding = new Binding(state.GetRegistrations(), 4);
            binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked);
            StringAssert.Contains(binding.Prepared.Reason, "record version 4 and minimum reader 4");
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord);
            CollectionAssert.AreEqual(original, binding.SaveCurrent());
        }

        // A valid 4/4 record restores; the stockpile catalog survives byte for byte.
        [TestMethod]
        public void RecordFourRestoresAndKeepsTheCatalog()
        {
            var state = StockpileState();
            var entries = Entries(state);
            var binding = new Binding(state.GetRegistrations(), 4);
            binding.Read(VersionedSaveRecordCodec.Encode(4, 4, entries));
            Assert.IsFalse(binding.Prepared.Blocked, binding.Prepared.Reason);
            Assert.IsTrue(binding.Prepared.State.RestoredStockpileSection);
            binding.Prepared.State.Capture(out _, out byte[] stores);
            CollectionAssert.AreEqual(entries["stores"], stores);
        }

        // A 4/4 record with a VanillaFill look restores and keeps that look byte for byte.
        [TestMethod]
        public void RecordFourRestoresAndKeepsTheFillLook()
        {
            var state = StockpileState(StockpileMarker.FillLookBase + 4);
            var entries = Entries(state);
            var binding = new Binding(state.GetRegistrations(), 4);
            binding.Read(VersionedSaveRecordCodec.Encode(4, 4, entries));
            Assert.IsFalse(binding.Prepared.Blocked, binding.Prepared.Reason);
            Assert.IsTrue(binding.Prepared.State.RestoredStockpileSection);
            binding.Prepared.State.Capture(out _, out byte[] stores);
            CollectionAssert.AreEqual(entries["stores"], stores);
        }

        // A 4/4 record whose look code this build does not know (here a fill look for a good without
        // a vanilla pile) is refused before anything is staged, and the loaded record is kept byte for byte.
        [TestMethod]
        public void RecordFourWithAnUnknownLookIsRefusedAndKeptByteExact()
        {
            var state = StockpileState(StockpileMarker.FillLookBase + 4);
            var entries = Entries(state);
            byte[] known = BitConverter.GetBytes(StockpileMarker.FillLookBase + 4), unknown = BitConverter.GetBytes(StockpileMarker.FillLookBase + 25);
            byte[] stores = entries["stores"];
            int at = -1;
            for (int i = 0; i + 4 <= stores.Length && at < 0; i++)
                if (stores[i] == known[0] && stores[i + 1] == known[1] && stores[i + 2] == known[2] && stores[i + 3] == known[3]) at = i;
            Assert.IsTrue(at >= 0, "The catalog carries the look code.");
            Array.Copy(unknown, 0, stores, at, 4);
            Assert.IsFalse(StockpileMarker.IsLookCode(StockpileMarker.FillLookBase + 25));
            byte[] original = VersionedSaveRecordCodec.Encode(4, 4, entries), before = (byte[])original.Clone();
            var binding = new Binding(state.GetRegistrations(), 4);
            binding.Read(original);
            Assert.IsTrue(binding.Prepared.Blocked); Assert.IsNull(binding.Prepared.State);
            Assert.IsTrue(binding.Handle.KeepsLoadedRecord);
            CollectionAssert.AreEqual(before, binding.SaveCurrent());
        }
        // The actual ordinary descriptor reads 1..4 but keeps protected3 passive (TooNew), and the
        // protected descriptor (reader 5: protected with stockpile) keeps an ordinary 4/4 record passive.
        [TestMethod]
        public void DescriptorsDeclareRecordFourAndKeepProtectedThreePassive()
        {
            using (var fixture = new RuntimeBinding(false))
            {
                VersionedSaveDataRegistration ordinary = fixture.Runtime.CreateSaveRegistration(false);
                VersionedSaveDataRegistration critical = fixture.Runtime.CreateSaveRegistration(true);
                Assert.AreEqual(4, ordinary.CurrentVersion);
                Assert.AreEqual(1, ordinary.MinimumReaderVersion);
                CollectionAssert.AreEqual(new[] { 3 }, new List<int>(ordinary.PassiveVersions));
                Assert.AreEqual(5, critical.CurrentVersion);
                CollectionAssert.AreEqual(new[] { 4 }, new List<int>(critical.PassiveVersions));
            }
        }
    }
}
