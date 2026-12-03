using System;
using System.Collections.Generic;
using System.Reflection;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        private static NativeStorageState RetirementState(RuntimeBinding fixture) => fixture.CurrentState ??
            (NativeStorageState)typeof(NativeStorageRuntime).GetField("staged", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(fixture.Runtime);
        private static NativeStorageProbe RetirementBuilding(int slot) => RetirementBuilding(slot, StoragePool.Granary);

        private static NativeStorageProbe RetirementBuilding(int slot, StoragePool pool) =>
            new NativeStorageProbe(true, slot, (uint)(100 + slot), 1, pool, 0, NativeStorageState.PoolCapacity(pool));
        private static void RetirementStock(NativeStorageState state, CustomGoodId good, int slot, int quantity,
            StoragePool pool = StoragePool.Granary)
        {
            Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(good, state.GetLastSequence(good.OwnerGuid) + 1,
                RetirementBuilding(slot, pool), quantity, 0, out var change, out string reason), reason);
            using (change) change.Publish();
        }
        private static void RetirementProbes(RuntimeBinding fixture, Func<int, NativeStorageProbe> read) =>
            typeof(NativeStorageRuntime).GetField("readProbe", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(fixture.Runtime, read);

        [TestMethod]
        public void RetirementRegistrationStaysClosedAfterTheFirstWorldUnloads()
        {
            const string owner = "another.owner";
            using (var fixture = new RuntimeBinding(false, false, activate: false, retirementOnly: true,
                configure: startup => WithReadyStorageRegistration(startup, () =>
                {
                    Assert.IsTrue(startup.Runtime.TryRegisterRetirement(owner, "startup", out var declared, out string reason), reason);
                    Assert.IsNotNull(declared);
                })))
            {
                fixture.Unload();
                Assert.IsNull(MissionLifecycleService.ActiveContext);
                Assert.IsNull(MissionLifecycleService.NativeWorld);
                WithReadyStorageRegistration(fixture, () =>
                {
                    Assert.IsFalse(fixture.Runtime.TryRegisterRetirement(owner, "late", out var declared, out _));
                    Assert.IsNull(declared);
                });
            }
        }

        [TestMethod]
        public void RetirementPublishesOnlyTheExactGoodAndSavesThePairWithoutCapacityDemand()
        {
            int demandWrites = 0;
            using (var fixture = new RuntimeBinding(false, false, activate: false, demandSink: _ => demandWrites++, retirementOnly: true,
                seedStock: (source, good) => RetirementStock(source, good, 10, 4)))
            lock (fixture.Gate)
            {
                var before = RetirementState(fixture);
                var foreign = new CustomGoodId("another.owner", fixture.Good.LocalId);
                Assert.IsTrue(before.TryRegister(foreign, StoragePool.Granary, out string reason), reason);
                RetirementStock(before, foreign, 11, 7);
                RetirementProbes(fixture, RetirementBuilding);
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady, "Persistence-only does not publish capacity readiness.");
                Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out reason), reason);
                Assert.AreSame(before, RetirementState(fixture)); Assert.AreEqual(2, before.RowCount);
                Assert.AreEqual(1, plan.Allocations.Count); Assert.AreEqual(4, plan.Allocations[0].Quantity);
                Assert.ThrowsExactly<NotSupportedException>(() => ((IList<NativeStorageRetiredAllocation>)plan.Allocations).Clear());
                Assert.IsTrue(fixture.Retirement.TryCommit(plan, out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.AreNotSame(before, fixture.CurrentState); Assert.AreEqual(1, fixture.CurrentState.RowCount);
                Assert.IsTrue(fixture.CurrentState.TryGetBalance(foreign, 1, out var balance)); Assert.AreEqual(7, balance.Quantity);
                Assert.IsTrue(fixture.Retirement.TryCommit(plan, out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                var written = fixture.SaveCurrent(); Assert.IsNotNull(written);
                var saved = VersionedSaveRecordCodec.Decode(written, 2);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, saved.Status);
                Assert.IsTrue(saved.Entries.TryGet("ledger", out byte[] savedLedger));
                Assert.IsTrue(saved.Entries.TryGet("stores", out byte[] savedStores));
                Assert.IsTrue(NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(),
                    savedLedger, savedStores, out var restored, out reason), reason);
                Assert.AreEqual(1, restored.RowCount); Assert.IsTrue(restored.TryGetBalance(foreign, 1, out balance)); Assert.AreEqual(7, balance.Quantity);
                RetirementStock(fixture.CurrentState, foreign, 11, 1);
                Assert.IsFalse(fixture.Retirement.TryCommit(plan, out _, out _), "A changed publication is not an immediate retry.");
                Assert.AreEqual(0, demandWrites, "Retirement-only paths must not call the capacity-demand leaf.");
                Assert.IsFalse(NativeStorageNativeRuntime.IsInstalled);
            }
        }

        [TestMethod]
        public void RetirementRejectsChangedBuildingsAndSameObjectPublicationsBeforePublishing()
        {
            using (var fixture = new RuntimeBinding(false, false, activate: false, demandSink: _ => { }, retirementOnly: true,
                seedStock: (source, good) => RetirementStock(source, good, 10, 4)))
            lock (fixture.Gate)
            {
                var before = RetirementState(fixture);
                var foreign = new CustomGoodId("another.owner", "reentry");
                Assert.IsTrue(before.TryRegister(foreign, StoragePool.Granary, out string arrangeReason), arrangeReason);
                RetirementStock(before, foreign, 11, 2);
                RetirementProbes(fixture, RetirementBuilding);
                Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
                RetirementProbes(fixture, _ => default);
                Assert.IsFalse(fixture.Retirement.TryCommit(plan, out _, out _)); Assert.AreSame(before, RetirementState(fixture));
                RetirementProbes(fixture, slot =>
                {
                    RetirementStock(before, foreign, 11, 1);
                    return RetirementBuilding(slot);
                });
                Assert.IsFalse(fixture.Retirement.TryCommit(plan, out _, out _), "Probe reentry changing the same state's publication must refuse.");
                Assert.AreSame(before, RetirementState(fixture)); Assert.IsTrue(before.TryGetBalance(foreign, 1, out var balance)); Assert.AreEqual(3, balance.Quantity);
                RetirementProbes(fixture, RetirementBuilding);
                Assert.IsTrue(fixture.Retirement.TryPrepare(out plan, out reason), reason);
                fixture.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "replacement.sav", fixture.Session);
                Assert.IsFalse(fixture.Retirement.TryCommit(plan, out _, out _)); Assert.AreSame(before, RetirementState(fixture));
            }
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void RetirementCheckpointUsesTheExistingCaptureProtocolAndBlocksMutation(bool protectedStorage, bool cargo)
        {
            // The availability leaf is controlled. Actual registry/factory/freeze/capture code
            // executes; no native save transport, file commit, actor or installed hook is exercised.
            using (var fixture = new RuntimeBinding(false, cargo, protectedStorage: protectedStorage, activate: false,
                demandSink: _ => { }, retirementOnly: true, checkpointAvailable: true))
            lock (fixture.Gate)
            {
                var context = new VersionedSaveContext(true, false, "causal.sav");
                VersionedSaveFactoryFrame frame = protectedStorage ? fixture.Registry.BeginCriticalWriterFrame(context) : null;
                try
                {
                    fixture.Runtime.FreezeProductionSave(protectedStorage);
                    Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _), "An owned frozen checkpoint must refuse retirement.");
                    if (frame != null)
                    {
                        frame.CompleteOwnedPreparation(); frame.PrepareOwnedCapture(context); frame.Capture(context);
                        Assert.IsNull(frame.Failure);
                    }
                    byte[] bytes = fixture.SaveCurrent(); Assert.IsNotNull(bytes);
                    var saved = VersionedSaveRecordCodec.Decode(bytes, 3);
                    Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, saved.Status);
                    Assert.AreEqual(protectedStorage ? 3 : cargo ? 2 : 1, saved.MinimumReaderVersion);
                    Assert.AreEqual(protectedStorage, saved.Entries.Contains(NativeStorageProductionSave.CriticalMarkerEntry));
                    if (frame != null) Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                }
                finally { frame?.Dispose(); fixture.Runtime.EndProductionSave(); }
                Assert.AreEqual(cargo, fixture.Runtime.HasExternalCargoSaveDemand);
                bool canRetire = fixture.Retirement.TryPrepare(out _, out string after);
                Assert.AreEqual(!cargo, canRetire, "A valid saved cargo checkpoint must not authorize retiring undelivered target cargo: " + after);
            }
        }

        [TestMethod]
        public void ProtectedRetirementSavesANewEditorWorldAndRetainsItsOrigin()
        {
            using (var fixture = new RuntimeBinding(true, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));
                byte[] first = SaveRetirementEditorCheckpoint(fixture);
                NativeStorageState selected = fixture.CurrentState;
                Assert.AreSame(MissionLifecycleService.NativeWorld, fixture.BoundWorld);
                CollectionAssert.AreEqual(first, SaveRetirementEditorCheckpoint(fixture));
                Assert.AreSame(selected, fixture.CurrentState);
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _), "Created authority only saves.");

                // The metadata changes without a replacement native world. A save must
                // refuse the revoked token and never mint another for the same session.
                fixture.Registry.Unload();
                Assert.ThrowsExactly<InvalidOperationException>(() => SaveRetirementEditorCheckpoint(fixture));
                Assert.AreSame(selected, fixture.CurrentState);
            }
        }

        [TestMethod]
        public void ProtectedRetirementEditorSaveRecoversOnlyForAnExplicitNewEditorWorld()
        {
            using (var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true))
            lock (fixture.Gate)
            {
                fixture.Begin(APIShared.MissionStartKind.LoadedSave);
                fixture.Read(new byte[] { 1, 2, 3 }, fixture.Session); fixture.Ready();
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord);
                object blockedWorld = MissionLifecycleService.NativeWorld;

                fixture.Registry.Unload();
                fixture.Begin(APIShared.MissionStartKind.EditorLoaded); fixture.Ready();
                Assert.ThrowsExactly<InvalidOperationException>(() => SaveRetirementEditorCheckpoint(fixture));
                Assert.IsNull(fixture.BoundWorld, "A missing loaded-map callback proves no absence.");

                fixture.Begin(APIShared.MissionStartKind.EditorCreated); fixture.Ready();
                Assert.AreNotSame(blockedWorld, MissionLifecycleService.NativeWorld);
                Assert.IsNotNull(SaveRetirementEditorCheckpoint(fixture));
                Assert.IsFalse(fixture.Handle.KeepsLoadedRecord);
                Assert.AreEqual(0, fixture.CurrentState.RowCount);
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));
            }
        }

        private static byte[] SaveRetirementEditorCheckpoint(RuntimeBinding fixture)
        {
            var context = new VersionedSaveContext(false, true, "editor.map");
            using (var frame = fixture.Registry.BeginCriticalWriterFrame(context))
            {
                try
                {
                    fixture.Runtime.FreezeProductionSave(protectedCapture: true);
                    frame.CompleteOwnedPreparation(); frame.PrepareOwnedCapture(context); frame.Capture(context);
                    Assert.IsNull(frame.Failure);
                    byte[] bytes = fixture.Save(context);
                    var saved = VersionedSaveRecordCodec.Decode(bytes, 3);
                    Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, saved.Status);
                    Assert.AreEqual(3, saved.MinimumReaderVersion);
                    Assert.IsTrue(saved.Entries.Contains(NativeStorageProductionSave.CriticalMarkerEntry));
                    Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                    return bytes;
                }
                finally { fixture.Runtime.EndProductionSave(); }
            }
        }

        [TestMethod]
        public void OrdinaryRetirementCargoSavesBeforeAnIndependentCriticalFrameAtItsOwnReaderFloor()
        {
            const string recordId = "independent-state", marker = "independent-cohort";
            using (var fixture = new RuntimeBinding(false, true, activate: false, retirementOnly: true,
                checkpointAvailable: true, configure: binding =>
                {
                    var definition = new VersionedSaveDataRegistration("another.owner", recordId, 2, 1,
                        new[] { "payload", marker }, writer =>
                        { writer.Write("payload", new byte[] { 17 }); return true; }, _ => { })
                    {
                        Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true, Prepared = _ => { }
                    };
                    Assert.IsTrue(binding.Registry.TryRegister(definition, out var handle, out string reason), reason);
                    var options = new CriticalSaveOptions(marker, 2,
                        (VersionedSaveContext _, ref object ownerState) => true, (_, __) => { })
                        { RequiresNativeStorage = false };
                    Assert.IsTrue(binding.Registry.TryEnrollCriticalParticipant("another.owner", handle,
                        options, out _, out reason), reason);
                }))
            lock (fixture.Gate)
            {
                var context = new VersionedSaveContext(true, false, "causal.sav");
                using (fixture.Registry.BeginCriticalWriterFrame(context))
                    Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Runtime.FreezeProductionSave(false));

                var requirements = new WorkerProductionSaveRequirements(false, false, false, true, true, false);
                Assert.IsTrue(fixture.Runtime.TryFreezeOrdinaryRetirementBeforeCriticalFrame(requirements));
                try
                {
                    using (var frame = fixture.Registry.BeginCriticalWriterFrame(context))
                    using (var participants = fixture.Registry.BeginParticipantPreparation(context))
                    {
                        Assert.IsTrue(participants.Prepare());
                        participants.RequireCurrent();
                        frame.CompleteOwnedPreparation(); frame.PrepareOwnedCapture(context); frame.Capture(context);
                        Assert.IsNull(frame.Failure);
                        var independent = VersionedSaveRecordCodec.Decode(fixture.Saves[recordId](context), 2);
                        Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, independent.Status);
                        Assert.IsTrue(independent.Entries.Contains(marker));
                        var ordinary = VersionedSaveRecordCodec.Decode(fixture.Save(context), 2);
                        Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, ordinary.Status);
                        Assert.AreEqual(2, ordinary.RecordVersion);
                        Assert.AreEqual(2, ordinary.MinimumReaderVersion);
                        Assert.IsFalse(ordinary.Entries.Contains(NativeStorageProductionSave.CriticalMarkerEntry));
                        Assert.IsTrue(ordinary.Entries.TryGet("ledger", out byte[] ledger));
                        Assert.IsTrue(ordinary.Entries.TryGet("stores", out byte[] stores));
                        Assert.IsTrue(NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(),
                            ledger, stores, out var restored, out string reason), reason);
                        Assert.IsTrue(restored.HasCargoHistory);
                        Assert.IsTrue(frame.TryGetWrittenCapture(out _, out reason), reason);
                    }
                }
                finally { fixture.Runtime.EndProductionSave(); }
            }
        }

        [TestMethod]
        public void FailedActiveCapacityStartupKeepsAcceptedRetirementPersistence()
        {
            using (var fixture = new RuntimeBinding(false, false, activate: false, retirementOnly: true))
            lock (fixture.Gate)
            {
                var initialize = typeof(NativeStorageRuntime).GetMethod("EnsureInitialized", BindingFlags.Instance | BindingFlags.NonPublic);
                // Use the actual promotion method with the fixture's unavailable wallet.
                var arguments = new object[] { null };
                Assert.IsFalse((bool)initialize.Invoke(fixture.Runtime, arguments));
                Assert.IsFalse(string.IsNullOrWhiteSpace((string)arguments[0]));
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);

                fixture.Begin(APIShared.MissionStartKind.LoadedSave);
                var incoming = State(false, out var good); RetirementStock(incoming, good, 10, 4);
                fixture.Read(VersionedSaveRecordCodec.Encode(1, 1, Entries(incoming)), fixture.Session);
                fixture.Ready();
                Assert.IsFalse(fixture.Handle.KeepsLoadedRecord);
                Assert.IsFalse(fixture.Runtime.HasUnreadyArchiveSaveDemand);
                RetirementProbes(fixture, RetirementBuilding);
                Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
                Assert.AreEqual(4, plan.Allocations[0].Quantity);
                Assert.IsNotNull(fixture.SaveCurrent());
                Assert.IsFalse(NativeStorageNativeRuntime.IsInstalled);
            }
        }

        [TestMethod]
        [DataRow("a.consumer", false, false)]
        [DataRow("z.consumer", true, false)]
        [DataRow("a.consumer", false, true)]
        public void ProtectedCompanionFingerprintMatchesTheActualCaptureAndOriginalLoad(
            string owner, bool nativePreparedFirst, bool editorCreated)
        {
            CriticalSaveParticipant participant = null;
            VersionedSaveLoad delivered = null;
            byte[] duringPrepare = null, duringLoad = null, secondRead = null;
            Action deliverLateCompanion = null;
            int readCallbacks = 0;
            string readReason = null;
            const string id = "fingerprint-consumer";
            using (var fixture = new RuntimeBinding(editorCreated, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, configure: f =>
                {
                    var registration = new VersionedSaveDataRegistration(owner, id, 2, 2, new[] { "cohort" },
                        writer => true, load => { })
                    {
                        Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true,
                        Prepared = load =>
                        {
                            if (load.Status != VersionedSaveLoadStatus.Restored) return;
                            readCallbacks++;
                            delivered = load;
                            deliverLateCompanion?.Invoke();
                            if (!participant.TryReadPreparedNativeStorageFingerprint(load, out duringLoad, out readReason)) return;
                            // The caller owns both returned digest bytes and its Prepared entries.
                            load.Entries["cohort"][0] ^= 1;
                            participant.TryReadPreparedNativeStorageFingerprint(load, out secondRead, out readReason);
                        }
                    };
                    Assert.IsTrue(f.Registry.TryRegister(registration, out var handle, out string why), why);
                    var options = new CriticalSaveOptions("cohort", 2,
                        (VersionedSaveContext ignored, ref object state) =>
                            f.Runtime.TryReadFrozenNativeStorageFingerprint(participant, out duringPrepare, out readReason),
                        (ignored, state) => { }) { RequiresNativeStorage = true };
                    Assert.IsTrue(f.Registry.TryEnrollCriticalParticipant(owner, handle, options, out participant, out why), why);
                }))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Runtime.TryReadFrozenNativeStorageFingerprint(participant, out var unavailable, out _));
                Assert.IsNull(unavailable);
                if (editorCreated)
                {
                    Assert.IsTrue(fixture.Registry.TryAuthorizeCriticalCreatedWorld(participant.PreparedSource,
                        MissionLifecycleService.NativeWorld, fixture.Session, out string createdReason), createdReason);
                }
                var context = new VersionedSaveContext(!editorCreated, editorCreated, editorCreated ? "editor.map" : "causal.sav");
                byte[] native, consumer;
                using (var frame = fixture.Registry.BeginCriticalWriterFrame(context))
                using (var preparation = fixture.Registry.BeginParticipantPreparation(context))
                {
                    fixture.Runtime.FreezeProductionSave(true);
                    try
                    {
                        Assert.IsTrue(preparation.Prepare(), readReason);
                        Assert.IsNotNull(duringPrepare);
                        frame.CompleteOwnedPreparation(); frame.PrepareOwnedCapture(context); frame.Capture(context);
                        native = fixture.Save(context);
                        consumer = fixture.Saves[id](context);
                        Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string why), why);
                        var decoded = VersionedSaveRecordCodec.Decode(native, 3);
                        Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, decoded.Status);
                        Assert.AreEqual(3, decoded.RecordVersion);
                        Assert.AreEqual(3, decoded.MinimumReaderVersion);
                        Assert.IsTrue(decoded.Entries.TryGet("ledger", out byte[] ledger));
                        Assert.IsTrue(decoded.Entries.TryGet("stores", out byte[] stores));
                        CollectionAssert.AreEqual(NativeStorageCheckpointFingerprint.Compute(ledger, stores), duringPrepare);
                        duringPrepare[0] ^= 1;
                        Assert.IsTrue(fixture.Runtime.TryReadFrozenNativeStorageFingerprint(participant, out duringPrepare, out why), why);
                    }
                    finally { fixture.Runtime.EndProductionSave(); }
                }
                Assert.IsFalse(fixture.Runtime.TryReadFrozenNativeStorageFingerprint(participant, out unavailable, out _));
                Assert.IsNull(unavailable);

                fixture.BeforePrepare = () => fixture.Loads[id](consumer);
                fixture.Begin(APIShared.MissionStartKind.LoadedSave); fixture.Read(native, fixture.Session); fixture.Ready();
                Assert.AreEqual(1, readCallbacks);
                Assert.IsNotNull(duringLoad, readReason);
                CollectionAssert.AreEqual(duringPrepare, duringLoad);
                CollectionAssert.AreEqual(duringPrepare, secondRead);
                Assert.IsFalse(participant.TryReadPreparedNativeStorageFingerprint(delivered, out unavailable, out _));
                Assert.IsNull(unavailable);

                var foreignCohort = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var row in VersionedSaveRecordCodec.Decode(native, 3).Entries.Items)
                    foreignCohort.Add(row.Key, (byte[])row.Value.Clone());
                foreignCohort[NativeStorageProductionSave.CriticalMarkerEntry][0] ^= 1;
                fixture.Begin(APIShared.MissionStartKind.LoadedSave);
                fixture.Read(VersionedSaveRecordCodec.Encode(3, 3, foreignCohort), fixture.Session);
                fixture.Ready();
                Assert.AreEqual(2, readCallbacks);
                Assert.IsNull(duringLoad);

                // A matching consumer envelope with a missing companion gives no provenance.
                fixture.Begin(APIShared.MissionStartKind.LoadedSave); fixture.Read(null, fixture.Session); fixture.Ready();
                Assert.AreEqual(3, readCallbacks);
                Assert.IsNull(duringLoad);

                if (nativePreparedFirst)
                {
                    // NativeStorage has already selected NoRecord. This callback can
                    // deliver a transport record, but it cannot replace that selection.
                    deliverLateCompanion = () => fixture.Loads["causal-storage"](native);
                    fixture.Begin(APIShared.MissionStartKind.LoadedSave); fixture.Read(null, fixture.Session); fixture.Ready();
                    Assert.AreEqual(4, readCallbacks);
                    Assert.IsNull(duringLoad, "A late buffer must not replace the native Prepared outcome.");
                }
            }
        }

        [TestMethod]
        public void RetirementAbsentTargetIsInertAndUnknownWorldOrCargoCannotBorrowAuthority()
        {
            using (var fixture = new RuntimeBinding(false, false, activate: false, demandSink: _ => { }, retirementOnly: true))
            lock (fixture.Gate)
            {
                fixture.Begin(APIShared.MissionStartKind.LoadedSave); fixture.Read(null, fixture.Session); fixture.Ready();
                var before = RetirementState(fixture); before.Capture(out byte[] ledger, out byte[] stores);
                Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
                Assert.AreEqual(0, plan.Allocations.Count); Assert.AreEqual(0, before.GetRegistrations(false).Length);
                Assert.IsTrue(fixture.Retirement.TryCommit(plan, out _, out reason), reason);
                fixture.CurrentState.Capture(out byte[] afterLedger, out byte[] afterStores);
                CollectionAssert.AreEqual(ledger, afterLedger); CollectionAssert.AreEqual(stores, afterStores);
                var foreign = new CustomGoodId("another.owner", "pending");
                Assert.IsTrue(fixture.CurrentState.TryRegister(foreign, StoragePool.Granary, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, fixture.CurrentState.PrepareExchange(foreign, 1,
                    RetirementBuilding(11), 1, 0, out var pending, out reason), reason);
                using (pending) Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _),
                    "An absent-target no-op cannot bypass another prepared state publication.");
                fixture.RefreshMode(true); Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));
                fixture.RefreshMode(false);
                fixture.Begin(APIShared.MissionStartKind.LoadedSave); fixture.Read(new byte[] { 1, 2, 3 }, fixture.Session); fixture.Ready();
                Assert.IsTrue(fixture.Handle.KeepsLoadedRecord); Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));
            }
            using (var fixture = new RuntimeBinding(false, true, activate: false, demandSink: _ => { }, retirementOnly: true))
            lock (fixture.Gate)
            {
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));
                Assert.IsTrue(fixture.Runtime.HasExternalCargoSaveDemand);
            }
        }
    }
}
