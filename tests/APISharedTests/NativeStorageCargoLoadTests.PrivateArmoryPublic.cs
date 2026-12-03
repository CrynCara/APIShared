using System;
using System.Threading.Tasks;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        // A small protected consumer uses the real fixture registry and receives
        // its exact Prepared delivery. Only the existing fixture's native leaves
        // are substituted. Capture takes the selected state through the public token.
        private sealed class PublicArmoryRecord
        {
            private readonly RuntimeBinding binding;
            private byte[] fingerprint;
            private byte quantity;

            internal readonly string Identifier;
            internal readonly CriticalSaveParticipant Participant;
            internal NativeStorageArmoryWorld<PrivateRestoreStock> Selected;
            internal Action<VersionedSaveLoad> Prepared;
            internal string CaptureFailure;

            internal PublicArmoryRecord(RuntimeBinding binding, string owner, string identifier)
            {
                this.binding = binding;
                Identifier = identifier;
                var registration = new VersionedSaveDataRegistration(owner, identifier, 2, 2,
                    new[] { "quantity", "companion", "cohort" }, Write, _ => { })
                {
                    Scope = VersionedSaveScope.SaveGamesAndMaps,
                    SimulationRelevant = true,
                    Prepared = load => Prepared?.Invoke(load)
                };
                Assert.IsTrue(binding.Registry.TryRegister(registration, out var handle, out string reason), reason);
                var options = new CriticalSaveOptions("cohort", 2, PrepareCapture, (_, __) => { })
                    { RequiresNativeStorage = true };
                Assert.IsTrue(binding.Registry.TryEnrollCriticalParticipant(owner, handle, options,
                    out Participant, out reason), reason);
            }

            private bool PrepareCapture(VersionedSaveContext context, ref object state)
            {
                // The public fingerprint method uses the process singleton, so
                // use the established fixture's identical per-runtime owner.
                if (!binding.Runtime.TryReadFrozenNativeStorageFingerprint(Participant, out fingerprint, out CaptureFailure))
                    return false;
                if (Selected == null || !Selected.TryReadCurrent(out var current, out CaptureFailure))
                    return false;
                quantity = current.Quantity;
                return true;
            }

            private bool Write(VersionedSaveWriter writer)
            {
                writer.Write("quantity", new[] { quantity });
                writer.Write("companion", fingerprint);
                return true;
            }
        }

        [TestMethod]
        public void NativeStoragePublicArmoryRegistrationRejectsForeignClientAndParticipantWithoutArming()
        {
            var effects = new ArmoryStartupEffects();
            using (var binding = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, configure: runtime =>
                {
                    string owner = runtime.Good.OwnerGuid;
                    var own = new PrivateRestoreMember(runtime, "facade-owned", 0);
                    var foreign = new PublicArmoryRecord(runtime, "another.owner", "facade-foreign");
                    var ownClient = new NativeStorageClient(owner);
                    var otherClient = new NativeStorageClient("another.owner");
                    Assert.IsFalse(otherClient.TryRegisterPrivateArmoryCapacity(runtime.Retirement, own.Participant,
                        out var wrongClient, out _));
                    Assert.IsNull(wrongClient);
                    Assert.IsFalse(ownClient.TryRegisterPrivateArmoryCapacity(runtime.Retirement, foreign.Participant,
                        out var wrongParticipant, out _));
                    Assert.IsNull(wrongParticipant);
                    Assert.AreEqual(0, effects.NativeInstalls);
                    Assert.AreEqual(0, effects.TickRegistrations);
                    Assert.IsNull(effects.RegisteredTick);
                    Assert.AreEqual(0, effects.Demand.Count);

                    Assert.IsTrue(ownClient.TryRegisterPrivateArmoryCapacity(runtime.Retirement, own.Participant,
                        out var capacity, out string reason), reason);
                    Assert.AreEqual(owner, capacity.OwnerGuid);
                    Assert.AreEqual(runtime.Retirement.GoodId, capacity.GoodId);
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(1, effects.TickRegistrations);
                    CollectionAssert.AreEqual(new[] { true }, effects.Demand);
                }))
            {
                Assert.IsNotNull(effects.RegisteredTick);
            }
        }

        private static (byte[] Native, byte[] Armory, byte[] Companion) CapturePublicArmoryArchive(RuntimeBinding binding,
            PublicArmoryRecord armory, PrivateRestoreMember companion)
        {
            var context = PrivateRestoreCaptureContext;
            using (var frame = binding.Registry.BeginCriticalWriterFrame(context))
            using (var preparation = binding.Registry.BeginParticipantPreparation(context))
            {
                binding.Runtime.FreezeProductionSave(true);
                try
                {
                    Assert.IsTrue(preparation.Prepare(), armory.CaptureFailure ?? companion.CaptureFailure);
                    frame.CompleteOwnedPreparation();
                    frame.PrepareOwnedCapture(context);
                    frame.Capture(context);
                    byte[] native = binding.SaveCurrent();
                    byte[] ownerBytes = binding.Saves[armory.Identifier](context);
                    byte[] companionBytes = binding.Saves[companion.Identifier](context);
                    Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                    return (native, ownerBytes, companionBytes);
                }
                finally { binding.Runtime.EndProductionSave(); }
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void NativeStoragePublicArmoryLoadedMapBindsColdStorageAndKeepsReplayState(bool editorMap)
        {
            WithCreatedArmory(false, true, fixture =>
            {
                var binding = fixture.Binding;
                var kind = editorMap ? MissionStartKind.EditorLoaded : MissionStartKind.NewGame;
                var source = editorMap ? VersionedSaveLoadSource.EditorMap : VersionedSaveLoadSource.MapToPlay;
                var granary = RetirementBuilding(11);
                var rack = fixture.Armory;
                RetirementProbes(binding, slot => slot == rack.Slot ? rack : RetirementBuilding(slot));
                var capacity = fixture.Owner.PublicHandle;
                var empty = new PrivateRestoreStock(0);
                NativeStorageArmoryWorld<PrivateRestoreStock> current = null;
                fixture.Member.PreparedObserver = load =>
                {
                    Assert.IsTrue(capacity.TryPrepareLoadedMap(load, empty, out current, out string prepareReason), prepareReason);
                };
                byte[] record = MapWithForeignStock(1);
                binding.Begin(kind);
                binding.Read(record, binding.Session, source);
                var stale = current;
                Assert.IsNotNull(stale);
                Assert.IsFalse(stale.TryBindAndPublishLoadedMap(out var status, out _));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                Assert.IsNull(binding.BoundWorld);

                // A replacement archive may share the same session and bytes. Its
                // completed absence must never authorize the old token to bind storage.
                binding.Read(record, binding.Session, source);
                fixture.Member.PreparedObserver = null;
                binding.Ready();
                Assert.IsNotNull(current);
                Assert.AreNotSame(stale, current);
                Assert.IsNull(binding.BoundWorld);
                Assert.IsFalse(stale.TryBindAndPublishLoadedMap(out status, out _));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                Assert.IsNull(binding.BoundWorld);
                Assert.IsFalse(current.TryPublish(out _, out _));
                Assert.IsNull(binding.BoundWorld);

                Assert.IsTrue(current.TryBindAndPublishLoadedMap(out status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(current.TryReadCurrent(out var initial, out reason), reason);
                Assert.AreSame(empty, initial);
                var accepted = new PrivateRestoreStock(4);
                var claims = new[] { new NativeStorageArmoryClaim(rack.Slot, rack.GlobalId, rack.PlayerId, 4) };
                Assert.IsTrue(current.TryReplaceCurrent(initial, accepted, claims, out reason), reason);

                // The world is already bound. A different thread must still own the
                // actual engine monitor, even when a valid replay needs no cold binding.
                var ungated = Task.Run(() =>
                {
                    bool replayed = current.TryBindAndPublishLoadedMap(out var replayStatus, out _);
                    return (Replayed: replayed, Status: replayStatus);
                });
                Assert.IsTrue(ungated.Wait(TimeSpan.FromSeconds(5)), "Ungated publication must refuse without waiting for the engine monitor.");
                Assert.IsFalse(ungated.Result.Replayed);
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, ungated.Result.Status);
                Assert.IsTrue(current.TryReadCurrent(out var afterUngated, out reason), reason);
                Assert.AreSame(accepted, afterUngated);

                Assert.IsTrue(current.TryBindAndPublishLoadedMap(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(current.TryReadCurrent(out var selected, out reason), reason);
                Assert.AreSame(accepted, selected);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(rack, out int privateOccupied));
                Assert.AreEqual(4, privateOccupied);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(granary, out int foreignOccupied));
                Assert.AreEqual(9, foreignOccupied);
            });
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void NativeStoragePublicArmoryLoadedMapUpdatesAndReopensThroughTheFacade(bool editorMap)
        {
            PublicArmoryRecord member = null;
            PrivateRestoreMember companion = null;
            NativeStorageArmoryCapacity capacity = null;
            using (var binding = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: new ArmoryStartupEffects(),
                configure: runtime =>
                {
                    member = new PublicArmoryRecord(runtime, runtime.Good.OwnerGuid, "facade-selected");
                    companion = new PrivateRestoreMember(runtime, "facade-companion", 0);
                    var client = new NativeStorageClient(runtime.Good.OwnerGuid);
                    Assert.IsTrue(client.TryRegisterPrivateArmoryCapacity(runtime.Retirement, member.Participant,
                        out capacity, out string registrationReason), registrationReason);
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            {
                var armory = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 10, 50);
                var granary = RetirementBuilding(11);
                RetirementProbes(binding, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                NativeStorageArmoryWorld<PrivateRestoreStock> map = null;
                var empty = new PrivateRestoreStock(0);
                member.Prepared = load =>
                {
                    Assert.AreEqual(VersionedSaveLoadStatus.NoRecord, load.Status);
                    Assert.IsTrue(capacity.TryPrepareLoadedMap(load, empty, out map, out string preparationReason), preparationReason);
                };
                companion.PreparedObserver = load =>
                {
                    Assert.IsFalse(capacity.TryPrepareLoadedMap(load, empty, out var foreign, out _),
                        "A different enrolled record cannot supply the elected receiver, even for the same plugin.");
                    Assert.IsNull(foreign);
                };
                binding.Begin(editorMap ? MissionStartKind.EditorLoaded : MissionStartKind.NewGame);
                binding.Read(MapWithForeignStock(1), binding.Session,
                    editorMap ? VersionedSaveLoadSource.EditorMap : VersionedSaveLoadSource.MapToPlay);
                companion.PreparedObserver = null;
                Assert.IsNotNull(map);
                Assert.IsFalse(map.TryPublishCapacityOnly(out _));
                Assert.IsFalse(map.TryPublish(out _, out _));
                binding.Ready();
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(granary, out int foreignBefore));
                Assert.AreEqual(9, foreignBefore);

                Assert.IsTrue(map.TryPublishCapacityOnly(out string reason), reason);
                Assert.IsFalse(map.TryReadCurrent(out var beforeSelection, out _));
                Assert.IsNull(beforeSelection);
                Assert.IsTrue(map.TryPublish(out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(map.TryReadCurrent(out var initial, out reason), reason);
                Assert.AreSame(empty, initial);
                var accepted = new PrivateRestoreStock(4);
                var claims = new[] { new NativeStorageArmoryClaim(armory.Slot, armory.GlobalId, armory.PlayerId, 4) };
                Assert.IsTrue(map.TryReplaceCurrent(initial, accepted, claims, out reason), reason);
                claims[0] = new NativeStorageArmoryClaim(armory.Slot, armory.GlobalId, armory.PlayerId, 1);
                Assert.IsFalse(map.TryReplaceCurrent(initial, new PrivateRestoreStock(1), claims, out _));
                Assert.IsTrue(map.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(map.TryReadCurrent(out var selected, out reason), reason);
                Assert.AreSame(accepted, selected);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(armory, out int used));
                Assert.AreEqual(4, used, "The private claim is owned independently of the caller's span.");

                member.Selected = map;
                var checkpoint = CapturePublicArmoryArchive(binding, member, companion);
                NativeStorageArmoryWorld<PrivateRestoreStock> archive = null;
                NativeStoragePrivateRestore<PrivateRestoreStock> ordinary = null;
                claims[0] = new NativeStorageArmoryClaim(armory.Slot, armory.GlobalId, armory.PlayerId, 4);
                member.Prepared = load =>
                {
                    Assert.AreEqual(VersionedSaveLoadStatus.Restored, load.Status);
                    var state = new PrivateRestoreStock(load.Entries["quantity"][0]);
                    byte[] companionFingerprint = load.Entries["companion"];
                    Assert.IsTrue(capacity.TryPrepareArchive(load, companionFingerprint, state, claims,
                        out archive, out string why), why);
                    Assert.IsTrue(binding.Retirement.TryPreparePrivateRestore(member.Participant, load,
                        companionFingerprint, state, out ordinary, out why), why);
                };
                binding.BeforePrepare = () =>
                {
                    binding.Loads[member.Identifier](checkpoint.Armory);
                    binding.Loads[companion.Identifier](checkpoint.Companion);
                };
                binding.Begin(MissionStartKind.LoadedSave);
                binding.Read(checkpoint.Native, binding.Session);
                binding.BeforePrepare = null;
                Assert.IsNotNull(archive);
                Assert.IsNotNull(ordinary);
                Assert.IsFalse(archive.TryPublish(out _, out _));
                binding.Ready();

                Assert.IsFalse(map.TryReadCurrent(out _, out _));
                Assert.IsFalse(archive.TryPublishCapacityOnly(out _));
                Assert.IsFalse(archive.TryBindAndPublishLoadedMap(out var wrongKindStatus, out _));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, wrongKindStatus);
                Assert.IsFalse(ordinary.TryPublish(out var ordinaryStatus, out _),
                    "The existing generic token can still stage but cannot bypass elected Armory capacity.");
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, ordinaryStatus);
                Assert.IsTrue(archive.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(archive.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)4, reopened.Quantity);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(armory, out used));
                Assert.AreEqual(4, used);
                Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(granary, out int foreignAfter));
                Assert.AreEqual(foreignBefore, foreignAfter);
                var refreshed = new PrivateRestoreStock(4);
                Assert.IsTrue(archive.TryReplaceCurrent(reopened, refreshed, Array.Empty<NativeStorageArmoryClaim>(),
                    out reason), reason);
                Assert.IsTrue(archive.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(archive.TryReadCurrent(out var archiveWinner, out reason), reason);
                Assert.AreSame(refreshed, archiveWinner);
            }
        }
    }
}
