using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        private static byte[] MapWithForeignStock(int count)
        {
            var shared = new NativeStorageState();
            Assert.IsTrue(shared.TryRegister(PrivateRestoreForeignGood, StoragePool.Granary, out string reason), reason);
            for (int index = 1; index < count; index++)
            {
                var good = new CustomGoodId(EditorCatalogOwner, EditorCatalogId(index));
                Assert.IsTrue(shared.TryRegister(good, StoragePool.Granary, out reason), reason);
            }
            RetirementStock(shared, PrivateRestoreForeignGood, 11, 9);
            return VersionedSaveRecordCodec.Encode(2, 2, Entries(shared));
        }

        private static NativeStorageRuntime.PrivateArmoryLoadedMap<PrivateRestoreStock> PrepareLoadedMap(
            CreatedArmoryFixture fixture, MissionStartKind kind, VersionedSaveLoadSource source, byte[] nativeRecord)
        {
            NativeStorageRuntime.PrivateArmoryLoadedMap<PrivateRestoreStock> prepared = null;
            fixture.Member.PreparedObserver = load =>
            {
                Assert.AreEqual(VersionedSaveLoadStatus.NoRecord, load.Status);
                Assert.IsTrue(fixture.Owner.TryPrepareLoadedMap(load, new PrivateRestoreStock(0),
                    out prepared, out string reason), reason);
            };
            fixture.Binding.Begin(kind);
            fixture.Binding.Read(nativeRecord, fixture.Binding.Session, source);
            fixture.Member.PreparedObserver = null;
            Assert.IsNotNull(prepared);
            return prepared;
        }

        [TestMethod]
        [DataRow(false, 1)]
        [DataRow(true, 0)]
        [DataRow(false, NativeStorageState.MaximumGoods - 1)]
        [DataRow(false, NativeStorageState.MaximumGoods)]
        public void NativeStorageArmoryLoadedMapHonorsCatalogCapacityAndReopensFirstProtectedSave(bool editorMap,
            int historicalGoods)
        {
            WithCreatedArmory(false, true, fixture =>
            {
                var source = editorMap ? VersionedSaveLoadSource.EditorMap : VersionedSaveLoadSource.MapToPlay;
                var kind = editorMap ? MissionStartKind.EditorLoaded : MissionStartKind.NewGame;
                var prepared = PrepareLoadedMap(fixture, kind, source, editorMap ? null : MapWithForeignStock(historicalGoods));
                Assert.IsFalse(prepared.TryPublish(out _, out _), "The map has yet to complete ManagedReady.");
                fixture.Binding.Ready();

                var granary = RetirementBuilding(11);
                RetirementProbes(fixture.Binding, slot => slot == fixture.Armory.Slot ? fixture.Armory : RetirementBuilding(slot));
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int before));
                Assert.AreEqual(editorMap ? 0 : 9, before);
                if (!editorMap)
                    Assert.IsTrue(fixture.Owner.TryPublishArchivedAbsence(out string earlyReason), earlyReason);
                var beforeState = fixture.Binding.CurrentState;
                Assert.AreEqual(historicalGoods, beforeState.GetRegistrations(false).Length);
                Assert.IsFalse(beforeState.TryValidateRetiredTarget(fixture.Binding.Good, out _),
                    "The loaded NativeStorage catalog must lack the target before typing the empty state.");

                bool applied = prepared.TryPublish(out var status, out string reason);
                if (historicalGoods == NativeStorageState.MaximumGoods)
                {
                    Assert.IsFalse(applied);
                    Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                    StringAssert.Contains(reason, "catalog");
                    Assert.AreSame(beforeState, fixture.Binding.CurrentState);
                    Assert.IsFalse(prepared.TryReadCurrent(out var unavailable, out _));
                    Assert.IsNull(unavailable);
                    Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int retainedForeign));
                    Assert.AreEqual(before, retainedForeign);
                    Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out int retainedArmory),
                        "The verified empty capacity selection must survive refusal.");
                    Assert.AreEqual(0, retainedArmory);
                    return;
                }

                Assert.IsTrue(applied, reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(prepared.TryReadCurrent(out var empty, out reason), reason);
                Assert.AreEqual((byte)0, empty.Quantity);
                Assert.IsTrue(prepared.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int unchanged));
                Assert.AreEqual(before, unchanged);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out int occupied));
                Assert.AreEqual(0, occupied);
                Assert.IsTrue(fixture.Binding.CurrentState.TryValidateRetiredTarget(fixture.Binding.Good,
                    StoragePool.Armory, out reason), reason);
                Assert.AreEqual(historicalGoods + 1, fixture.Binding.CurrentState.GetRegistrations(false).Length);

                fixture.Member.LoadedMapToken = prepared;
                fixture.Member.CaptureSelectedState = true;
                var archive = CapturePrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate);
                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, archive);
                Assert.IsFalse(prepared.TryReadCurrent(out _, out _));
                Assert.IsTrue(fixture.Member.Token.TryPublish(out status, out reason), reason);
                Assert.IsTrue(fixture.Member.Token.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)0, reopened.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int reopenedForeign));
                Assert.AreEqual(before, reopenedForeign);
                Assert.AreEqual(historicalGoods + 1, fixture.Binding.CurrentState.GetRegistrations(false).Length);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLoadedMapRefusesSaveGameNoRecordAtThePreparedBoundary()
        {
            WithCreatedArmory(false, true, fixture =>
            {
                bool called = false;
                fixture.Member.PreparedObserver = load =>
                {
                    Assert.AreEqual(VersionedSaveLoadStatus.NoRecord, load.Status);
                    Assert.IsFalse(fixture.Owner.TryPrepareLoadedMap(load, new PrivateRestoreStock(0), out var prepared, out _));
                    Assert.IsNull(prepared);
                    called = true;
                };
                fixture.Binding.Begin(MissionStartKind.LoadedSave);
                fixture.Binding.Read(null, fixture.Binding.Session, VersionedSaveLoadSource.SaveGame);
                fixture.Member.PreparedObserver = null;
                fixture.Binding.Ready();
                Assert.IsTrue(called);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLoadedMapRefusesAnAlreadyCataloguedTarget()
        {
            WithCreatedArmory(false, true, fixture =>
            {
                var native = State(false, out var existing, StoragePool.Armory);
                Assert.AreEqual(fixture.Binding.Good, existing);
                var record = VersionedSaveRecordCodec.Encode(2, 2, Entries(native));
                var prepared = PrepareLoadedMap(fixture, MissionStartKind.NewGame, VersionedSaveLoadSource.MapToPlay, record);
                fixture.Binding.Ready();
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(RetirementBuilding(11), out _));
                Assert.IsTrue(fixture.Binding.CurrentState.TryValidateRetiredTarget(fixture.Binding.Good, out string reason), reason);
                Assert.IsFalse(prepared.TryPublish(out _, out _));
                Assert.IsFalse(prepared.TryReadCurrent(out var unavailable, out _));
                Assert.IsNull(unavailable);
            });
        }
    }
}
