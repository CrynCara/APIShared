using System;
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
        private static readonly CustomGoodId PrivateRestoreForeignGood = new CustomGoodId("foreign.owner", "retained");
        private static readonly VersionedSaveContext PrivateRestoreCaptureContext =
            new VersionedSaveContext(true, false, "causal.sav");

        private sealed class PrivateRestoreStock
        {
            internal byte Quantity;
            internal PrivateRestoreStock(byte quantity) { Quantity = quantity; }
        }

        private sealed class PrivateRestoreMember
        {
            private readonly RuntimeBinding fixture;
            private readonly CriticalSaveParticipant participant;
            private readonly byte initialQuantity;
            private byte[] capturedFingerprint;
            private byte capturedQuantity;

            internal readonly string Identifier;
            internal bool CaptureSelectedState;
            internal NativeStoragePrivateRestore<PrivateRestoreStock> Token;
            internal PrivateRestoreStock Detached;
            internal string StageFailure, CaptureFailure;
            internal bool PublishedInPrepared, PublishedInLoaded;

            internal PrivateRestoreMember(RuntimeBinding fixture, string identifier, byte quantity)
            {
                this.fixture = fixture;
                Identifier = identifier;
                initialQuantity = quantity;
                var registration = new VersionedSaveDataRegistration(fixture.Good.OwnerGuid, identifier, 2, 2,
                    new[] { "quantity", "companion", "cohort" }, Capture, Loaded)
                {
                    Scope = VersionedSaveScope.SaveGamesAndMaps, SimulationRelevant = true, Prepared = Prepared
                };
                Assert.IsTrue(fixture.Registry.TryRegister(registration, out var handle, out string reason), reason);
                var options = new CriticalSaveOptions("cohort", 2, PrepareCapture, (_, __) => { })
                    { RequiresNativeStorage = true };
                Assert.IsTrue(fixture.Registry.TryEnrollCriticalParticipant(registration.OwnerGuid, handle, options,
                    out participant, out reason), reason);
            }

            private void Prepared(VersionedSaveLoad load)
            {
                Token = null;
                PublishedInPrepared = PublishedInLoaded = false;
                if (load.Status != VersionedSaveLoadStatus.Restored) return;

                Detached = new PrivateRestoreStock(load.Entries["quantity"][0]);
                if (fixture.Retirement.TryPreparePrivateRestore(participant, load, load.Entries["companion"],
                    Detached, out Token, out StageFailure))
                    PublishedInPrepared = Token.TryPublish(out _, out _);
            }

            private void Loaded(VersionedSaveLoad load)
            {
                if (load.Status == VersionedSaveLoadStatus.Restored && Token != null)
                    PublishedInLoaded = Token.TryPublish(out _, out _);
            }

            private bool PrepareCapture(VersionedSaveContext context, ref object state)
            {
                if (!fixture.Runtime.TryReadFrozenNativeStorageFingerprint(participant,
                    out capturedFingerprint, out CaptureFailure)) return false;

                capturedQuantity = initialQuantity;
                if (!CaptureSelectedState) return true;

                if (Token == null)
                {
                    CaptureFailure = "No staged private stock token for the protected capture.";
                    return false;
                }

                if (!Token.TryReadCurrent(out var current, out CaptureFailure)) return false;
                capturedQuantity = current.Quantity;
                return true;
            }

            private bool Capture(VersionedSaveWriter writer)
            {
                writer.Write("quantity", new[] { capturedQuantity });
                writer.Write("companion", capturedFingerprint);
                return true;
            }
        }

        // The existing runtime fixture installs no world-safety or native hooks. This scope
        // assigns only its world-safety monitor leaf and restores the former leaf.
        private sealed class PrivateRestoreEngineScope : IDisposable
        {
            private readonly FieldInfo engine = ManufacturingOwnerScope.SafetyField("engineGate");
            private readonly object previous;

            internal PrivateRestoreEngineScope(object gate)
            {
                previous = engine.GetValue(null);
                engine.SetValue(null, gate);
            }

            public void Dispose() => engine.SetValue(null, previous);
        }

        private static RuntimeBinding BindPrivateRestoreMembers(out PrivateRestoreMember first, out PrivateRestoreMember alternate)
        {
            PrivateRestoreMember primary = null, competing = null;
            var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, seedStock: (state, good) =>
                {
                    RetirementStock(state, good, 10, 4);
                    Assert.IsTrue(state.TryRegister(PrivateRestoreForeignGood, StoragePool.Granary, out string reason), reason);
                    RetirementStock(state, PrivateRestoreForeignGood, 11, 9);
                },
                configure: binding =>
                {
                    primary = new PrivateRestoreMember(binding, "private-first", 4);
                    competing = new PrivateRestoreMember(binding, "private-second", 12);
                });
            first = primary;
            alternate = competing;
            return fixture;
        }

        private static (byte[] Native, byte[] Primary, byte[] Alternate) CapturePrivateRestoreArchive(RuntimeBinding fixture,
            PrivateRestoreMember primary, PrivateRestoreMember alternate, Action whileFrozen = null)
        {
            var context = PrivateRestoreCaptureContext;
            using (var frame = fixture.Registry.BeginCriticalWriterFrame(context))
            using (var preparation = fixture.Registry.BeginParticipantPreparation(context))
            {
                fixture.Runtime.FreezeProductionSave(true);
                try
                {
                    whileFrozen?.Invoke();
                    Assert.IsTrue(preparation.Prepare(), primary.CaptureFailure ?? alternate.CaptureFailure);
                    frame.CompleteOwnedPreparation();
                    frame.PrepareOwnedCapture(context);
                    frame.Capture(context);
                    byte[] native = fixture.SaveCurrent();
                    byte[] first = fixture.Saves[primary.Identifier](context);
                    byte[] second = fixture.Saves[alternate.Identifier](context);
                    Assert.IsTrue(frame.TryGetWrittenCapture(out _, out string reason), reason);
                    return (native, first, second);
                }
                finally
                {
                    fixture.Runtime.EndProductionSave();
                }
            }
        }

        private static void OpenPrivateRestoreArchive(RuntimeBinding fixture,
            PrivateRestoreMember primary, PrivateRestoreMember alternate, (byte[] Native, byte[] Primary, byte[] Alternate) archive)
        {
            fixture.BeforePrepare = () =>
            {
                fixture.Loads[primary.Identifier](archive.Primary);
                fixture.Loads[alternate.Identifier](archive.Alternate);
            };
            fixture.Begin(MissionStartKind.LoadedSave);
            fixture.Read(archive.Native, fixture.Session);
            Assert.IsNotNull(primary.Token, primary.StageFailure);
            Assert.IsNotNull(alternate.Token, alternate.StageFailure);

            // Begin completed the native load, and Read closed the entire registry window.
            // Only the managed Ready notification still belongs to the pending attempt.
            var clock = MissionLifecycleService.NativeClock;
            Assert.IsNotNull(clock);
            Assert.IsNotNull(clock.World);
            Assert.AreEqual(fixture.Session, clock.World.Mission);
            Assert.AreSame(MissionLifecycleService.ActiveContext, clock.Context);
            Assert.IsFalse(MissionLifecycleService.HasStartedMission);
            Assert.IsTrue(fixture.Retirement.TryPrepare(out var sharedPlan, out string reason), reason);
            Assert.AreEqual(0, sharedPlan.Allocations.Count,
                "The existing retirement gate accepts this completed registry and native world.");
            Assert.IsFalse(primary.Token.TryPublish(out _, out _),
                "The private reference must remain passive until the managed mission is ready.");
            Assert.IsFalse(primary.Token.TryReadCurrent(out var unavailable, out _));
            Assert.IsNull(unavailable);

            fixture.Ready();
            Assert.IsTrue(MissionLifecycleService.HasStartedMission);
            Assert.AreSame(clock.World, MissionLifecycleService.NativeWorld);
            Assert.AreSame(MissionLifecycleService.ActiveContext, MissionLifecycleService.NativeClock.Context);
        }

        private static (byte[] Native, byte[] Primary, byte[] Alternate) CheckpointRetiredStock(RuntimeBinding fixture,
            PrivateRestoreMember primary, PrivateRestoreMember alternate)
        {
            RetirementProbes(fixture, RetirementBuilding);
            Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
            Assert.AreEqual(1, plan.Allocations.Count);
            Assert.AreEqual(4, plan.Allocations[0].Quantity);
            Assert.IsTrue(fixture.Retirement.TryCommit(plan, out var status, out reason), reason);
            Assert.AreEqual(GoodsTransactionStatus.Applied, status);
            Assert.IsNull(primary.Token, "The shared debit alone must not make detached private stock available.");
            var archive = CapturePrivateRestoreArchive(fixture, primary, alternate);
            var native = VersionedSaveRecordCodec.Decode(archive.Native, 3);
            Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, native.Status);
            Assert.IsTrue(native.Entries.TryGet("ledger", out byte[] ledger));
            Assert.IsTrue(native.Entries.TryGet("stores", out byte[] stores));
            Assert.IsTrue(NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(), ledger, stores,
                out var saved, out reason), reason);
            Assert.AreEqual(1, saved.RowCount);
            Assert.IsTrue(saved.TryGetBalance(PrivateRestoreForeignGood, 1, out var foreign));
            Assert.AreEqual(9, foreign.Quantity);
            return archive;
        }

        // Actual registration, prepared/load callbacks, shared debit, protected freeze and transport
        // execute against a managed world/transport fixture. No installed hook or game is used.
        [TestMethod]
        public void RetiredPrivatePublicationWaitsForCompleteLoadAndOnlyItsWinningStateRemainsCurrent()
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                var archive = CheckpointRetiredStock(fixture, first, alternate);
                OpenPrivateRestoreArchive(fixture, first, alternate, archive);
                Assert.IsFalse(first.PublishedInPrepared || alternate.PublishedInPrepared);
                Assert.IsFalse(first.PublishedInLoaded || alternate.PublishedInLoaded,
                    "The registry must finalize the whole matching Loaded pass before publishing.");

                var original = first.Token;
                var other = alternate.Token;
                Assert.IsFalse(original.TryReadCurrent(out var unavailable, out _));
                Assert.IsNull(unavailable);
                Assert.IsTrue(original.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(original.TryReadCurrent(out var current, out reason), reason);
                Assert.AreSame(first.Detached, current);
                Assert.AreEqual((byte)4, current.Quantity);
                current.Quantity = 9;

                Assert.IsFalse(other.TryPublish(out _, out _), "A second same-owner participant cannot replace the selected state.");
                Assert.IsFalse(other.TryReadCurrent(out unavailable, out _));
                Assert.IsNull(unavailable);
                Assert.IsTrue(original.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(original.TryReadCurrent(out current, out reason), reason);
                Assert.AreEqual((byte)9, current.Quantity);

                first.CaptureSelectedState = true;
                var updated = CapturePrivateRestoreArchive(fixture, first, alternate, () =>
                    Assert.IsFalse(original.TryPublish(out _, out _), "The existing freeze still prohibits publishing."));
                CollectionAssert.AreEqual(archive.Native, updated.Native, "Private publication and capture must leave the shared record intact.");
                var restored = VersionedSaveRecordCodec.Decode(updated.Primary, 2);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, restored.Status);
                Assert.IsTrue(restored.Entries.TryGet("quantity", out byte[] savedQuantity));
                CollectionAssert.AreEqual(new byte[] { 9 }, savedQuantity);

                OpenPrivateRestoreArchive(fixture, first, alternate, updated);
                Assert.IsFalse(original.TryReadCurrent(out unavailable, out _));
                Assert.IsNull(unavailable);
                Assert.IsFalse(original.TryPublish(out _, out _));
                Assert.IsTrue(first.Token.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(first.Token.TryReadCurrent(out current, out reason), reason);
                Assert.AreSame(first.Detached, current);
                Assert.AreEqual((byte)9, current.Quantity);
            }
        }

        [TestMethod]
        public void RetiredPrivateReadRevokesAtRegistryInvalidationBeforeNativeStorageObserverCleanup()
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                OpenPrivateRestoreArchive(fixture, first, alternate, CheckpointRetiredStock(fixture, first, alternate));
                var token = first.Token;
                Assert.IsTrue(token.TryPublish(out _, out string reason), reason);
                Assert.IsTrue(token.TryReadCurrent(out var current, out reason), reason);
                Assert.AreSame(first.Detached, current);

                object originalWorld = MissionLifecycleService.NativeWorld;
                long prior = fixture.Registry.CurrentGeneration;
                int atBoundary = 0;
                // Interpose only on the fixture's notification so the actual BeginLoad performs
                // registry invalidation first, while the storage owner has not run cleanup yet.
                var observer = typeof(VersionedSaveDataRegistry).GetField("generationObserver",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var originalObserver = (Action<long>)observer.GetValue(fixture.Registry);
                Assert.IsNotNull(originalObserver);
                Action<long> atGenerationChange = generation =>
                {
                    try
                    {
                        atBoundary++;
                        Assert.AreEqual(prior + 1, generation);
                        Assert.AreEqual(generation, fixture.Registry.CurrentGeneration);
                        Assert.AreSame(originalWorld, MissionLifecycleService.NativeWorld);
                        Assert.IsFalse(token.TryReadCurrent(out var unavailable, out _));
                        Assert.IsNull(unavailable);
                        Assert.IsFalse(token.TryPublish(out _, out _));
                    }
                    finally { originalObserver(generation); }
                };

                observer.SetValue(fixture.Registry, atGenerationChange);
                try
                {
                    fixture.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "replacement.sav", fixture.Session);
                }
                finally
                {
                    observer.SetValue(fixture.Registry, originalObserver);
                }
                Assert.AreEqual(1, atBoundary);
                Assert.IsFalse(token.TryReadCurrent(out _, out _));
            }
        }
    }
}
