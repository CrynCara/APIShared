using System;
using System.Collections.Generic;
using System.Reflection;
using APIShared.Economy;
using APIShared.Goods;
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
        public void OrdinaryCaptureWithStockpileDataKeepsTheUnprotectedRecordVersion()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);
            using (var fixture = new RuntimeBinding(false, cargo: false, seedStock: SeedWax(true), configure: InstallWax(sectors)))
            lock (fixture.Gate)
            {
                Assert.IsTrue(fixture.CurrentState.HasStockpileClaims);
                byte[] written = fixture.SaveCurrent();
                Assert.IsNotNull(written);
                var decoded = VersionedSaveRecordCodec.Decode(written, 2);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
                Assert.AreEqual(1, decoded.RecordVersion, "No cargo: stores schema 1, record version 1.");
                Assert.AreEqual(1, decoded.MinimumReaderVersion);
                CollectionAssert.AreEqual(new[] { "ledger", "stores" }, new List<string>(decoded.Entries.Names));
                Assert.IsTrue(decoded.Entries.TryGet("stores", out byte[] stores));
                Assert.AreEqual(1, BitConverter.ToInt32(stores, 4));
                Assert.AreEqual(0x314B5453, BitConverter.ToInt32(stores, stores.Length - 4 - 17 - 4), "The claim section follows the body.");
            }
        }

        // The protected cohort (reader 3) may only activate its own kind of world: an ordinary
        // record that carries stockpile data stays inactive there, without any marker activity.
        [TestMethod]
        public void ProtectedCohortRefusesARecordWithStockpileData()
        {
            var sectors = new RecordingSectors();
            sectors.Sectors[5] = PadMarker(5);
            using (var fixture = new RuntimeBinding(false, cargo: false, protectedStorage: true, activate: false,
                seedStock: SeedWax(true), configure: InstallWax(sectors)))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Runtime.TryGetStock(fixture.Good, 1, out _, out string reason));
                Assert.AreEqual("Protected native storage cannot carry stockpile-sector data.", reason);
                Assert.IsNull(fixture.BoundWorld);
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.AreEqual(0, sectors.Calls.Count);
            }
        }
    }
}
