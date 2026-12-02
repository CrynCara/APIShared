using System;
using APIShared.Economy;
using APIShared.Goods;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        private static NativeStorageArmoryClaim ClaimFor(NativeStorageProbe armory, int quantity) =>
            new NativeStorageArmoryClaim(armory.Slot, armory.GlobalId, armory.PlayerId, quantity);

        [TestMethod]
        public void NativeStorageArmoryEditorCreatedLiveUpdateSurvivesFirstProtectedReopen()
        {
            WithCreatedArmory(true, false, fixture =>
            {
                var initial = new PrivateRestoreStock(0);
                var first = new PrivateRestoreStock(4);
                var created = fixture.Prepare(initial);
                var armory = fixture.Armory;
                var claims = new[] { ClaimFor(armory, 4) };
                Assert.IsFalse(created.TryReplaceCurrent(initial, first, claims, out _),
                    "A prepared editor token has no publication authority.");

                fixture.Binding.Ready();
                Assert.IsTrue(created.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                RetirementProbes(fixture.Binding, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                Assert.IsTrue(created.TryReplaceCurrent(initial, first, claims, out reason), reason);
                claims[0] = ClaimFor(armory, 1);
                Assert.IsTrue(created.TryPublish(out status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                Assert.IsTrue(created.TryReadCurrent(out var accepted, out reason), reason);
                Assert.AreSame(first, accepted);
                Assert.AreEqual((byte)0, initial.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(armory, out int occupied));
                Assert.AreEqual(4, occupied);

                fixture.Member.CreatedToken = created;
                fixture.Member.CaptureSelectedState = true;
                var archive = CapturePrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate);
                fixture.Member.ArmoryClaims = new[] { ClaimFor(armory, 4) };
                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, archive);
                Assert.IsFalse(created.TryReadCurrent(out _, out _));
                Assert.IsFalse(created.TryReplaceCurrent(first, new PrivateRestoreStock(0),
                    new[] { ClaimFor(armory, 0) }, out _));
                Assert.IsTrue(fixture.Member.Token.TryPublish(out status, out reason), reason);
                Assert.IsTrue(fixture.Member.Token.TryReadCurrent(out var reopened, out reason), reason);
                Assert.AreEqual((byte)4, reopened.Quantity);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(armory, out occupied));
                Assert.AreEqual(4, occupied);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryEditorCreatedLiveUpdateRefusesOverfillAndStaleState()
        {
            WithCreatedArmory(true, true, fixture =>
            {
                var initial = new PrivateRestoreStock(0);
                var accepted = new PrivateRestoreStock(1);
                var denied = new PrivateRestoreStock(2);
                var created = fixture.Prepare(initial);
                var armory = fixture.Armory;
                Assert.IsTrue(created.TryPublish(out _, out string reason), reason);
                var nearlyFull = new NativeStorageProbe(true, armory.Slot, armory.GlobalId, armory.PlayerId,
                    StoragePool.Armory, 49, 50);
                RetirementProbes(fixture.Binding, slot => slot == armory.Slot ? nearlyFull : RetirementBuilding(slot));
                Assert.IsFalse(created.TryReplaceCurrent(initial, denied, new[] { ClaimFor(armory, 2) }, out _));
                Assert.IsTrue(created.TryReadCurrent(out var unchanged, out reason), reason);
                Assert.AreSame(initial, unchanged);
                Assert.IsTrue(created.TryReplaceCurrent(initial, accepted, new[] { ClaimFor(armory, 1) }, out reason), reason);
                Assert.IsFalse(created.TryReplaceCurrent(initial, denied,
                    ReadOnlySpan<NativeStorageArmoryClaim>.Empty, out _));
                Assert.IsTrue(created.TryReadCurrent(out var current, out reason), reason);
                Assert.AreSame(accepted, current);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(nearlyFull, out int occupied));
                Assert.AreEqual(1, occupied);
            });
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void NativeStorageArmoryEditorCreatedLiveUpdateRechecksBothOriginIdentities(bool revokeConsumer)
        {
            WithCreatedArmory(true, true, fixture =>
            {
                var initial = new PrivateRestoreStock(0);
                var created = fixture.Prepare(initial);
                var armory = fixture.Armory;
                Assert.IsTrue(created.TryPublish(out _, out string reason), reason);
                var registry = fixture.Binding.Registry;
                long currentGeneration = registry.CurrentGeneration;
                var revokedSource = revokeConsumer ? fixture.Member.Participant.PreparedSource : fixture.Owner.NativeSource;
                bool changed = false;
                RetirementProbes(fixture.Binding, slot =>
                {
                    Assert.AreEqual(armory.Slot, slot);
                    if (!changed)
                    {
                        changed = true;
                        // Drive the real registry invalidation under the controlled
                        // probe. A stale origin must fail even in the same generation.
                        Assert.IsTrue(registry.TryAuthorizeCriticalCreatedWorld(revokedSource, new object(),
                            fixture.Binding.Session + 1, out string sourceReason), sourceReason);
                    }
                    return armory;
                });
                Assert.IsFalse(created.TryReplaceCurrent(initial, new PrivateRestoreStock(1),
                    new[] { ClaimFor(armory, 1) }, out _));
                Assert.IsTrue(changed);
                Assert.AreEqual(currentGeneration, registry.CurrentGeneration);
                Assert.IsFalse(created.TryReadCurrent(out var invalid, out _));
                Assert.IsNull(invalid);
                Assert.IsFalse(created.TryPublish(out _, out _));
                Assert.IsFalse(fixture.Binding.Runtime.TryGetNativeOccupied(armory, out _));
            });
        }
    }
}
