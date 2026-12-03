using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using APIShared;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Internal;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        // Supply only the test-owned runtime globals. The existing public
        // created-world acknowledgment still checks the real managed gate,
        // registry, current mission, and editor origin.
        private sealed class CreatedArmoryUnityScope : IDisposable
        {
            private const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.NonPublic;
            private readonly FieldInfo registry = typeof(VersionedSaveDataRuntime).GetField("registry", StaticFields);
            private readonly FieldInfo context = typeof(UnityMainThreadDispatch).GetField("unityContext", StaticFields);
            private readonly FieldInfo thread = typeof(UnityMainThreadDispatch).GetField("unityThreadId", StaticFields);
            private readonly object oldRegistry, oldContext, oldThread;

            internal CreatedArmoryUnityScope(VersionedSaveDataRegistry testRegistry, SynchronizationContext dispatch = null)
            {
                oldRegistry = registry.GetValue(null);
                oldContext = context.GetValue(null);
                oldThread = thread.GetValue(null);
                registry.SetValue(null, testRegistry);
                context.SetValue(null, dispatch ?? new SynchronizationContext());
                thread.SetValue(null, Thread.CurrentThread.ManagedThreadId);
            }

            public void Dispose()
            {
                thread.SetValue(null, oldThread);
                context.SetValue(null, oldContext);
                registry.SetValue(null, oldRegistry);
            }
        }

        private sealed class CreatedArmoryFixture
        {
            internal readonly RuntimeBinding Binding;
            internal readonly PrivateRestoreMember Member, Alternate;
            internal readonly NativeStorageRuntime.PrivateArmoryCapacityOwner Owner;
            internal readonly NativeStorageProbe Armory = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 10, 50);

            internal CreatedArmoryFixture(RuntimeBinding binding, PrivateRestoreMember member, PrivateRestoreMember alternate,
                NativeStorageRuntime.PrivateArmoryCapacityOwner owner)
            {
                Binding = binding; Member = member; Alternate = alternate; Owner = owner;
            }

            internal NativeStorageRuntime.PrivateArmoryEditorCreated<PrivateRestoreStock> Prepare(PrivateRestoreStock empty)
            {
                var context = MissionLifecycleService.ActiveContext;
                Assert.IsTrue(CriticalSaveRuntime.TryConfirmCreatedWorld(Alternate.Participant.OwnerGuid,
                    Alternate.Participant, context, out string reason), reason);
                Assert.IsTrue(Owner.TryPrepareEditorCreated(context, empty, out var token, out reason), reason);
                Assert.IsTrue(Binding.Runtime.TryGetNativeOccupied(RetirementBuilding(11), out int occupied),
                    "Granary access binds the ordinary shared empty state before Armory publication.");
                Assert.AreEqual(0, occupied);
                return token;
            }
        }

        private const string EditorCatalogOwner = "editor.catalog.fixture";

        private static string EditorCatalogId(int index) =>
            "good-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Reuse the already-ready managed startup fixture. Actual registration
        // still owns the engine gate and publishes the real catalog.
        private static void MarkEditorCatalogReady(RuntimeBinding binding)
        {
            MarkArmoryCapacityReady(binding);
            typeof(NativeStorageRuntime).GetField("retirementOnlyStartup", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(binding.Runtime, false);
        }

        private static void WithReadyStorageRegistration(RuntimeBinding binding, Action register)
        {
            var field = typeof(ApiSharedRuntime).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic);
            var runtime = ApiSharedRuntime.ProcessInstance;
            object previous = field.GetValue(runtime);
            using (new CreatedArmoryUnityScope(binding.Registry))
            {
                try
                {
                    field.SetValue(runtime, NativeApiState.Ready);
                    register();
                }
                finally { field.SetValue(runtime, previous); }
            }
        }

        private static NativeStoredGood RegisterEditorCatalogGood(RuntimeBinding binding, int index)
        {
            Assert.IsTrue(binding.Runtime.TryRegister(EditorCatalogOwner, EditorCatalogId(index),
                NativeStoragePool.Granary, out var good, out string reason), reason);
            return good;
        }

        private static void AssertEditorCatalog(NativeStorageState state, int sharedGoods, CustomGoodId? retiredArmory = null)
        {
            var expected = new HashSet<CustomGoodId>();
            for (int index = 0; index < sharedGoods; index++)
                expected.Add(new CustomGoodId(EditorCatalogOwner, EditorCatalogId(index)));
            if (retiredArmory.HasValue) expected.Add(retiredArmory.Value);

            foreach (var entry in state.GetRegistrations(false))
            {
                Assert.IsTrue(expected.Remove(entry.Good), "Unexpected or repeated catalog identity.");
                Assert.AreEqual(retiredArmory.HasValue && retiredArmory.Value.Equals(entry.Good)
                    ? StoragePool.Armory : StoragePool.Granary, entry.Kind);
            }
            Assert.AreEqual(0, expected.Count, "A startup catalog identity was lost.");
        }

        [TestMethod]
        public void NativeStorageArmoryStartupRefusesElectionWhenOrdinaryCatalogIsFull()
        {
            var effects = new ArmoryStartupEffects();
            NativeStoredGood last = null;
            CriticalSaveParticipant participant = null;
            using (var fixture = new RuntimeBinding(true, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    MarkEditorCatalogReady(binding);
                    WithReadyStorageRegistration(binding, () =>
                    {
                        for (int index = 0; index < NativeStorageState.MaximumGoods; index++)
                            last = RegisterEditorCatalogGood(binding, index);
                    });
                    participant = new PrivateRestoreMember(binding, "full-editor-catalog", 0).Participant;
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, participant,
                        out var owner, out string reason));
                    Assert.IsNull(owner);
                    StringAssert.Contains(reason, "catalog");
                    Assert.AreEqual(0, effects.NativeInstalls);
                    Assert.AreEqual(0, effects.TickRegistrations);
                    Assert.AreEqual(0, effects.Demand.Count);
                }))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            using (new CreatedArmoryUnityScope(fixture.Registry))
            {
                Assert.IsTrue(CriticalSaveRuntime.TryConfirmCreatedWorld(participant.OwnerGuid, participant,
                    MissionLifecycleService.ActiveContext, out string reason), reason);
                Assert.IsTrue(fixture.Runtime.TryGetStock(last.Key, 1, out _, out reason), reason);
                Assert.AreEqual(NativeStorageState.MaximumGoods, fixture.CurrentState.GetRegistrations().Length);
                AssertEditorCatalog(fixture.CurrentState, NativeStorageState.MaximumGoods);
            }
        }

        private static void WithCreatedArmory(bool editorCreated, bool managedReady,
            Action<CreatedArmoryFixture> exercise, int sharedGoods = 0)
        {
            var effects = new ArmoryStartupEffects();
            PrivateRestoreMember first = null, other = null;
            NativeStorageRuntime.PrivateArmoryCapacityOwner owner = null;
            using (var binding = new RuntimeBinding(editorCreated, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, markManagedReady: managedReady,
                configure: runtime =>
                {
                    if (sharedGoods != 0)
                    {
                        MarkEditorCatalogReady(runtime);
                        WithReadyStorageRegistration(runtime, () =>
                        {
                            for (int index = 0; index < sharedGoods - 1; index++)
                                RegisterEditorCatalogGood(runtime, index);
                        });
                    }
                    first = new PrivateRestoreMember(runtime, "created-primary", 0);
                    other = new PrivateRestoreMember(runtime, "created-alternate", 0);
                    Assert.IsTrue(runtime.Runtime.TryRegisterPrivateArmoryCapacity(runtime.Retirement, first.Participant,
                        out owner, out string reason), reason);
                    first.ArmoryOwner = owner;
                    first.ArmoryClaims = Array.Empty<NativeStorageArmoryClaim>();
                    if (sharedGoods != 0)
                        WithReadyStorageRegistration(runtime, () =>
                        {
                            RegisterEditorCatalogGood(runtime, sharedGoods - 1);
                            Assert.IsFalse(runtime.Runtime.TryRegister(EditorCatalogOwner, EditorCatalogId(sharedGoods),
                                NativeStoragePool.Granary, out var refused, out string refusal));
                            Assert.IsNull(refused);
                            StringAssert.Contains(refusal, "catalog");
                        });
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            using (new CreatedArmoryUnityScope(binding.Registry))
            {
                exercise(new CreatedArmoryFixture(binding, first, other, owner));
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(NativeStorageState.MaximumGoods - 1)]
        public void NativeStorageArmoryEditorCreatedStateReopensItsFirstProtectedCheckpoint(int sharedGoods)
        {
            WithCreatedArmory(true, false, fixture =>
            {
                var initial = new PrivateRestoreStock(0);
                var created = fixture.Prepare(initial);
                Assert.IsFalse(created.TryPublish(out _, out _));
                Assert.IsFalse(created.TryReadCurrent(out _, out _));
                Assert.IsFalse(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out _));

                fixture.Binding.Ready();
                Assert.IsTrue(created.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(created.TryReadCurrent(out var observed, out reason), reason);
                Assert.AreSame(initial, observed);
                Assert.IsTrue(created.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out int occupied));
                Assert.AreEqual(0, occupied);
                Assert.IsTrue(fixture.Binding.CurrentState.TryValidateRetiredTarget(fixture.Binding.Good, out reason), reason);
                Assert.AreEqual(0, fixture.Binding.CurrentState.RowCount);
                AssertEditorCatalog(fixture.Binding.CurrentState, sharedGoods, fixture.Binding.Good);

                fixture.Member.CreatedToken = created;
                fixture.Member.CaptureSelectedState = true;
                var archive = CapturePrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate);
                var native = VersionedSaveRecordCodec.Decode(archive.Native, 3);
                Assert.AreEqual(VersionedSaveRecordCodec.DecodeStatus.Valid, native.Status);
                Assert.IsTrue(native.Entries.TryGet("ledger", out byte[] ledger));
                Assert.IsTrue(native.Entries.TryGet("stores", out byte[] stores));
                Assert.IsTrue(NativeStorageState.TryRestore(Array.Empty<NativeStorageGoodRegistration>(), ledger, stores,
                    out var exactNative, out reason), reason);
                Assert.IsTrue(exactNative.TryValidateRetiredTarget(fixture.Binding.Good, out reason), reason);
                Assert.AreEqual(0, exactNative.RowCount);
                AssertEditorCatalog(exactNative, sharedGoods, fixture.Binding.Good);

                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, archive);
                Assert.IsFalse(created.TryReadCurrent(out _, out _));
                Assert.IsFalse(created.TryPublish(out _, out _));
                Assert.IsTrue(fixture.Member.Token.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(fixture.Member.Token.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)0, reopened.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out occupied));
                Assert.AreEqual(0, occupied);
                AssertEditorCatalog(fixture.Binding.CurrentState, sharedGoods, fixture.Binding.Good);
            }, sharedGoods);
        }

        [TestMethod]
        public void NativeStorageArmoryEditorCreatedAuthorityRefusesAnArchivedWorld()
        {
            WithCreatedArmory(false, true, fixture =>
            {
                Assert.IsFalse(fixture.Owner.TryPrepareEditorCreated(MissionLifecycleService.ActiveContext,
                    new PrivateRestoreStock(0), out var created, out _));
                Assert.IsNull(created);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryEditorCreatedAuthorityExpiresAtTheNextArchiveGeneration()
        {
            WithCreatedArmory(true, true, fixture =>
            {
                var created = fixture.Prepare(new PrivateRestoreStock(0));
                var registry = fixture.Binding.Registry;
                registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "replacement.sav", 75);
                try
                {
                    Assert.IsFalse(created.TryPublish(out _, out _));
                    Assert.IsFalse(created.TryReadCurrent(out var observed, out _));
                    Assert.IsNull(observed);
                }
                finally
                {
                    registry.PrepareLoad();
                    registry.EndLoad();
                }
            });
        }
    }
}
