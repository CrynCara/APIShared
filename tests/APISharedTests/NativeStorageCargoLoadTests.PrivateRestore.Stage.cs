using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        [TestMethod]
        public void PrivateRestoreRequiresFreshReopenOfTheRetiredOriginal()
        {
            using (var stage = new PrivateRestoreStageFixture(physicalStock: true))
            {
                var fixture = stage.Binding;
                var originallyShared = stage.CaptureProtectedPair();
                stage.Reopen(originallyShared.Native, originallyShared.Consumer);
                Assert.IsNotNull(stage.ObservedFingerprint, "Matching provenance alone is available before retirement.");
                CollectionAssert.AreEqual(stage.Delivered.Entries["fingerprint"], stage.ObservedFingerprint);
                Assert.IsNull(stage.Restore, "The protected original still owns the target stock. " + stage.StageReason);
                Assert.IsFalse(string.IsNullOrEmpty(stage.StageReason));
                Assert.IsFalse(stage.EngineHeldDuringStage, "Prepared staging must be independent of engine ownership.");

                byte[] retiredNative;
                byte[] retiredConsumer;
                lock (fixture.Gate)
                {
                    RetirementProbes(fixture, RetirementBuilding);
                    Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
                    Assert.IsTrue(fixture.Retirement.TryCommit(plan, out var status, out reason), reason);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.IsTrue(fixture.CurrentState.TryValidateRetiredTarget(fixture.Good, out reason), reason);
                    Assert.IsFalse(fixture.Retirement.TryPreparePrivateRestore(stage.Participant, stage.Delivered,
                        stage.ObservedFingerprint, stage.Detached, out var premature, out _));
                    Assert.IsNull(premature, "A debit cannot certify the already delivered original.");
                    (retiredNative, retiredConsumer) = stage.CaptureProtectedPair();
                }

                Assert.IsNull(stage.Restore, "A protected save does not publish private authority before reopen.");
                stage.Reopen(retiredNative, retiredConsumer);
                Assert.IsNotNull(stage.Restore, stage.StageReason);
                Assert.IsFalse(stage.EngineHeldDuringStage);
                lock (fixture.Gate)
                    Assert.IsFalse(stage.Restore.TryReadCurrent(out _, out _), "A staged token is still inert.");
            }
        }

        [TestMethod]
        [DataRow("foreign-owner")]
        [DataRow("mixed-native-pair")]
        [DataRow("different-cohort")]
        [DataRow("late-native")]
        [DataRow("pending-target-cargo")]
        public void PrivateRestoreStagingRejectsMismatchedOrUnretiredOriginals(string scenario)
        {
            using (var stage = new PrivateRestoreStageFixture(cargo: scenario == "pending-target-cargo",
                foreignOwner: scenario == "foreign-owner"))
            {
                var pair = stage.CaptureProtectedPair();
                byte[] native = pair.Native;
                switch (scenario)
                {
                    case "mixed-native-pair":
                        lock (stage.Binding.Gate)
                        {
                            var state = RetirementState(stage.Binding);
                            var foreign = new CustomGoodId("another.owner", stage.Binding.Good.LocalId);
                            Assert.IsTrue(state.TryRegister(foreign, StoragePool.Granary, out string reason), reason);
                            RetirementStock(state, foreign, 11, 1);
                        }
                        var otherPair = stage.CaptureProtectedPair();
                        stage.Reopen(otherPair.Native, otherPair.Consumer);
                        Assert.IsNotNull(stage.Restore, "Unrelated saved stock cannot prevent certification of the retired target. " + stage.StageReason);
                        native = otherPair.Native;
                        break;
                    case "different-cohort":
                        var decoded = VersionedSaveRecordCodec.Decode(native, 3);
                        var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
                        foreach (var entry in decoded.Entries.Items)
                            entries.Add(entry.Key, (byte[])entry.Value.Clone());
                        var marker = entries[NativeStorageProductionSave.CriticalMarkerEntry];
                        // The last enrolled source is the consumer, with reader floor 2.
                        // Change that floor while preserving the CCH1 marker's framing.
                        Assert.AreEqual((byte)2, marker[marker.Length - 4]);
                        marker[marker.Length - 4] = 3;
                        native = VersionedSaveRecordCodec.Encode(3, 3, entries);
                        break;
                    case "late-native":
                        native = null;
                        stage.BeforeStage = () => stage.Binding.Loads["causal-storage"](pair.Native);
                        break;
                }

                stage.Reopen(native, pair.Consumer);
                Assert.IsNotNull(stage.Delivered, "The original consumer reached Prepared.");
                Assert.IsNull(stage.Restore, "The rejected original must yield no token. " + scenario);
                Assert.IsFalse(string.IsNullOrEmpty(stage.StageReason), scenario);
                if (scenario == "mixed-native-pair" || scenario == "pending-target-cargo")
                    Assert.IsNotNull(stage.ObservedFingerprint, "This original has valid provenance and a separate admission failure.");
            }
        }

        private sealed class PrivateRestoreStageFixture : IDisposable
        {
            private const string RecordId = "private-restore-stage";
            internal readonly RuntimeBinding Binding;
            internal readonly object Detached = new object();
            internal CriticalSaveParticipant Participant;
            internal NativeStoragePrivateRestore<object> Restore;
            internal VersionedSaveLoad Delivered;
            internal byte[] ObservedFingerprint;
            internal string StageReason;
            internal bool EngineHeldDuringStage;
            internal Action BeforeStage;
            private byte[] captureFingerprint;
            private string captureReason;

            internal PrivateRestoreStageFixture(bool physicalStock = false, bool cargo = false, bool foreignOwner = false)
            {
                Binding = new RuntimeBinding(false, cargo, protectedStorage: true, activate: false, retirementOnly: true,
                    checkpointAvailable: true, seedStock: (state, good) =>
                    {
                        if (physicalStock) RetirementStock(state, good, 10, 4);
                    },
                    configure: fixture =>
                    {
                        string owner = foreignOwner ? "wrong.owner" : fixture.Retirement.OwnerGuid;
                        var registration = new VersionedSaveDataRegistration(owner, RecordId, 2, 2,
                            new[] { "cohort", "fingerprint" },
                            writer =>
                            {
                                writer.Write("fingerprint", captureFingerprint);
                                return true;
                            }, _ => { })
                        {
                            Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true,
                            Prepared = load =>
                            {
                                if (load.Status != VersionedSaveLoadStatus.Restored) return;
                                Delivered = load;
                                EngineHeldDuringStage = Monitor.IsEntered(fixture.Gate);
                                BeforeStage?.Invoke();
                                Participant.TryReadPreparedNativeStorageFingerprint(load, out ObservedFingerprint, out _);
                                fixture.Retirement.TryPreparePrivateRestore(Participant, load, load.Entries["fingerprint"],
                                    Detached, out Restore, out StageReason);
                            }
                        };
                        Assert.IsTrue(fixture.Registry.TryRegister(registration, out var handle, out string reason), reason);
                        var options = new CriticalSaveOptions("cohort", 2,
                            (VersionedSaveContext context, ref object state) =>
                                fixture.Runtime.TryReadFrozenNativeStorageFingerprint(Participant, out captureFingerprint, out captureReason),
                            (_, __) => { }) { RequiresNativeStorage = true };
                        Assert.IsTrue(fixture.Registry.TryEnrollCriticalParticipant(owner, handle, options, out Participant, out reason), reason);
                    });
            }

            internal (byte[] Native, byte[] Consumer) CaptureProtectedPair()
            {
                lock (Binding.Gate)
                {
                    var context = new VersionedSaveContext(true, false, "causal.sav");
                    using (var frame = Binding.Registry.BeginCriticalWriterFrame(context))
                    using (var preparation = Binding.Registry.BeginParticipantPreparation(context))
                    {
                        Binding.Runtime.FreezeProductionSave(true);
                        try
                        {
                            Assert.IsTrue(preparation.Prepare(), captureReason);
                            frame.CompleteOwnedPreparation(); frame.PrepareOwnedCapture(context); frame.Capture(context);
                            byte[] native = Binding.SaveCurrent();
                            byte[] consumer = Binding.Saves[RecordId](context);
                            Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                            Assert.IsNotNull(native);
                            Assert.IsNotNull(consumer);
                            return (native, consumer);
                        }
                        finally { Binding.Runtime.EndProductionSave(); }
                    }
                }
            }

            internal void Reopen(byte[] native, byte[] consumer)
            {
                Restore = null; Delivered = null; ObservedFingerprint = null; StageReason = null;
                Binding.BeforePrepare = () => Binding.Loads[RecordId](consumer);
                Binding.Begin(APIShared.MissionStartKind.LoadedSave);
                Binding.Read(native, Binding.Session);
                Binding.Ready();
            }

            public void Dispose() => Binding.Dispose();
        }
    }
}
