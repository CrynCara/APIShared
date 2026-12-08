using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Economy;
using APIShared.Goods;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    // Actual stockpile state, commit aperture and public look/option values with the wallet
    // backend and the sector access replaced. The access double records calls; it does not
    // establish native record layout (NativeStockpileMarkerTests covers the raw writer), the
    // BD490 hook, the tile refresh or any in-game behavior.
    [TestClass]
    public unsafe sealed class NativeStockpileExchangeTests
    {
        private sealed class Backend : IGoodsWalletBackend, IDisposable
        {
            private readonly IntPtr buffer = Marshal.AllocHGlobal(22588 * 8);
            internal readonly object Gate = new object(), CurrentWorld = new object();
            internal bool Allowed = true;
            internal Backend() { for (int player = 1; player <= 8; player++) *Cell(player) = 0; }
            private int* Cell(int player) => GoodsWalletNative.GoldCell((GamePlayerResources*)((byte*)buffer + (player - 1) * 22588));
            internal int Gold { get => *Cell(1); set => *Cell(1) = value; }
            public bool IsReady => true;
            public object EngineMonitor => Gate;
            public object World => CurrentWorld;
            public bool HasAuthorityContext => Allowed;
            public bool TryGetGoldCell(int player, out int* cell) { cell = Cell(player); return true; }
            public void Dispose() => Marshal.FreeHGlobal(buffer);
        }

        private sealed class Access : IStockpileSectorAccess
        {
            internal readonly List<string> Calls = new List<string>();
            internal bool Valid = true;
            internal Action OnStore;
            public bool TryRead(int slot, out StockpileProbe probe) { probe = default; return false; }
            public bool TryReadPlayer(int playerId, List<StockpileProbe> sectors) => false;
            public bool TryValidate(StockpileMarkerWrite[] writes, out string reason)
            {
                Calls.Add("validate:" + writes.Length);
                reason = Valid ? string.Empty : "Stockpile slot changed.";
                return Valid;
            }
            public void Store(StockpileMarkerWrite[] writes) { Calls.Add("store:" + writes.Length); OnStore?.Invoke(); }
            public void Refresh(StockpileMarkerWrite[] writes) => Calls.Add("refresh:" + writes.Length);
        }

        private static NativeStorageState Setup(out CustomGoodId wax)
        {
            var state = new NativeStorageState(); wax = new CustomGoodId("stockpile.test", "wax");
            Assert.IsTrue(state.TryRegisterStockpile(wax, 48, out string reason), reason);
            return state;
        }
        private static StockpileProbe Empty(int slot) => StockpileProbe.FromCounters(slot, (uint)(slot * 10), 1, new int[25], 0, 0, 0, 0);

        private static NativeStorageState.PreparedStockpileChange Prepare(NativeStorageState state, CustomGoodId wax, long sequence, int slot, int delta)
        {
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareStockpileExchange(wax, sequence, Empty(slot), delta, 0, out var plan, out string reason), reason);
            return plan;
        }

        [TestMethod]
        public void CommitStoresMarkersBeforeThePublicationAndPaysGold()
        {
            var state = Setup(out var wax);
            var access = new Access();
            using (var backend = new Backend())
            {
                backend.Gold = 30;
                var engine = new NativeStorageExchangeEngine(backend);
                access.OnStore = () =>
                {
                    Assert.AreEqual(20, backend.Gold, "gold is stored first");
                    Assert.IsFalse(state.IsStockpileClaimed(7), "the marker is stored before the claim is published");
                };
                lock (backend.Gate)
                {
                    var plan = Prepare(state, wax, 1, 7, 5);
                    Assert.IsTrue(engine.TryPublishStockpile(plan, backend.CurrentWorld, 1, -10, access, out var status, out string reason), reason);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                }
                CollectionAssert.AreEqual(new[] { "validate:1", "store:1" }, access.Calls, "the refresh is the caller's post-commit step");
                Assert.AreEqual(20, backend.Gold);
                Assert.IsTrue(state.IsStockpileClaimed(7, 70));
                Assert.IsFalse(state.HasPreparedPublication);
            }
        }

        [TestMethod]
        public void RefusedPreconditionWritesNoMarkerNoGoldAndNoClaim()
        {
            var state = Setup(out var wax);
            var access = new Access { Valid = false };
            using (var backend = new Backend())
            {
                backend.Gold = 30;
                var engine = new NativeStorageExchangeEngine(backend);
                lock (backend.Gate)
                {
                    var plan = Prepare(state, wax, 1, 7, 5);
                    Assert.IsFalse(engine.TryPublishStockpile(plan, backend.CurrentWorld, 1, -10, access, out var status, out string reason));
                    Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                    StringAssert.Contains(reason, "changed");
                }
                CollectionAssert.AreEqual(new[] { "validate:1" }, access.Calls);
                Assert.AreEqual(30, backend.Gold);
                Assert.IsFalse(state.IsStockpileClaimed(7));
                Assert.IsFalse(state.HasPreparedPublication, "the refused plan is disposed");
                Assert.AreEqual(0, state.GetLastSequence(wax.OwnerGuid));
            }
        }

        [TestMethod]
        public void RevokedCapacityReservationRefusesBeforeAnyStore()
        {
            var state = Setup(out var wax);
            var access = new Access();
            var capacity = new StockpileCapacityPublication();
            capacity.Open(); capacity.Revoke();
            using (var backend = new Backend())
            {
                var engine = new NativeStorageExchangeEngine(backend, capacity.TryReserve);
                lock (backend.Gate)
                {
                    var plan = Prepare(state, wax, 1, 7, 5);
                    Assert.IsFalse(engine.TryPublishStockpile(plan, backend.CurrentWorld, 1, 0, access, out _, out string reason));
                    StringAssert.Contains(reason, "capacity protection");
                }
                Assert.IsFalse(access.Calls.Any(call => call.StartsWith("store")));
                Assert.IsFalse(state.IsStockpileClaimed(7));
            }
        }

        [TestMethod]
        public void InsufficientGoldAndMissingAuthorityRefuseWithoutStores()
        {
            var state = Setup(out var wax);
            var access = new Access();
            using (var backend = new Backend())
            {
                backend.Gold = 3;
                var engine = new NativeStorageExchangeEngine(backend);
                lock (backend.Gate)
                {
                    Assert.IsFalse(engine.TryPublishStockpile(Prepare(state, wax, 1, 7, 5), backend.CurrentWorld, 1, -10, access, out var status, out _));
                    Assert.AreEqual(GoodsTransactionStatus.InsufficientStock, status);
                    backend.Allowed = false;
                    Assert.IsFalse(engine.TryPublishStockpile(Prepare(state, wax, 1, 7, 5), backend.CurrentWorld, 1, 0, access, out status, out _));
                    Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                }
                Assert.AreEqual(0, access.Calls.Count);
                Assert.AreEqual(3, backend.Gold);
                Assert.IsFalse(state.HasPreparedPublication);
            }
        }

        [TestMethod]
        public void PublicLooksMapToVisibleMarkerCodes()
        {
            Assert.IsTrue(NativeStockpileLook.EmptyPad.IsEmptyPad);
            Assert.IsTrue(default(NativeStockpileLook).IsEmptyPad);
            Assert.AreEqual(StockpileMarker.PadVisualCode, default(NativeStockpileLook).VisualCode);
            Assert.AreEqual(147, NativeStockpileLook.VanillaPile(3).VisualCode, "full hops pile");
            Assert.AreEqual(162, NativeStockpileLook.VanillaPile(3, 1).VisualCode, "hops level 1 (LagerSpike: 163 - level)");
            Assert.AreEqual(StockpileMarker.FillLookBase + 4, NativeStockpileLook.VanillaFill(4).VisualCode, "stone fill look");
            Assert.IsTrue(NativeStockpileLook.VanillaFill(16).FollowsFill && !NativeStockpileLook.VanillaPile(16).FollowsFill);
            Assert.IsTrue(NativeStockpileLook.VanillaFill(1).IsEmptyPad, "logs have no stockpile art");
            Assert.IsTrue(NativeStockpileLook.VanillaPile(1).IsEmptyPad, "logs have no own stockpile art");
            Assert.IsTrue(NativeStockpileLook.VanillaPile(3, 17).IsEmptyPad);
            Assert.IsTrue(new NativeStockpileGoodOptions().Look.IsEmptyPad);
        }

        [TestMethod]
        public void StockpileOptionsRequireAStackSizeAndHaveNoOptOut()
        {
            Assert.IsFalse(NativeStorageRuntime.TryValidateStockpileOptions(null, out _, out _, out _));
            Assert.IsFalse(NativeStorageRuntime.TryValidateStockpileOptions(new NativeStockpileGoodOptions(), out _, out _, out string reason));
            StringAssert.Contains(reason, "stack size");
            Assert.IsFalse(NativeStorageRuntime.TryValidateStockpileOptions(new NativeStockpileGoodOptions { StackSize = 1001 }, out _, out _, out _));
            Assert.IsTrue(NativeStorageRuntime.TryValidateStockpileOptions(
                new NativeStockpileGoodOptions { StackSize = 48, Look = NativeStockpileLook.VanillaPile(3) }, out int stack, out int code, out reason), reason);
            Assert.AreEqual((48, 147), (stack, code));
            // Decision 8: stockpile goods always consume whole sectors; the options type has no opt-out.
            Assert.AreEqual(2, typeof(NativeStockpileGoodOptions).GetProperties().Length);
        }
    }
}
