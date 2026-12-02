using System;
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

            internal CreatedArmoryUnityScope(VersionedSaveDataRegistry testRegistry)
            {
                oldRegistry = registry.GetValue(null);
                oldContext = context.GetValue(null);
                oldThread = thread.GetValue(null);
                registry.SetValue(null, testRegistry);
                context.SetValue(null, new SynchronizationContext());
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

        private static void WithCreatedArmory(bool editorCreated, bool managedReady, Action<CreatedArmoryFixture> exercise)
        {
            var effects = new ArmoryStartupEffects();
            PrivateRestoreMember first = null, other = null;
            NativeStorageRuntime.PrivateArmoryCapacityOwner owner = null;
            using (var binding = new RuntimeBinding(editorCreated, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, markManagedReady: managedReady,
                configure: runtime =>
                {
                    first = new PrivateRestoreMember(runtime, "created-primary", 0);
                    other = new PrivateRestoreMember(runtime, "created-alternate", 0);
                    Assert.IsTrue(runtime.Runtime.TryRegisterPrivateArmoryCapacity(runtime.Retirement, first.Participant,
                        out owner, out string reason), reason);
                    first.ArmoryOwner = owner;
                    first.ArmoryClaims = Array.Empty<NativeStorageArmoryClaim>();
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            using (new CreatedArmoryUnityScope(binding.Registry))
            {
                exercise(new CreatedArmoryFixture(binding, first, other, owner));
            }
        }

        [TestMethod]
        public void NativeStorageArmoryEditorCreatedStateReopensItsFirstProtectedCheckpoint()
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

                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, archive);
                Assert.IsFalse(created.TryReadCurrent(out _, out _));
                Assert.IsFalse(created.TryPublish(out _, out _));
                Assert.IsTrue(fixture.Member.Token.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(fixture.Member.Token.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)0, reopened.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(fixture.Armory, out occupied));
                Assert.AreEqual(0, occupied);
            });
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
