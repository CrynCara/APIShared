using System;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        private sealed class LiveArmoryFixture
        {
            internal readonly RuntimeBinding Binding;
            internal readonly PrivateRestoreMember Member, Alternate;
            internal readonly NativeStorageRuntime.PrivateArmoryCapacityOwner Owner;
            internal readonly NativeStorageProbe Probe;

            internal LiveArmoryFixture(RuntimeBinding binding, PrivateRestoreMember member, PrivateRestoreMember alternate,
                NativeStorageRuntime.PrivateArmoryCapacityOwner owner, NativeStorageProbe probe)
            {
                Binding = binding; Member = member; Alternate = alternate; Owner = owner; Probe = probe;
            }

            internal NativeStoragePrivateArmoryOccupancy.Claim Claim(int quantity) =>
                new NativeStoragePrivateArmoryOccupancy.Claim(Probe.Slot, Probe.GlobalId, Probe.PlayerId, quantity);

            internal void Expect(PrivateRestoreStock selected, int occupancy)
            {
                Assert.IsTrue(Member.Token.TryReadCurrent(out var observed, out string reason), reason);
                Assert.AreSame(selected, observed);
                Assert.IsTrue(Binding.Runtime.TryGetNativeOccupied(Probe, out int occupied));
                Assert.AreEqual(occupancy, occupied);
                Assert.IsTrue(Binding.Runtime.TryGetNativeOccupied(RetirementBuilding(11), out int granary));
                Assert.AreEqual(9, granary, "The protected Armory state must not replace another pool's stock.");
            }
        }

        // Produce the original protected pair with the existing archive writer,
        // then load it through the real typed elected owner in a new fixture.
        private static void WithLiveArmory(int nativeUsed, Action<LiveArmoryFixture> exercise)
        {
            (byte[] Native, byte[] Primary, byte[] Alternate) archive;
            using (var source = BindPrivateRestoreMembers(out var saved, out var savedAlternate, armoryCatalog: true))
            lock (source.Gate)
            using (new PrivateRestoreEngineScope(source.Gate))
                archive = CheckpointRetiredStock(source, saved, savedAlternate);

            var effects = new ArmoryStartupEffects();
            var probe = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, nativeUsed, 50);
            PrivateRestoreMember member = null, alternate = null;
            NativeStorageRuntime.PrivateArmoryCapacityOwner owner = null;
            using (var binding = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, configure: startup =>
                {
                    member = new PrivateRestoreMember(startup, "private-first", 4);
                    alternate = new PrivateRestoreMember(startup, "private-second", 12);
                    Assert.IsTrue(startup.Runtime.TryRegisterPrivateArmoryCapacity(startup.Retirement, member.Participant,
                        out owner, out string reason), reason);
                    member.ArmoryOwner = owner;
                    member.ArmoryClaims = new[] { new NativeStoragePrivateArmoryOccupancy.Claim(12, 120, 1, 4) };
                }))
            lock (binding.Gate)
            using (new PrivateRestoreEngineScope(binding.Gate))
            {
                RetirementProbes(binding, slot => slot == probe.Slot ? probe : RetirementBuilding(slot));
                OpenPrivateRestoreArchive(binding, member, alternate, archive);
                Assert.IsTrue(member.Token.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                var fixture = new LiveArmoryFixture(binding, member, alternate, owner, probe);
                fixture.Expect(member.Detached, 4);
                exercise(fixture);
            }
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementPublishesOneStateAndRetainsTokenReplay()
        {
            WithLiveArmory(45, fixture =>
            {
                var previous = fixture.Member.Detached;
                var replacement = new PrivateRestoreStock(5);
                var claims = new[] { fixture.Claim(5) };
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement, claims, out string reason), reason);
                claims[0] = fixture.Claim(1);
                fixture.Expect(replacement, 5);
                Assert.AreEqual((byte)4, previous.Quantity);
                Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, new PrivateRestoreStock(3),
                    new[] { fixture.Claim(3) }, out _), "A stale reference cannot overwrite a later state.");
                Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, replacement, replacement,
                    new[] { fixture.Claim(2) }, out _), "The consumer must publish a distinct detached state.");
                Assert.IsTrue(fixture.Member.Token.TryPublish(out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.AlreadyApplied, status);
                fixture.Expect(replacement, 5);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementRejectsInvalidChangesAndWrongToken()
        {
            WithLiveArmory(45, fixture =>
            {
                var previous = fixture.Member.Detached;
                var next = new PrivateRestoreStock(1);
                var owner = fixture.Owner;
                var token = fixture.Member.Token;
                Assert.IsFalse(owner.TryReplaceCurrent(fixture.Alternate.Token, fixture.Alternate.Detached, next,
                    new[] { fixture.Claim(1) }, out _));
                Assert.IsFalse(owner.TryReplaceCurrent(token, previous, next,
                    new[] { fixture.Claim(1), fixture.Claim(2) }, out _));
                var wrongRemoval = new NativeStoragePrivateArmoryOccupancy.Claim(fixture.Probe.Slot,
                    fixture.Probe.GlobalId + 1, fixture.Probe.PlayerId, 0);
                Assert.IsFalse(owner.TryReplaceCurrent(token, previous, next, new[] { wrongRemoval }, out _));
                var wrongIncrease = new NativeStoragePrivateArmoryOccupancy.Claim(fixture.Probe.Slot,
                    fixture.Probe.GlobalId + 1, fixture.Probe.PlayerId, 2);
                Assert.IsFalse(owner.TryReplaceCurrent(token, previous, next, new[] { wrongIncrease }, out _));
                fixture.Expect(previous, 4);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementSurvivesTheNextProtectedCheckpoint()
        {
            WithLiveArmory(45, fixture =>
            {
                var oldToken = fixture.Member.Token;
                var replacement = new PrivateRestoreStock(5);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(oldToken, fixture.Member.Detached, replacement,
                    new[] { fixture.Claim(5) }, out string reason), reason);
                fixture.Member.CaptureSelectedState = true;
                var checkpoint = CapturePrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate);
                fixture.Member.ArmoryClaims = new[] { fixture.Claim(5) };
                OpenPrivateRestoreArchive(fixture.Binding, fixture.Member, fixture.Alternate, checkpoint);
                Assert.IsFalse(oldToken.TryReadCurrent(out _, out _));
                Assert.AreNotSame(oldToken, fixture.Member.Token);
                Assert.AreEqual((byte)5, fixture.Member.Detached.Quantity);
                Assert.IsTrue(fixture.Member.Token.TryPublish(out var status, out reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                fixture.Expect(fixture.Member.Detached, 5);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementCountsCurrentPhysicalAndSharedOccupancy()
        {
            WithLiveArmory(43, fixture =>
            {
                var state = fixture.Binding.CurrentState;
                var other = new CustomGoodId("another.owner", "shared-armory-stock");
                Assert.IsTrue(state.TryRegister(other, StoragePool.Armory, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(other, 1, fixture.Probe,
                    2, 0, out var prepared, out reason), reason);
                using (prepared) prepared.Publish();
                var previous = fixture.Member.Detached;
                Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, new PrivateRestoreStock(6),
                    new[] { fixture.Claim(6) }, out _));
                fixture.Expect(previous, 6);
                var replacement = new PrivateRestoreStock(5);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement,
                    new[] { fixture.Claim(5) }, out reason), reason);
                fixture.Expect(replacement, 7);
                Assert.IsTrue(state.TryGetBalance(other, 1, out var stock));
                Assert.AreEqual(2, stock.Quantity);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementCanDrainAnOverfullRack()
        {
            WithLiveArmory(49, fixture =>
            {
                var less = new PrivateRestoreStock(2);
                var empty = new PrivateRestoreStock(0);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, fixture.Member.Detached, less,
                    new[] { fixture.Claim(2) }, out string reason), reason);
                fixture.Expect(less, 2);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, less, empty,
                    new[] { fixture.Claim(0) }, out reason), reason);
                fixture.Expect(empty, 0);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveActorOnlyReplacementPreservesClaims()
        {
            WithLiveArmory(45, fixture =>
            {
                var next = new PrivateRestoreStock(4);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, fixture.Member.Detached,
                    next, ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim>.Empty, out string reason), reason);
                fixture.Expect(next, 4);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementDoesNotOverwriteInterveningSharedStock()
        {
            WithLiveArmory(42, fixture =>
            {
                var previous = fixture.Member.Detached;
                var state = fixture.Binding.CurrentState;
                var sharedGood = new CustomGoodId("another.owner", "reentrant-armory-stock");
                Assert.IsTrue(state.TryRegister(sharedGood, StoragePool.Armory, out string reason), reason);
                bool changed = false;
                RetirementProbes(fixture.Binding, slot =>
                {
                    Assert.AreEqual(fixture.Probe.Slot, slot);
                    if (!changed)
                    {
                        changed = true;
                        Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous,
                            new PrivateRestoreStock(4), ReadOnlySpan<NativeStoragePrivateArmoryOccupancy.Claim>.Empty,
                            out _), "Nested private replacement must not reuse the pending preparation.");
                        Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(sharedGood, 1,
                            fixture.Probe, 1, 0, out var shared, out string sharedReason), sharedReason);
                        using (shared) shared.Publish();
                    }
                    return fixture.Probe;
                });
                Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, new PrivateRestoreStock(5),
                    new[] { fixture.Claim(5) }, out _));
                Assert.IsTrue(changed, "The exact tested destination must be probed.");
                fixture.Expect(previous, 5);
                Assert.IsTrue(state.TryGetBalance(sharedGood, 1, out var balance));
                Assert.AreEqual(1, balance.Quantity);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementDoesNotCrossAnUnpublishedSharedExchange()
        {
            WithLiveArmory(45, fixture =>
            {
                var previous = fixture.Member.Detached;
                var replacement = new PrivateRestoreStock(5);
                var changes = new[] { fixture.Claim(5) };
                var state = fixture.Binding.CurrentState;
                var shared = new CustomGoodId("another.owner", "pending-armory-stock");
                Assert.IsTrue(state.TryRegister(shared, StoragePool.Armory, out string reason), reason);
                var occupied = NativeStorageRuntime.ArmoryTransaction.Capture(fixture.Binding.Runtime,
                    fixture.Binding.BoundWorld, StoragePool.Armory).Occupancy;
                Assert.IsNotNull(occupied);
                var physicalPublication = state.PublicationIdentity;
                var cargoPublication = state.CargoPublicationIdentity;
                NativeStorageState.PreparedExchange pending = null;
                RetirementProbes(fixture.Binding, slot =>
                {
                    if (slot != fixture.Probe.Slot) return RetirementBuilding(slot);
                    if (pending == null)
                    {
                        Assert.AreEqual(GoodsTransactionStatus.Applied, state.PrepareExchange(shared, 1,
                            fixture.Probe, 1, 0, out pending, out string prepareReason, occupied), prepareReason);
                    }
                    return fixture.Probe;
                });
                try
                {
                    Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement,
                        changes, out _));
                    Assert.IsTrue(pending?.IsPrepared == true, "The shared exchange must still own its preparation.");
                    Assert.AreSame(physicalPublication, state.PublicationIdentity);
                    Assert.AreSame(cargoPublication, state.CargoPublicationIdentity);
                    fixture.Expect(previous, 4);
                }
                finally { pending?.Dispose(); }

                RetirementProbes(fixture.Binding, slot => slot == fixture.Probe.Slot ? fixture.Probe : RetirementBuilding(slot));
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement,
                    changes, out reason), reason);
                fixture.Expect(replacement, 5);
                Assert.AreEqual(0, state.GetOccupied(fixture.Probe.Slot, fixture.Probe.GlobalId,
                    fixture.Probe.PlayerId, StoragePool.Armory));
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementKeepsBothRacksWhenOneIncreaseWillNotFit()
        {
            WithLiveArmory(45, fixture =>
            {
                var previous = fixture.Member.Detached;
                var replacement = new PrivateRestoreStock(7);
                var second = new NativeStorageProbe(true, 70, 700, 1, StoragePool.Armory, 49, 50);
                var changes = new[] { fixture.Claim(5), new NativeStoragePrivateArmoryOccupancy.Claim(70, 700, 1, 2) };
                RetirementProbes(fixture.Binding, slot => slot == fixture.Probe.Slot ? fixture.Probe :
                    slot == second.Slot ? second : RetirementBuilding(slot));

                Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement, changes, out _));
                fixture.Expect(previous, 4);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(second, out int occupied));
                Assert.AreEqual(0, occupied);

                second = new NativeStorageProbe(true, 70, 700, 1, StoragePool.Armory, 48, 50);
                Assert.IsTrue(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, replacement,
                    changes, out string reason), reason);
                fixture.Expect(replacement, 5);
                Assert.IsTrue(fixture.Binding.Runtime.TryGetNativeOccupied(second, out occupied));
                Assert.AreEqual(2, occupied);
            });
        }

        [TestMethod]
        public void NativeStorageArmoryLiveReplacementRejectsArchiveGenerationReentry()
        {
            WithLiveArmory(45, fixture =>
            {
                var previous = fixture.Member.Detached;
                bool opened = false;
                RetirementProbes(fixture.Binding, slot =>
                {
                    Assert.AreEqual(fixture.Probe.Slot, slot);
                    if (!opened)
                    {
                        opened = true;
                        fixture.Binding.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "replacement.sav", 90);
                    }
                    return fixture.Probe;
                });
                try
                {
                    Assert.IsFalse(fixture.Owner.TryReplaceCurrent(fixture.Member.Token, previous, new PrivateRestoreStock(5),
                        new[] { fixture.Claim(5) }, out _));
                    Assert.IsTrue(opened, "The positive update must inspect the actual destination before final publication.");
                    Assert.IsFalse(fixture.Member.Token.TryReadCurrent(out var state, out _));
                    Assert.IsNull(state);
                    Assert.AreEqual((byte)4, previous.Quantity);
                }
                finally
                {
                    if (opened)
                    {
                        fixture.Binding.Registry.PrepareLoad();
                        fixture.Binding.Registry.EndLoad();
                    }
                }
            });
        }
    }
}
