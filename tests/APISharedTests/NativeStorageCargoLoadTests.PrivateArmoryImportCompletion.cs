using System;
using System.Threading;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        // The real Unity dispatcher owns queueing and exception isolation. This
        // fixture controls when a posted drain runs, as Unity would on its loop.
        private sealed class DeferredArmoryDispatch : SynchronizationContext
        {
            private SendOrPostCallback pending;
            private object state;
            internal bool Refuse;
            internal int Posts;

            public override void Post(SendOrPostCallback callback, object value)
            {
                Posts++;
                if (Refuse) throw new InvalidOperationException("Controlled dispatch refusal.");
                Assert.IsNull(pending);
                pending = callback; state = value;
            }

            internal void RunPosted()
            {
                var callback = pending;
                pending = null;
                callback?.Invoke(state);
                state = null;
            }
        }

        [TestMethod]
        [DataRow("deliver")]
        [DataRow("revoke")]
        [DataRow("dispose")]
        [DataRow("dispose-before-final")]
        [DataRow("dispatch-refused")]
        public void LoadedMapArmoryCompletionFollowsExactForeignImportAndCallerAssignment(string outcome)
        {
            PrivateRestoreMember elected = null;
            ImportActor first = null, second = null;
            NativeStorageArmoryCapacity capacity = null;
            var armory = new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, 40, 50);
            using (var binding = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: new ArmoryStartupEffects(),
                configure: fixture =>
                {
                    elected = new PrivateRestoreMember(fixture, "queued-armory-owner", 0);
                    var good = ForeignArmoryImportGood(fixture);
                    first = new ImportActor(fixture, good: good, identifier: "queued-import-first",
                        allocations: new[] { new NativeStorageImportAllocation(good, armory.Slot, armory.GlobalId, 1, 3) });
                    var other = ForeignArmoryImportGood(fixture, "foreign.import.second");
                    second = new ImportActor(fixture, good: other, identifier: "queued-import-second",
                        allocations: new[] { new NativeStorageImportAllocation(other, armory.Slot, armory.GlobalId, 1, 2) });
                    Assert.IsTrue(new NativeStorageClient(fixture.Good.OwnerGuid).TryRegisterPrivateArmoryCapacity(
                        fixture.Retirement, elected.Participant, out capacity, out string reason), reason);
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            {
                var dispatch = new DeferredArmoryDispatch { Refuse = outcome == "dispatch-refused" };
                using (new CreatedArmoryUnityScope(binding.Registry, dispatch))
                {
                    var granary = RetirementBuilding(11);
                    RetirementProbes(binding, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                    NativeStorageArmoryWorld<PrivateRestoreStock> current = null;
                    VersionedSaveLoad originalLoaded = null;
                    IDisposable observation = null;
                    bool actorAssigned = false, observedAssignment = false, engineHeld = false, sameToken = false;
                    int notifications = 0;
                    GoodsTransactionStatus selectionStatus = GoodsTransactionStatus.InvalidRequest;
                    string selectionReason = null;
                    Action<NativeStorageArmoryWorld<PrivateRestoreStock>> completed = delivered =>
                    {
                        notifications++;
                        observedAssignment = actorAssigned;
                        engineHeld = Monitor.IsEntered(binding.Gate);
                        sameToken = ReferenceEquals(current, delivered);
                        delivered.TryBindAndPublishLoadedMap(out selectionStatus, out selectionReason);
                    };
                    elected.PreparedObserver = load => Assert.IsTrue(capacity.TryPrepareLoadedMap(load,
                        new PrivateRestoreStock(0), out current, out string reason), reason);
                    elected.LoadedObserver = load =>
                    {
                        originalLoaded = load;
                        var cloned = new VersionedSaveLoad(load.Status, load.Source, load.FilePath, load.RecordVersion,
                            load.MinimumReaderVersion, load.Entries, load.KeptEntryCount, load.Detail, null, load.MissionSessionId);
                        Assert.IsFalse(current.TryObserveLoadedMapImportCompletion(cloned, completed, out _, out _));
                        Assert.IsTrue(current.TryObserveLoadedMapImportCompletion(load, completed, out observation, out string reason), reason);
                        Assert.IsNotNull(observation);
                        Assert.IsFalse(current.TryObserveLoadedMapImportCompletion(load, completed, out _, out _));
                    };
                    binding.Begin(MissionStartKind.NewGame);
                    binding.Read(MapWithForeignStock(1), binding.Session, VersionedSaveLoadSource.MapToPlay);
                    Assert.IsNotNull(observation);
                    Assert.IsFalse(current.TryObserveLoadedMapImportCompletion(originalLoaded, completed, out _, out _));
                    binding.Ready();

                    Assert.IsTrue(first.Prepared, first.Reason);
                    Assert.IsTrue(second.Prepared, second.Reason);
                    Assert.IsTrue(binding.Runtime.HasPendingImports);
                    Assert.IsFalse(binding.Runtime.TryCommitImport("wrong.owner", first.Plan, out _, out _));
                    Assert.AreEqual(0, dispatch.Posts);

                    // No Ready observer orders the two owners. The first real importer
                    // obtains capacity through the exact request from the Loaded callback.
                    Assert.IsTrue(binding.Runtime.TryCommitImport(first.Good.OwnerGuid, first.Plan, out var status, out string why), why);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.IsTrue(binding.Runtime.HasPendingImports);
                    Assert.IsFalse(current.TryReadCurrent(out _, out _));
                    Assert.IsTrue(binding.Runtime.TryCommitImport(first.Good.OwnerGuid, first.Plan, out status, out why), why);
                    Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                    Assert.AreEqual(0, dispatch.Posts);
                    if (outcome == "dispose-before-final") observation.Dispose();

                    Assert.IsTrue(binding.Runtime.TryCommitImport(second.Good.OwnerGuid, second.Plan, out status, out why), why);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.IsFalse(binding.Runtime.HasPendingImports);
                    Assert.AreEqual(0, notifications);
                    actorAssigned = true;
                    Assert.IsFalse(current.TryReadCurrent(out _, out _));
                    Assert.AreEqual(outcome == "dispose-before-final" ? 0 : 1, dispatch.Posts);
                    Assert.IsTrue(binding.Runtime.TryCommitImport(second.Good.OwnerGuid, second.Plan, out status, out why), why);
                    Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                    Assert.AreEqual(outcome == "dispose-before-final" ? 0 : 1, dispatch.Posts);
                    if (outcome == "dispose") observation.Dispose();
                    if (outcome == "revoke") binding.Registry.Unload();
                    dispatch.RunPosted();
                    dispatch.RunPosted();

                    if (outcome == "deliver")
                    {
                        Assert.AreEqual(1, notifications);
                        Assert.IsTrue(observedAssignment && engineHeld && sameToken);
                        Assert.AreEqual(GoodsTransactionStatus.Applied, selectionStatus, selectionReason);
                        Assert.IsTrue(current.TryReadCurrent(out var selected, out why), why);
                        Assert.AreEqual((byte)0, selected.Quantity);
                        Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(armory, out int imported));
                        Assert.AreEqual(5, imported);
                        Assert.IsTrue(binding.Runtime.TryGetNativeOccupied(granary, out int retained));
                        Assert.AreEqual(9, retained);
                    }
                    else
                    {
                        Assert.AreEqual(0, notifications);
                        Assert.IsFalse(current.TryReadCurrent(out _, out _));
                    }
                }
            }
        }
    }
}
