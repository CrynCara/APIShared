using System;
using System.Reflection;
using System.Threading;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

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
            internal CriticalSaveParticipant Participant => participant;
            internal NativeStorageRuntime.PrivateArmoryCapacityOwner ArmoryOwner;
            internal NativeStorageRuntime.PrivateArmoryEditorCreated<PrivateRestoreStock> CreatedToken;
            internal NativeStorageRuntime.PrivateArmoryLoadedMap<PrivateRestoreStock> LoadedMapToken;
            internal Action<VersionedSaveLoad> PreparedObserver, LoadedObserver;
            internal NativeStorageArmoryClaim[] ArmoryClaims;
            internal byte[] ArmoryFingerprintOverride;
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
                PreparedObserver?.Invoke(load);
                if (load.Status != VersionedSaveLoadStatus.Restored) return;

                Detached = new PrivateRestoreStock(load.Entries["quantity"][0]);
                bool accepted;
                if (ArmoryOwner != null)
                    accepted = ArmoryOwner.TryStageRestore(load, ArmoryFingerprintOverride ?? load.Entries["companion"],
                        Detached, ArmoryClaims, out Token, out StageFailure);
                else if (ArmoryClaims == null)
                    accepted = fixture.Retirement.TryPreparePrivateRestore(participant, load, load.Entries["companion"],
                        Detached, out Token, out StageFailure);
                else
                    accepted = fixture.Runtime.TryStagePrivateArmoryRestore(fixture.Retirement, participant, load,
                        ArmoryFingerprintOverride ?? load.Entries["companion"], Detached, ArmoryClaims, out Token, out StageFailure);
                if (accepted) PublishedInPrepared = Token.TryPublish(out _, out _);
            }

            private void Loaded(VersionedSaveLoad load)
            {
                LoadedObserver?.Invoke(load);
                if (load.Status == VersionedSaveLoadStatus.Restored && Token != null)
                    PublishedInLoaded = Token.TryPublish(out _, out _);
            }

            private bool PrepareCapture(VersionedSaveContext context, ref object state)
            {
                if (!fixture.Runtime.TryReadFrozenNativeStorageFingerprint(participant,
                    out capturedFingerprint, out CaptureFailure)) return false;

                capturedQuantity = initialQuantity;
                if (!CaptureSelectedState) return true;

                if (Token == null && LoadedMapToken != null)
                {
                    if (!LoadedMapToken.TryReadCurrent(out var mapState, out CaptureFailure)) return false;
                    capturedQuantity = mapState.Quantity;
                    return true;
                }
                if (Token == null && CreatedToken != null)
                {
                    if (!CreatedToken.TryReadCurrent(out var createdState, out CaptureFailure)) return false;
                    capturedQuantity = createdState.Quantity;
                    return true;
                }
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

        private static RuntimeBinding BindPrivateRestoreMembers(out PrivateRestoreMember first, out PrivateRestoreMember alternate,
            bool electArmory = false, bool armoryCatalog = false, Func<bool> capacityAvailable = null)
        {
            PrivateRestoreMember primary = null, competing = null;
            var pool = armoryCatalog ? StoragePool.Armory : StoragePool.Granary;
            var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, goodPool: pool, capacityAvailable: capacityAvailable, seedStock: (state, good) =>
                {
                    RetirementStock(state, good, 10, 4, pool);
                    Assert.IsTrue(state.TryRegister(PrivateRestoreForeignGood, StoragePool.Granary, out string reason), reason);
                    RetirementStock(state, PrivateRestoreForeignGood, 11, 9);
                },
                configure: binding =>
                {
                    primary = new PrivateRestoreMember(binding, "private-first", 4);
                    competing = new PrivateRestoreMember(binding, "private-second", 12);
                    if (electArmory)
                    {
                        lock (binding.Gate)
                        {
                            Assert.IsTrue(binding.Runtime.TryElectPrivateArmoryCapacity(binding.Retirement, primary.Participant,
                                out string reason), reason);
                            Assert.IsFalse(binding.Runtime.TryElectPrivateArmoryCapacity(binding.Retirement, competing.Participant, out _));
                        }
                    }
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
            PrivateRestoreMember primary, PrivateRestoreMember alternate, (byte[] Native, byte[] Primary, byte[] Alternate) archive,
            bool primaryExpected = true)
        {
            fixture.BeforePrepare = () =>
            {
                fixture.Loads[primary.Identifier](archive.Primary);
                fixture.Loads[alternate.Identifier](archive.Alternate);
            };
            fixture.Begin(MissionStartKind.LoadedSave);
            fixture.Read(archive.Native, fixture.Session);
            if (primaryExpected) Assert.IsNotNull(primary.Token, primary.StageFailure);
            else Assert.IsNull(primary.Token);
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
            var staged = primary.Token ?? alternate.Token;
            Assert.IsFalse(staged.TryPublish(out _, out _),
                "The private reference must remain passive until the managed mission is ready.");
            Assert.IsFalse(staged.TryReadCurrent(out var unavailable, out _));
            Assert.IsNull(unavailable);

            fixture.Ready();
            Assert.IsTrue(MissionLifecycleService.HasStartedMission);
            Assert.AreSame(clock.World, MissionLifecycleService.NativeWorld);
            Assert.AreSame(MissionLifecycleService.ActiveContext, MissionLifecycleService.NativeClock.Context);
        }

        private static (byte[] Native, byte[] Primary, byte[] Alternate) CheckpointRetiredStock(RuntimeBinding fixture,
            PrivateRestoreMember primary, PrivateRestoreMember alternate)
        {
            RetirementProbes(fixture, slot => slot == 10 ? RetirementBuilding(slot, fixture.GoodPool) : RetirementBuilding(slot));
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

        // The fixture bypasses only native startup. The actual storage, critical
        // registry, protected origin, mission, and quote entrance remain in use.
        private static void MarkArmoryCapacityReady(RuntimeBinding fixture)
        {
            typeof(NativeStorageRuntime).GetField("ready", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(fixture.Runtime, true);
        }

        [TestMethod]
        [DataRow(0, false)] [DataRow(4, false)]
        [DataRow(0, true)] [DataRow(4, true)]
        public void NativeStoragePrivateArmoryRefusesGranaryCatalogForEmptyAndPopulatedClaims(int quantity, bool boundMismatch)
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, armoryCatalog: boundMismatch))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = quantity == 0
                    ? Array.Empty<NativeStorageArmoryClaim>()
                    : new[] { new NativeStorageArmoryClaim(12, 120, 1, quantity) };
                var archive = CheckpointRetiredStock(fixture, first, alternate);
                OpenPrivateRestoreArchive(fixture, first, alternate, archive, primaryExpected: boundMismatch);

                if (boundMismatch)
                {
                    Assert.IsTrue(fixture.Retirement.TryPrepare(out var plan, out string reason), reason);
                    Assert.AreEqual(0, plan.Allocations.Count);
                    Assert.IsTrue(fixture.Retirement.TryCommit(plan, out var status, out reason), reason);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.AreSame(MissionLifecycleService.NativeWorld, fixture.BoundWorld);

                    // The original framed pair is a retired Armory. Replace only the
                    // fixture's bound catalog to exercise the independent publication guard.
                    var granary = new NativeStorageState();
                    Assert.IsTrue(granary.TryRegister(fixture.Good, StoragePool.Granary, out reason), reason);
                    typeof(NativeStorageRuntime).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(fixture.Runtime, granary);

                    Assert.IsFalse(first.Token.TryPublish(out status, out reason));
                    Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                    StringAssert.Contains(reason, "different storage pool");
                    Assert.IsFalse(first.Token.TryReadCurrent(out var unavailable, out _));
                    Assert.IsNull(unavailable);
                    Assert.AreSame(granary, fixture.CurrentState);
                    return;
                }

                StringAssert.Contains(first.StageFailure, "different storage pool");
                Assert.IsTrue(alternate.Token.TryPublish(out var genericStatus, out string genericReason), genericReason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, genericStatus);
                Assert.IsTrue(alternate.Token.TryReadCurrent(out var restored, out genericReason), genericReason);
                Assert.AreEqual((byte)12, restored.Quantity);
            }
        }

        [TestMethod]
        [DataRow(false, 4)]
        [DataRow(true, 0)]
        [DataRow(true, 4)]
        public void NativeArmoryCapacityReadRequiresOnlyTheExplicitElectedSelection(bool elect, int quantity)
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, elect, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = quantity == 0
                    ? Array.Empty<NativeStorageArmoryClaim>()
                    : new[] { new NativeStorageArmoryClaim(12, 120, 1, quantity) };
                var archive = CheckpointRetiredStock(fixture, first, alternate);
                OpenPrivateRestoreArchive(fixture, first, alternate, archive);
                MarkArmoryCapacityReady(fixture);

                var armory = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 45, 50);
                var granary = RetirementBuilding(11);
                Assert.AreEqual(!elect, fixture.Runtime.TryGetNativeOccupied(armory, out int occupancy));
                Assert.AreEqual(0, occupancy);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(granary, out int unaffected));
                Assert.AreEqual(9, unaffected);
                Assert.IsFalse(fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out _));

                if (elect)
                {
                    Assert.IsFalse(alternate.Token.TryPublish(out _, out _));
                    Assert.IsFalse(alternate.Token.TryReadCurrent(out _, out _));
                }
                Assert.IsTrue(first.Token.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(armory, out occupancy));
                Assert.AreEqual(elect ? quantity : 0, occupancy);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(granary, out unaffected));
                Assert.AreEqual(9, unaffected);

                var reused = new NativeStorageProbe(true, 12, 121, 1, StoragePool.Armory, 45, 50);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(reused, out occupancy));
                Assert.AreEqual(0, occupancy);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void EmptyPrivateArmoryBindingRequiresACompleteReadableArchivedNoRecord(bool corrupt)
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out _, electArmory: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                fixture.BeforePrepare = corrupt ? (Action)(() => fixture.Loads[first.Identifier](new byte[] { 22 })) : null;
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);
                MarkArmoryCapacityReady(fixture);
                Assert.IsFalse(fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out _),
                    "Native completion alone does not authorize the managed-ready path.");
                fixture.Ready();

                var armory = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 45, 50);
                Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(armory, out _));
                Assert.AreEqual(!corrupt, fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out string reason), reason);
                Assert.AreEqual(!corrupt, fixture.Runtime.TryGetNativeOccupied(armory, out int occupancy));
                Assert.AreEqual(0, occupancy);
                Assert.AreEqual(!corrupt, fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out reason), reason);
            }
        }

        private sealed unsafe class ArmoryTransactionWallet : IGoodsWalletBackend, IDisposable
        {
            private readonly IntPtr allocation = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(int));
            private readonly object world;
            public object EngineMonitor { get; }
            public object World { get { OnWorldRead?.Invoke(); return world; } }
            public bool IsReady => true;
            public bool HasAuthorityContext => true;
            internal int Gold => *(int*)allocation;
            internal Action OnWorldRead, OnGoldRead;

            internal ArmoryTransactionWallet(object gate, object world)
            {
                EngineMonitor = gate; this.world = world;
                *(int*)allocation = 100;
            }

            public bool TryGetGoldCell(int player, out int* cell)
            {
                OnGoldRead?.Invoke();
                cell = (int*)allocation;
                return player == 1;
            }

            public void Dispose() => System.Runtime.InteropServices.Marshal.FreeHGlobal(allocation);
        }

        // These cases drive the four actual commit owners with a real protected
        // registry and current-capacity publication, plus private wallet/actor buffers.
        [TestMethod]
        [DataRow("scalar", false)] [DataRow("scalar", true)]
        [DataRow("batch", false)] [DataRow("batch", true)]
        [DataRow("cargo", false)] [DataRow("cargo", true)]
        [DataRow("worker", false)] [DataRow("worker", true)]
        public void PrivateArmoryTransactionsValidateSelectionAfterReentrantReads(string path, bool revoke)
        {
            using (var fixture = BindPrivateRestoreMembers(out var primary, out var alternate, electArmory: true, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            using (var actor = new NativeStorageDeliveryTests.ActorBuffer())
            {
                var destination = new NativeStorageProbe(true, actor.Destination.Slot, actor.Destination.GlobalId, 1,
                    StoragePool.Armory, 45, 50);
                primary.ArmoryClaims = new[] { new NativeStorageArmoryClaim(
                    destination.Slot, destination.GlobalId, destination.PlayerId, 4) };
                OpenPrivateRestoreArchive(fixture, primary, alternate, CheckpointRetiredStock(fixture, primary, alternate));
                MarkArmoryCapacityReady(fixture);
                RetirementProbes(fixture, slot => slot == destination.Slot ? destination : RetirementBuilding(slot));
                Assert.IsTrue(primary.Token.TryPublish(out _, out string reason), reason);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(destination, out int occupied));
                Assert.AreEqual(4, occupied);
                var state = fixture.CurrentState;
                var good = new CustomGoodId("transaction.foreign", "armory-output");
                Assert.IsTrue(state.TryRegister(good, StoragePool.Armory, out reason), reason);
                NativeStorageState.CargoLot lot = default;
                if (path == "cargo")
                {
                    Assert.AreEqual(GoodsTransactionStatus.Applied,
                        state.PrepareCreateCargo(good, 1, 1, 2, out var plan, out lot, out reason), reason);
                    using (plan) plan.Publish();
                }
                state.Capture(out byte[] originalGoods, out byte[] originalStores);
                object world = MissionLifecycleService.NativeWorld;
                var expected = new NativeStorageSnapshot(world, destination, occupied);
                var witness = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Runtime, world, StoragePool.Armory);
                Assert.IsTrue(witness.CanPrepare && witness.IsElected);
                long generation = fixture.Registry.CurrentGeneration;
                int fired = 0, contextReads = 0;
                Action invalidate = () =>
                {
                    if (fired++ == 0)
                        fixture.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "armory-mutation-revokes.sav", fixture.Session);
                };

                using (var wallet = new ArmoryTransactionWallet(fixture.Gate, world))
                {
                    if (revoke && path == "scalar") wallet.OnGoldRead = invalidate;
                    if (revoke && (path == "cargo" || path == "worker"))
                        wallet.OnWorldRead = () => { if (++contextReads == 2) invalidate(); };
                    var scalar = new NativeStorageExchangeEngine(wallet);
                    var cargoEngine = new NativeStorageCargoEngine(wallet);
                    var delivery = new NativeStorageDeliveryEngine(wallet);
                    bool applied;
                    GoodsTransactionStatus status;
                    if (path == "scalar")
                        applied = scalar.TryExchange(state, good, expected, destination, 1, 1, -10,
                            _ => destination, out status, out reason, witness);
                    else if (path == "batch")
                    {
                        var changes = new[] { new NativeStorageBatchRow(good, destination, 1) };
                        Assert.IsTrue(NativeStorageBatch.TryCreate(good.OwnerGuid, world, changes, -10, out var batch, out reason), reason);
                        var capacity = NativeStorageRuntime.ArmoryTransaction.CaptureBatch(fixture.Runtime, batch);
                        applied = scalar.TryExchangeBatch(state, batch, new[] { destination }, 1,
                            _ => { if (revoke) invalidate(); return destination; }, out status, out reason, capacity);
                    }
                    else if (path == "cargo")
                        applied = cargoEngine.TryDeposit(state, good.OwnerGuid, lot, world, true, expected.Probe, destination,
                            1, out _, out status, out reason, witness);
                    else
                        applied = delivery.TryDeliver(state, good, world, destination, actor.Actor, out status, out reason, witness);

                    if (revoke)
                    {
                        Assert.AreEqual(1, fired);
                        Assert.AreEqual(generation + 1, fixture.Registry.CurrentGeneration);
                        Assert.IsFalse(applied);
                        Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                        state.Capture(out byte[] remainingGoods, out byte[] remainingStores);
                        CollectionAssert.AreEqual(originalGoods, remainingGoods);
                        CollectionAssert.AreEqual(originalStores, remainingStores);
                        Assert.AreEqual(100, wallet.Gold);
                        Assert.AreEqual((short)2, actor.Cargo);
                    }
                    else
                    {
                        Assert.AreEqual(generation, fixture.Registry.CurrentGeneration);
                        Assert.IsTrue(applied, reason);
                        Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                        Assert.AreEqual(1, state.GetQuantity(good, destination));
                        Assert.AreEqual(path == "scalar" || path == "batch" ? 90 : 100, wallet.Gold);
                        Assert.AreEqual((short)(path == "worker" ? 1 : 2), actor.Cargo);
                        Assert.AreEqual((ushort)0xA55A, actor.Adjacent);
                        if (path == "cargo")
                        {
                            Assert.IsTrue(cargoEngine.TryDeposit(state, good.OwnerGuid, lot, world, true, expected.Probe, destination,
                                1, out var replay, out status, out reason, witness), reason);
                            Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                            Assert.AreEqual(1, replay.Remaining);
                            Assert.AreEqual(1, state.GetQuantity(good, destination));
                        }
                    }
                    Assert.IsFalse(state.HasPreparedPublication);
                    Assert.AreEqual(9, state.GetOccupied(11, 111, 1, StoragePool.Granary));
                }
            }
        }

        // Keep the exact live home, private claim, destination, and world intact.
        // Withdraw logical capacity on a separate thread before or after the real reservation.
        [TestMethod]
        [DataRow("stable")]
        [DataRow("revoke-first")]
        [DataRow("writer-first")]
        public unsafe void ElectedWorkerDeliveryOrdersPublicationWithLogicalCapacityRevocation(string order)
        {
            const int WaitMilliseconds = 5000;
            bool revokeFirst = order == "revoke-first";
            bool writerFirst = order == "writer-first";
            bool revoke = revokeFirst || writerFirst;
            var capacity = new StockpileCapacityPublication();
            capacity.Open();
            using (var fixture = BindPrivateRestoreMembers(out var primary, out var alternate,
                electArmory: true, armoryCatalog: true, capacityAvailable: () => capacity.IsAvailable))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            using (var actor = new NativeStorageDeliveryTests.ActorBuffer())
            using (var revokeRequest = new ManualResetEventSlim())
            using (var revokeComplete = new ManualResetEventSlim())
            {
                actor.Worker->r_UnitChimp = eChimps.CHIMP_TYPE_ARMOURER;
                actor.Home->r_BuildingType = eStructs.STRUCT_ARMOURERS_WORKSHOP;
                var destination = new NativeStorageProbe(true, actor.Destination.Slot, actor.Destination.GlobalId, 1,
                    StoragePool.Armory, 44, 50);
                var claim = new NativeStorageArmoryClaim(destination.Slot, destination.GlobalId, destination.PlayerId, 4);
                primary.ArmoryClaims = new[] { claim };
                OpenPrivateRestoreArchive(fixture, primary, alternate, CheckpointRetiredStock(fixture, primary, alternate));
                MarkArmoryCapacityReady(fixture);
                RetirementProbes(fixture, slot => slot == destination.Slot ? destination : RetirementBuilding(slot));
                Assert.IsTrue(primary.Token.TryPublish(out _, out string reason), reason);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(destination, out int occupied));
                Assert.AreEqual(4, occupied);
                Assert.IsTrue(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.Runtime.HasUnreadyArchiveSaveDemand);

                var state = fixture.CurrentState;
                var good = new CustomGoodId("revocation.fixture", "armory-output");
                Assert.IsTrue(state.TryRegister(good, StoragePool.Armory, out reason), reason);
                state.Capture(out byte[] originalLedger, out byte[] originalStores);
                var world = MissionLifecycleService.NativeWorld;
                long generation = fixture.Registry.CurrentGeneration;
                var witness = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Runtime, world, StoragePool.Armory);
                Assert.IsTrue(witness.IsElected && witness.CanPrepare);
                Assert.AreEqual(4, witness.Occupancy.GetQuantity(claim));
                var selectionField = typeof(NativeStorageRuntime).GetField("privateRestoreSet",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                object selectedClaims = selectionField.GetValue(fixture.Runtime);
                Assert.IsNotNull(selectedClaims);
                int engineThread = Thread.CurrentThread.ManagedThreadId;
                int revokerThread = 0, releaseRevoker = 0;
                bool revokerHeldEngine = false;
                var revoker = new Thread(() =>
                {
                    if (!revokeRequest.Wait(WaitMilliseconds) || Volatile.Read(ref releaseRevoker) == 0) return;
                    revokerThread = Thread.CurrentThread.ManagedThreadId;
                    revokerHeldEngine = Monitor.IsEntered(fixture.Gate);
                    capacity.Revoke();
                    revokeComplete.Set();
                }) { IsBackground = true };

                using (var wallet = new ArmoryTransactionWallet(fixture.Gate, world))
                {
                    int walletReads = 0, walletReadsAtProbe = 0, finalProbes = 0, reservations = 0;
                    bool preparedAtProbe = false, readyAtProbe = false, revokedBeforePublish = false;
                    bool reserved = false;
                    void PublishLogicalRevocation()
                    {
                        Volatile.Write(ref releaseRevoker, 1);
                        revokeRequest.Set();
                        revokedBeforePublish = revokeComplete.Wait(WaitMilliseconds) && !fixture.Runtime.IsCurrentWorldReady;
                    }
                    wallet.OnWorldRead = () => walletReads++;
                    RetirementProbes(fixture, slot =>
                    {
                        if (slot != destination.Slot) return RetirementBuilding(slot);
                        finalProbes++;
                        walletReadsAtProbe = walletReads;
                        preparedAtProbe = state.HasPreparedPublication;
                        readyAtProbe = fixture.Runtime.IsCurrentWorldReady;
                        if (revokeFirst) PublishLogicalRevocation();
                        return destination;
                    });
                    bool Reserve(out StockpileCapacityPublication.Lease lease)
                    {
                        reservations++;
                        reserved = capacity.TryReserve(out lease);
                        if (writerFirst && reserved) PublishLogicalRevocation();
                        return reserved;
                    }

                    var delivery = new NativeStorageDeliveryEngine(wallet);
                    bool applied, closed = true;
                    GoodsTransactionStatus status;
                    if (revoke) revoker.Start();
                    try
                    {
                        applied = delivery.TryDeliver(state, good, world, destination, actor.Actor,
                            out status, out reason, witness, Reserve);
                    }
                    finally
                    {
                        if (revoke)
                        {
                            revokeRequest.Set();
                            closed = revoker.Join(WaitMilliseconds);
                        }
                    }

                    // Observations made inside the provider catch must be asserted outside it.
                    Assert.IsTrue(closed, "The bounded revoker must finish.");
                    Assert.AreEqual(1, finalProbes);
                    Assert.AreEqual(1, reservations);
                    Assert.AreEqual(!revokeFirst, reserved);
                    Assert.AreEqual(2, walletReadsAtProbe, "Revocation follows the real final wallet-world check.");
                    Assert.IsTrue(preparedAtProbe && readyAtProbe);
                    Assert.AreEqual(revoke, revokedBeforePublish);
                    if (revoke)
                    {
                        Assert.AreNotEqual(0, revokerThread);
                        Assert.AreNotEqual(engineThread, revokerThread);
                        Assert.IsFalse(revokerHeldEngine);
                        Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                        Assert.IsTrue(fixture.Runtime.HasUnreadyArchiveSaveDemand);
                    }
                    Assert.AreSame(world, MissionLifecycleService.NativeWorld);
                    Assert.AreEqual(generation, fixture.Registry.CurrentGeneration);
                    Assert.AreSame(state, fixture.CurrentState);
                    Assert.AreSame(selectedClaims, selectionField.GetValue(fixture.Runtime));
                    Assert.AreEqual(4, witness.Occupancy.GetQuantity(claim));
                    Assert.AreEqual((ushort)0xA55A, actor.Adjacent);
                    Assert.AreEqual(100, wallet.Gold);
                    Assert.IsFalse(state.HasPreparedPublication);
                    const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;
                    var importGate = typeof(NativeStorageRuntime).GetField("importSync", InstanceFields).GetValue(fixture.Runtime);
                    var registryGate = typeof(VersionedSaveDataRegistry).GetField("sync", InstanceFields).GetValue(fixture.Registry);
                    Assert.IsFalse(Monitor.IsEntered(importGate));
                    Assert.IsFalse(Monitor.IsEntered(registryGate));

                    int quantity = state.GetQuantity(good, destination);
                    long sequence = state.GetLastSequence(good.OwnerGuid);
                    if (revokeFirst)
                    {
                        Assert.IsFalse(applied, reason);
                        StringAssert.Contains(reason, "capacity protection");
                        Assert.AreEqual((short)2, actor.Cargo);
                        Assert.AreEqual(0, quantity);
                        Assert.AreEqual(0L, sequence);
                        state.Capture(out byte[] ledger, out byte[] stores);
                        CollectionAssert.AreEqual(originalLedger, ledger);
                        CollectionAssert.AreEqual(originalStores, stores);
                    }
                    else
                    {
                        Assert.IsTrue(applied, reason);
                        Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                        Assert.AreEqual((short)1, actor.Cargo);
                        Assert.AreEqual(1, quantity);
                        Assert.AreEqual(1L, sequence);
                    }
                    if (writerFirst)
                    {
                        state.Capture(out byte[] committedLedger, out byte[] committedStores);
                        capacity.Open();
                        Assert.IsFalse(capacity.IsAvailable);
                        RetirementProbes(fixture, slot => slot == destination.Slot ? destination : RetirementBuilding(slot));
                        var retry = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Runtime, world, StoragePool.Armory);
                        Assert.IsTrue(retry.IsElected && retry.CanPrepare);
                        Assert.IsFalse(delivery.TryDeliver(state, good, world, destination, actor.Actor,
                            out _, out reason, retry, capacity.TryReserve));
                        StringAssert.Contains(reason, "capacity protection");
                        Assert.AreEqual((short)1, actor.Cargo);
                        Assert.AreEqual(1L, state.GetLastSequence(good.OwnerGuid));
                        state.Capture(out byte[] afterLedger, out byte[] afterStores);
                        CollectionAssert.AreEqual(committedLedger, afterLedger);
                        CollectionAssert.AreEqual(committedStores, afterStores);
                    }
                }
            }
        }

        // Drive the real runtime maintenance read from the final destination probe.
        // The registry, selected state and exchange owner are production code;
        // only native probe/wallet leaves use the existing owned-buffer fixture.
        [TestMethod]
        [DataRow("commit")]
        [DataRow("rollback")]
        [DataRow("probe-fault")]
        public void NativeStorageReentrantMaintenanceRefusalDoesNotPoisonWorld(string outcome)
        {
            using (var fixture = BindPrivateRestoreMembers(out var primary, out var alternate,
                electArmory: true, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                var destination = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 45, 50);
                primary.ArmoryClaims = new[] { new NativeStorageArmoryClaim(12, 120, 1, 4) };
                OpenPrivateRestoreArchive(fixture, primary, alternate, CheckpointRetiredStock(fixture, primary, alternate));
                MarkArmoryCapacityReady(fixture);
                RetirementProbes(fixture, slot => slot == destination.Slot ? destination : RetirementBuilding(slot));
                Assert.IsTrue(primary.Token.TryPublish(out _, out string reason), reason);
                // Publishing the private selection does not bind the current shared
                // archive. Use the same real activation as the existing transaction fixture.
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(destination, out int occupied));
                Assert.AreEqual(4, occupied);
                var state = fixture.CurrentState;
                var good = new CustomGoodId("reentrant.maintenance", "armory-output");
                Assert.IsTrue(state.TryRegister(good, StoragePool.Armory, out reason), reason);
                state.Capture(out byte[] originalGoods, out byte[] originalStores);
                object world = MissionLifecycleService.NativeWorld;
                int calls = 0;
                bool armed = true, failExistingProbe = false;
                bool nestedSequence = true, stockReadable = false, worldReady = false;
                bool nestedPrepared = false, nestedPreparedAfter = false;
                bool nestedStateBefore = false, nestedStateAfter = false;
                long nestedSequenceValue = -1;
                GoodsBalance stock = default;
                string nestedReason = null;
                Func<int, NativeStorageProbe> finalProbe = slot =>
                {
                    if (failExistingProbe && slot == 11)
                        throw new InvalidOperationException("Controlled failure of an existing published store probe.");
                    if (slot != destination.Slot) return RetirementBuilding(slot);
                    if (!armed) return destination;
                    calls++;
                    nestedPrepared = state.HasPreparedPublication;
                    nestedStateBefore = ReferenceEquals(state, fixture.CurrentState);
                    nestedSequence = fixture.Runtime.TryGetSequence(good.OwnerGuid, out nestedSequenceValue, out nestedReason);
                    nestedStateAfter = ReferenceEquals(state, fixture.CurrentState);
                    nestedPreparedAfter = state.HasPreparedPublication;
                    stockReadable = fixture.Runtime.TryGetStock(PrivateRestoreForeignGood, 1, out stock, out _);
                    worldReady = fixture.Runtime.IsCurrentWorldReady;
                    if (outcome == "probe-fault") throw new InvalidOperationException("Controlled final probe failure.");
                    return outcome == "rollback"
                        ? new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 46, 50)
                        : destination;
                };
                RetirementProbes(fixture, finalProbe);
                using (var wallet = new ArmoryTransactionWallet(fixture.Gate, world))
                {
                    var exchange = new NativeStorageExchangeEngine(wallet);
                    var expected = new NativeStorageSnapshot(world, destination, occupied);
                    var witness = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Runtime, world, StoragePool.Armory);
                    Assert.IsTrue(witness.IsElected && witness.CanPrepare,
                        "The actual current protected Armory witness must own this operation.");
                    bool applied = exchange.TryExchange(state, good, expected, destination, 1, 1, -10, finalProbe,
                        out var status, out reason, witness);
                    armed = false;
                    Assert.AreEqual(1, calls, "The nested read must run in the actual final destination probe.");
                    // Assert outside the exchange's preparation catch: a swallowed
                    // fixture assertion must not masquerade as a valid rollback.
                    Assert.IsTrue(nestedPrepared && nestedPreparedAfter,
                        "The final probe must observe the same in-flight prepared owner before and after the nested read.");
                    Assert.IsTrue(nestedStateBefore && nestedStateAfter,
                        "The runtime must remain bound to the exact state prepared by the exchange.");
                    Assert.IsFalse(nestedSequence);
                    Assert.AreEqual(0L, nestedSequenceValue);
                    Assert.IsFalse(string.IsNullOrEmpty(nestedReason));
                    Assert.IsTrue(stockReadable, "Committed stock reads retain their existing behavior during preparation.");
                    Assert.AreEqual(9L, stock.Quantity);
                    Assert.IsTrue(worldReady, "A transient overlap must not block the current world.");
                    Assert.AreSame(state, fixture.CurrentState);
                    Assert.AreEqual(outcome == "commit", applied, reason);
                    Assert.AreEqual(outcome == "commit" ? GoodsTransactionStatus.Applied : GoodsTransactionStatus.InvalidRequest, status);
                    Assert.AreEqual(outcome == "commit" ? 90 : 100, wallet.Gold);
                    Assert.AreEqual(outcome == "commit" ? 1 : 0, state.GetQuantity(good, destination));
                    Assert.IsFalse(state.HasPreparedPublication, "Both commit and rollback release the prepared owner.");
                    if (!applied)
                    {
                        state.Capture(out byte[] unchangedGoods, out byte[] unchangedStores);
                        CollectionAssert.AreEqual(originalGoods, unchangedGoods);
                        CollectionAssert.AreEqual(originalStores, unchangedStores);
                    }
                    Assert.IsTrue(fixture.Runtime.TryGetSequence(good.OwnerGuid, out long sequence, out reason), reason);
                    Assert.AreEqual(applied ? 1L : 0L, sequence);

                    // A further real operation proves that neither terminal path
                    // leaves a hidden prepared owner behind. A rollback retries
                    // the unused sequence; a success makes the matching withdrawal.
                    var next = new NativeStorageSnapshot(world, destination, occupied + state.GetQuantity(good, destination));
                    witness = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Runtime, world, StoragePool.Armory);
                    Assert.IsTrue(exchange.TryExchange(state, good, next, destination, sequence + 1,
                        applied ? -1 : 1, 0, finalProbe, out status, out reason, witness), reason);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.IsFalse(state.HasPreparedPublication);
                    Assert.AreEqual(9, state.GetOccupied(11, 111, 1, StoragePool.Granary));

                    if (outcome == "probe-fault")
                    {
                        // Once the transient interval has ended, a genuine
                        // reconciliation failure must still block this world.
                        state.Capture(out byte[] beforeFaultGoods, out byte[] beforeFaultStores);
                        failExistingProbe = true;
                        Assert.IsFalse(fixture.Runtime.TryGetSequence(good.OwnerGuid, out _, out _));
                        Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                        Assert.IsFalse(fixture.Runtime.TryGetStock(PrivateRestoreForeignGood, 1, out _, out _));
                        Assert.IsFalse(state.HasPreparedPublication);
                        state.Capture(out byte[] afterFaultGoods, out byte[] afterFaultStores);
                        CollectionAssert.AreEqual(beforeFaultGoods, afterFaultGoods);
                        CollectionAssert.AreEqual(beforeFaultStores, afterFaultStores);
                    }
                }
            }
        }

        private static NativeStoredGood ForeignArmoryImportGood(RuntimeBinding fixture, string owner = "foreign.import.owner")
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var key = new CustomGoodId(owner, "legacy-rack");
            var good = new NativeStoredGood(key, StoragePool.Armory);
            var definitions = (System.Collections.Generic.List<NativeStorageGoodRegistration>)typeof(NativeStorageRuntime)
                .GetField("definitions", flags).GetValue(fixture.Runtime);
            definitions.Add(new NativeStorageGoodRegistration(key, StoragePool.Armory));
            var handles = typeof(NativeStorageRuntime).GetField("registeredHandles", flags);
            var earlier = (NativeStoredGood[])handles.GetValue(fixture.Runtime);
            var next = new NativeStoredGood[earlier.Length + 1];
            Array.Copy(earlier, next, earlier.Length);
            next[earlier.Length] = good;
            handles.SetValue(fixture.Runtime, next);
            return good;
        }

        [TestMethod]
        [DataRow(45, false)]
        [DataRow(48, false)]
        [DataRow(45, true)]
        public void ExactAbsentArmorySelectionUnblocksForeignLegacyImportWithoutPartialEffects(int nativeUsed, bool revoke)
        {
            PrivateRestoreMember elected = null;
            ImportActor foreign = null;
            var destination = new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, nativeUsed, 50);
            using (var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, configure: value =>
                {
                    elected = new PrivateRestoreMember(value, "elected-no-record", 0);
                    var good = ForeignArmoryImportGood(value);
                    foreign = new ImportActor(value, good: good, identifier: "foreign-legacy-import",
                        allocations: new[] { new NativeStorageImportAllocation(good, destination.Slot, destination.GlobalId, 1, 3) });
                    lock (value.Gate)
                        Assert.IsTrue(value.Runtime.TryElectPrivateArmoryCapacity(value.Retirement, elected.Participant,
                            out string electionReason), electionReason);
                }))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                MarkArmoryCapacityReady(fixture);
                RetirementProbes(fixture, slot => slot == destination.Slot ? destination : default);
                fixture.Begin(MissionStartKind.LoadedSave);
                fixture.Read(null, fixture.Session);
                fixture.Ready();

                Assert.IsNotNull(elected);
                Assert.IsNull(elected.Token);
                Assert.IsTrue(foreign.Prepared, foreign.Reason);
                Assert.IsTrue(fixture.Runtime.HasPendingImports);
                var before = RetirementState(fixture);
                before.Capture(out byte[] goods, out byte[] stores);
                Assert.IsFalse(fixture.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out var status, out string reason));
                Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(destination, out _));
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));

                Assert.IsTrue(fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out reason), reason);
                Assert.IsTrue(fixture.Runtime.HasPendingImports);
                Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(destination, out _));
                Assert.IsFalse(fixture.Retirement.TryPrepare(out _, out _));

                long generation = fixture.Registry.CurrentGeneration;
                int reads = 0;
                RetirementProbes(fixture, slot =>
                {
                    if (slot != destination.Slot) return default;
                    if (++reads == 2 && revoke)
                        fixture.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "armory-import-revoked.sav", fixture.Session);
                    return destination;
                });
                bool applied = fixture.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out status, out reason);

                if (nativeUsed == 45 && !revoke)
                {
                    Assert.IsTrue(applied, reason);
                    Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                    Assert.IsFalse(fixture.Runtime.HasPendingImports);
                    Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(destination, out int occupied));
                    Assert.AreEqual(3, occupied);
                    var state = fixture.CurrentState;
                    Assert.IsTrue(state.TryGetCargo(foreign.Good.OwnerGuid, ImportActor.CreationSequence, out var cargo));
                    Assert.AreEqual(ImportActor.Carried, cargo.Remaining);
                    Assert.IsTrue(fixture.Runtime.TryCommitImport(foreign.Good.OwnerGuid, foreign.Plan, out status, out reason), reason);
                    Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                    Assert.AreEqual(3, state.GetQuantity(foreign.Good.Key, destination));
                }
                else
                {
                    Assert.IsFalse(applied);
                    Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                    Assert.AreEqual(generation + (revoke ? 1 : 0), fixture.Registry.CurrentGeneration);
                    Assert.AreSame(before, RetirementState(fixture));
                    before.Capture(out byte[] afterGoods, out byte[] afterStores);
                    CollectionAssert.AreEqual(goods, afterGoods);
                    CollectionAssert.AreEqual(stores, afterStores);
                    Assert.IsFalse(before.TryGetCargo(foreign.Good.OwnerGuid, ImportActor.CreationSequence, out _));
                    Assert.AreEqual(!revoke, fixture.Runtime.HasPendingImports);
                }
            }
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
        [DataRow(0)]
        [DataRow(4)]
        public void RetiredArmoryCapacityFollowsTheWinningPrivatePublication(int quantity)
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = quantity == 0
                    ? Array.Empty<NativeStorageArmoryClaim>()
                    : new[] { new NativeStorageArmoryClaim(10, 100, 1, quantity) };
                var archive = CheckpointRetiredStock(fixture, first, alternate);
                OpenPrivateRestoreArchive(fixture, first, alternate, archive);
                var token = first.Token;
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var unavailable, out _));
                Assert.IsNull(unavailable);

                if (quantity != 0)
                    first.ArmoryClaims[0] = new NativeStorageArmoryClaim(10, 100, 1, 49);

                Assert.IsTrue(token.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var occupancy, out reason), reason);
                var building = new NativeStorageProbe(true, 10, 100, 1, StoragePool.Armory, 42, 50);
                Assert.IsTrue(NativeStoragePrivateArmoryOccupancy.TryQuote(building, 0, occupancy, out var quote));
                Assert.AreEqual(quantity, quote.VirtualQuantity);
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(alternate.Token, out unavailable, out _));
                Assert.IsNull(unavailable);
                Assert.IsTrue(token.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var repeated, out reason), reason);
                Assert.AreSame(occupancy, repeated);

                OpenPrivateRestoreArchive(fixture, first, alternate, archive);
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(token, out unavailable, out _));
                Assert.IsNull(unavailable);
                Assert.IsTrue(alternate.Token.TryPublish(out status, out reason), reason);
                Assert.IsTrue(alternate.Token.TryReadCurrent(out var ordinary, out reason), reason);
                Assert.AreSame(alternate.Detached, ordinary);
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(alternate.Token, out unavailable, out _));
                Assert.IsNull(unavailable);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void RetiredArmorySelectionRefusesInvalidSourceOrCapacityWithoutDisplacingOrdinaryState(bool invalidCapacity)
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = new[] { new NativeStorageArmoryClaim(10, 100, 1, invalidCapacity ? 51 : 4) };
                if (!invalidCapacity) first.ArmoryFingerprintOverride = new byte[32];
                var archive = CheckpointRetiredStock(fixture, first, alternate);
                OpenPrivateRestoreArchive(fixture, first, alternate, archive, primaryExpected: false);

                Assert.IsNull(first.Token);
                Assert.IsFalse(string.IsNullOrEmpty(first.StageFailure));
                Assert.IsFalse(first.PublishedInPrepared || first.PublishedInLoaded);
                Assert.IsTrue(alternate.Token.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(alternate.Token.TryReadCurrent(out var state, out reason), reason);
                Assert.AreSame(alternate.Detached, state);
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(alternate.Token, out var missing, out _));
                Assert.IsNull(missing);
            }
        }

        [TestMethod]
        public void StalePreparedArmorySelectionCannotPublishBeforeRegistryObserverCleanup()
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = new[] { new NativeStorageArmoryClaim(10, 100, 1, 4) };
                OpenPrivateRestoreArchive(fixture, first, alternate, CheckpointRetiredStock(fixture, first, alternate));
                var token = first.Token;
                Assert.IsFalse(first.PublishedInPrepared || first.PublishedInLoaded);
                Assert.IsFalse(token.TryReadCurrent(out _, out _));

                var world = MissionLifecycleService.NativeWorld;
                long prior = fixture.Registry.CurrentGeneration;
                int observed = 0;
                var generationObserver = typeof(VersionedSaveDataRegistry).GetField("generationObserver",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var originalObserver = (Action<long>)generationObserver.GetValue(fixture.Registry);
                Assert.IsNotNull(originalObserver);
                Action<long> inspect = generation =>
                {
                    try
                    {
                        observed++;
                        Assert.AreEqual(prior + 1, generation);
                        Assert.AreEqual(generation, fixture.Registry.CurrentGeneration);
                        Assert.AreSame(world, MissionLifecycleService.NativeWorld);
                        Assert.IsFalse(token.TryPublish(out var status, out _));
                        Assert.AreEqual(GoodsTransactionStatus.InvalidRequest, status);
                        Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var claims, out _));
                        Assert.IsNull(claims);
                    }
                    finally { originalObserver(generation); }
                };
                generationObserver.SetValue(fixture.Registry, inspect);
                try { fixture.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "armory-stale-before-first-publish.sav", fixture.Session); }
                finally { generationObserver.SetValue(fixture.Registry, originalObserver); }

                Assert.AreEqual(1, observed);
                Assert.IsFalse(token.TryPublish(out _, out _));
                Assert.IsFalse(token.TryReadCurrent(out _, out _));
            }
        }

        [TestMethod]
        public void RetiredPrivateReadRevokesAtRegistryInvalidationBeforeNativeStorageObserverCleanup()
        {
            using (var fixture = BindPrivateRestoreMembers(out var first, out var alternate, electArmory: true, armoryCatalog: true))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                first.ArmoryClaims = new[] { new NativeStorageArmoryClaim(10, 100, 1, 4) };
                OpenPrivateRestoreArchive(fixture, first, alternate, CheckpointRetiredStock(fixture, first, alternate));
                var token = first.Token;
                Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(token, out _, out _));
                Assert.IsTrue(token.TryPublish(out _, out string reason), reason);
                Assert.IsTrue(token.TryReadCurrent(out var current, out reason), reason);
                Assert.AreSame(first.Detached, current);

                Assert.IsTrue(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var selected, out reason), reason);
                Assert.IsNotNull(selected);
                MarkArmoryCapacityReady(fixture);
                var armory = new NativeStorageProbe(true, 10, 100, 1, StoragePool.Armory, 43, 50);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(armory, out int available));
                Assert.AreEqual(4, available);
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
                        Assert.IsFalse(fixture.Runtime.TryReadPrivateArmoryRestore(token, out var revoked, out _));
                        Assert.IsNull(revoked);
                        Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(armory, out int unavailableCapacity));
                        Assert.AreEqual(0, unavailableCapacity);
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
