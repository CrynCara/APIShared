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
            CreatedArmoryFixture fixture, MissionStartKind kind, VersionedSaveLoadSource source, byte[] nativeRecord) =>
            PrepareLoadedMap(fixture.Binding, fixture.Member, fixture.Owner, kind, source, nativeRecord);

        private static NativeStorageRuntime.PrivateArmoryLoadedMap<PrivateRestoreStock> PrepareLoadedMap(
            RuntimeBinding binding, PrivateRestoreMember member, NativeStorageRuntime.PrivateArmoryCapacityOwner owner,
            MissionStartKind kind, VersionedSaveLoadSource source, byte[] nativeRecord)
        {
            NativeStorageRuntime.PrivateArmoryLoadedMap<PrivateRestoreStock> prepared = null;
            member.PreparedObserver = load =>
            {
                Assert.AreEqual(VersionedSaveLoadStatus.NoRecord, load.Status);
                Assert.IsTrue(owner.TryPrepareLoadedMap(load, new PrivateRestoreStock(0),
                    out prepared, out string reason), reason);
            };
            binding.Begin(kind);
            binding.Read(nativeRecord, binding.Session, source);
            member.PreparedObserver = null;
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
        public void NativeStorageArmoryLoadedMapCapacityCannotBorrowAReplacementMapsAbsence()
        {
            WithCreatedArmory(false, true, fixture =>
            {
                var stale = PrepareLoadedMap(fixture, MissionStartKind.NewGame, VersionedSaveLoadSource.MapToPlay, null);
                Assert.IsFalse(stale.TryPublishCapacityOnly(out _));
                fixture.Binding.Ready();
                Assert.IsTrue(stale.TryPublishCapacityOnly(out string reason), reason);

                var current = PrepareLoadedMap(fixture, MissionStartKind.NewGame, VersionedSaveLoadSource.MapToPlay, null);
                fixture.Binding.Ready();
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(RetirementBuilding(11), out _));
                Assert.IsFalse(stale.TryPublishCapacityOnly(out _));
                Assert.IsFalse(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out _),
                    "The stale token cannot use a different map's completed NoRecord delivery.");

                Assert.IsTrue(current.TryPublishCapacityOnly(out reason), reason);
                Assert.IsTrue(current.TryPublishCapacityOnly(out reason), reason);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out int occupied));
                Assert.AreEqual(0, occupied);
                Assert.IsFalse(current.TryReadCurrent(out _, out _));
                Assert.IsTrue(current.TryPublish(out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsFalse(current.TryPublishCapacityOnly(out _), "Capacity-only cannot replace typed state.");
            });
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void NativeStorageArmoryLoadedMapLiveUpdatePreservesTypedReplayAndFirstCheckpoint(bool editorMap)
        {
            WithCreatedArmory(false, true, fixture =>
            {
                var source = editorMap ? VersionedSaveLoadSource.EditorMap : VersionedSaveLoadSource.MapToPlay;
                var kind = editorMap ? MissionStartKind.EditorLoaded : MissionStartKind.NewGame;
                var token = PrepareLoadedMap(fixture, kind, source, MapWithForeignStock(1));
                var armory = fixture.Armory;
                var granary = RetirementBuilding(11);
                var accepted = new PrivateRestoreStock(4);
                var claims = new[] { ClaimFor(armory, 4) };
                Assert.IsFalse(token.TryReplaceCurrent(new PrivateRestoreStock(0), accepted, claims, out _));
                fixture.Binding.Ready();

                RetirementProbes(fixture.Binding, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int foreignBefore));
                Assert.AreEqual(9, foreignBefore);
                Assert.IsTrue(token.TryPublish(out _, out string reason), reason);
                var shared = fixture.Binding.CurrentState;
                Assert.IsTrue(token.TryReadCurrent(out var initial, out reason), reason);
                Assert.AreEqual((byte)0, initial.Quantity);
                Assert.IsTrue(token.TryReplaceCurrent(initial, accepted, claims, out reason), reason);
                claims[0] = ClaimFor(armory, 1);

                Assert.IsFalse(token.TryReplaceCurrent(initial, new PrivateRestoreStock(1), claims, out _));
                Assert.IsTrue(token.TryPublish(out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(token.TryReadCurrent(out var winner, out reason), reason);
                Assert.AreSame(accepted, winner);
                Assert.AreSame(shared, fixture.Binding.CurrentState);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(armory, out int occupied));
                Assert.AreEqual(4, occupied);

                fixture.Member.LoadedMapToken = token;
                fixture.Member.CaptureSelectedState = true;
                var archive = CapturePrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate);
                fixture.Member.ArmoryClaims = new[] { ClaimFor(armory, 4) };
                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, archive);
                Assert.IsFalse(token.TryReplaceCurrent(winner, new PrivateRestoreStock(1), claims, out _));
                Assert.IsTrue(fixture.Member.Token.TryPublish(out status, out reason), reason);
                Assert.IsTrue(fixture.Member.Token.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)4, reopened.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(armory, out occupied));
                Assert.AreEqual(4, occupied);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(granary, out int foreignAfter));
                Assert.AreEqual(foreignBefore, foreignAfter);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLoadedMapScopedCapacityUnblocksPendingForeignLegacyImport()
        {
            PrivateRestoreMember elected = null;
            ImportActor foreign = null;
            NativeStorageRuntime.PrivateArmoryCapacityOwner owner = null;
            var armory = new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, 45, 50);
            var granary = RetirementBuilding(11);
            using (var binding = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: new ArmoryStartupEffects(),
                configure: value =>
                {
                    elected = new PrivateRestoreMember(value, "map-armory-owner", 0);
                    var good = ForeignArmoryImportGood(value);
                    foreign = new ImportActor(value, good: good, identifier: "map-legacy-import",
                        allocations: new[] { new NativeStorageImportAllocation(good, armory.Slot, armory.GlobalId, 1, 3) });
                    Assert.IsTrue(value.Runtime.TryRegisterPrivateArmoryCapacity(value.Retirement, elected.Participant,
                        out owner, out string reason), reason);
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            {
                RetirementProbes(binding, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                var token = PrepareLoadedMap(binding, elected, owner, MissionStartKind.NewGame,
                    VersionedSaveLoadSource.MapToPlay, MapWithForeignStock(1));
                binding.Ready();

                Assert.IsTrue(foreign.Prepared, foreign.Reason);
                Assert.IsNotNull(foreign.Plan);
                Assert.IsTrue(binding.Runtime.HasPendingImports);
                var before = RetirementState(binding);
                Assert.IsFalse(token.TryPublish(out _, out _), "Typed publication must wait for the import.");
                var publicToken = new NativeStorageArmoryWorld<PrivateRestoreStock>(token);
                Assert.IsFalse(publicToken.TryBindAndPublishLoadedMap(out var earlyStatus, out _));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, earlyStatus);
                Assert.IsNull(binding.BoundWorld);
                Assert.IsFalse(binding.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out var status, out string reason));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);

                Assert.IsTrue(token.TryPublishCapacityOnly(out reason), reason);
                Assert.IsTrue(binding.Runtime.HasPendingImports);
                Assert.IsFalse(token.TryReadCurrent(out _, out _));
                Assert.IsFalse(binding.Runtime.TryGetNativeOccupied(armory, out _));
                Assert.AreSame(before, RetirementState(binding));
                Assert.AreEqual(0, before.GetQuantity(foreign.Good.Key, armory));
                Assert.IsFalse(before.TryGetCargo(foreign.Good.OwnerGuid, ImportActor.CreationSequence, out _));
                Assert.AreEqual(9, before.GetOccupied(granary.Slot, granary.GlobalId, granary.PlayerId, granary.Kind));

                Assert.IsTrue(binding.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsFalse(binding.Runtime.HasPendingImports);
                Assert.IsFalse(token.TryReadCurrent(out _, out _));

                Assert.IsTrue(token.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(token.TryReadCurrent(out var current, out reason), reason);
                Assert.AreEqual((byte)0, current.Quantity);
                Assert.IsTrue(binding.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(armory, out int imported));
                Assert.AreEqual(3, imported);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(granary, out int existing));
                Assert.AreEqual(9, existing);
                Assert.IsTrue(binding.CurrentState.TryGetCargo(foreign.Good.OwnerGuid, ImportActor.CreationSequence, out var cargo));
                Assert.AreEqual(ImportActor.Carried, cargo.Remaining);
            }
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
