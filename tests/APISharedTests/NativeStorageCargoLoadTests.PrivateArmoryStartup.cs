using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using APIShared.Economy;
using APIShared.Goods;
using APIShared.Savegames;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    public sealed partial class NativeStorageCargoLoadTests
    {
        // Only the initialized-Unity check and permanent native/tick leaves
        // are substituted. Promotion calls the runtime and registry entrypoints.
        private sealed class ArmoryStartupEffects
        {
            internal bool InitializedUnity = true;
            internal int NativeInstalls;
            internal int TickRegistrations;
            internal Func<bool> NativeOutcome;
            internal Action DuringTickRegistration;
            internal bool TickAvailable = true;
            internal Action<int> RegisteredTick;
            internal readonly List<bool> Demand = new List<bool>();

            internal NativeStorageRuntime Create(Func<bool> checkpointAvailable) =>
                new NativeStorageRuntime(Demand.Add, checkpointAvailable, () => InitializedUnity,
                    InstallNativeCapacity, RegisterTick);

            private bool InstallNativeCapacity(out string reason)
            {
                NativeInstalls++;
                bool available = NativeOutcome?.Invoke() ?? true;
                reason = available ? string.Empty : "Controlled capacity installation refusal.";
                return available;
            }

            private bool RegisterTick(Action<int> tick, out string reason)
            {
                TickRegistrations++;
                DuringTickRegistration?.Invoke();
                if (!TickAvailable)
                {
                    reason = "Controlled tick registration refusal.";
                    return false;
                }
                Assert.IsNull(RegisteredTick, "The shared tick may be accepted only once.");
                RegisteredTick = tick;
                reason = string.Empty;
                return true;
            }
        }

        [TestMethod]
        public void NativeStorageArmoryStartupPromotesOnceAndBindsExactAbsentArchive()
        {
            var effects = new ArmoryStartupEffects();
            NativeStorageRuntime.PrivateArmoryCapacityOwner owner = null;
            PrivateRestoreMember primary = null;
            using (var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    primary = new PrivateRestoreMember(binding, "startup-private", 0);
                    var alternative = new PrivateRestoreMember(binding, "startup-competing", 0);
                    Assert.IsTrue(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary.Participant,
                        out owner, out string reason), reason);
                    Assert.AreSame(binding.Retirement, owner.Retirement);
                    Assert.AreSame(primary.Participant, owner.Participant);
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, alternative.Participant,
                        out var competitor, out _));
                    Assert.IsNull(competitor);
                    Assert.IsFalse(owner.TryPublishArchivedAbsence(out _),
                        "Process startup alone has no exact archived world or engine-held publication.");
                    Assert.IsNotNull(effects.RegisteredTick);
                    effects.RegisteredTick(0);
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(1, effects.TickRegistrations);
                    CollectionAssert.AreEqual(new[] { true }, effects.Demand);
                }))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                // A verified NoRecord through the elected binding certifies the
                // legacy archive. The same startup capability must remain valid.
                var probe = new NativeStorageProbe(true, 20, 300, 1, StoragePool.Armory, 10, 50);
                Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(probe, out _));
                Assert.IsTrue(owner.TryPublishArchivedAbsence(out string reason), reason);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(probe, out int occupied));
                Assert.AreEqual(0, occupied);
            }
        }

        [TestMethod]
        [DataRow(true, 4)]
        [DataRow(false, 0)]
        [DataRow(false, 4)]
        public void NativeStorageArmoryStartupUsesBoundTypedRestoreBeforeCapacityBecomesVisible(bool armoryCatalog, int quantity)
        {
            (byte[] Native, byte[] Primary, byte[] Alternate) archive;
            using (var original = BindPrivateRestoreMembers(out var saved, out var savedAlternate, armoryCatalog: armoryCatalog))
            lock (original.Gate)
            using (new PrivateRestoreEngineScope(original.Gate))
            {
                archive = CheckpointRetiredStock(original, saved, savedAlternate);
            }

            var effects = new ArmoryStartupEffects();
            PrivateRestoreMember primary = null, alternate = null;
            using (var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    primary = new PrivateRestoreMember(binding, "private-first", 4);
                    alternate = new PrivateRestoreMember(binding, "private-second", 12);
                    Assert.IsTrue(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary.Participant,
                        out var owner, out string reason), reason);
                    primary.ArmoryOwner = owner;
                    primary.ArmoryClaims = quantity == 0
                        ? Array.Empty<NativeStoragePrivateArmoryOccupancy.Claim>()
                        : new[] { new NativeStoragePrivateArmoryOccupancy.Claim(12, 120, 1, quantity) };
                }))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                var armory = new NativeStorageProbe(true, 12, 120, 1, StoragePool.Armory, 45, 50);
                var granary = RetirementBuilding(11);
                RetirementProbes(fixture, slot => slot == armory.Slot ? armory : RetirementBuilding(slot));
                OpenPrivateRestoreArchive(fixture, primary, alternate, archive, primaryExpected: armoryCatalog);
                Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(armory, out _));
                Assert.IsFalse(alternate.Token.TryPublish(out _, out _));
                if (!armoryCatalog)
                {
                    Assert.IsNull(primary.Token);
                    StringAssert.Contains(primary.StageFailure, "different storage pool");
                    Assert.IsFalse(primary.ArmoryOwner.TryPublishArchivedAbsence(out _),
                        "A present but refused typed record cannot certify archive absence.");
                    Assert.IsFalse(fixture.Runtime.TryGetNativeOccupied(armory, out _));
                    return;
                }
                Assert.IsTrue(primary.Token.TryPublish(out var status, out string reason), reason);
                Assert.AreEqual(GoodsTransactionStatus.Applied, status);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(armory, out int occupied));
                Assert.AreEqual(quantity, occupied);
                Assert.IsTrue(fixture.Runtime.TryGetNativeOccupied(granary, out int foreign));
                Assert.AreEqual(9, foreign);
                Assert.AreEqual(1, effects.NativeInstalls);
                Assert.AreEqual(1, effects.TickRegistrations);
            }
        }

        [TestMethod]
        public void NativeStorageArmoryStartupRefusesMismatchedAuthorityBeforePreparation()
        {
            var effects = new ArmoryStartupEffects();
            using (new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    var primary = new PrivateRestoreMember(binding, "startup-authority", 0).Participant;
                    var alternate = new PrivateRestoreMember(binding, "startup-alternate", 0).Participant;
                    var forgedRetirement = new NativeStorageRetirement(binding.Runtime, binding.Good);
                    var mismatchedParticipant = new CriticalSaveParticipant(primary.PreparedSource, primary.CriticalSource,
                        alternate.Handle, true);

                    effects.InitializedUnity = false;
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary,
                        out var wrongThread, out _));
                    effects.InitializedUnity = true;
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(forgedRetirement, primary,
                        out var wrongRetirement, out _));
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, mismatchedParticipant,
                        out var wrongParticipant, out _));
                    lock (binding.Gate)
                        Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary, out _, out _));
                    Assert.IsNull(wrongThread);
                    Assert.IsNull(wrongRetirement);
                    Assert.IsNull(wrongParticipant);
                    Assert.AreEqual(0, effects.NativeInstalls);
                    Assert.AreEqual(0, effects.TickRegistrations);
                    Assert.AreEqual(0, effects.Demand.Count);
                }))
            {
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void NativeStorageArmoryStartupRefusalPreservesRetirementAndCheckpoint(int failureStage)
        {
            var effects = new ArmoryStartupEffects();
            PrivateRestoreMember primary = null, alternate = null;
            effects.NativeOutcome = () => failureStage != 0;
            effects.TickAvailable = failureStage != 1;
            using (var fixture = new RuntimeBinding(false, false, protectedStorage: true, activate: false,
                retirementOnly: true, checkpointAvailable: true, armoryStartup: effects,
                seedStock: (state, good) =>
                {
                    RetirementStock(state, good, 10, 4);
                    Assert.IsTrue(state.TryRegister(PrivateRestoreForeignGood, StoragePool.Granary, out string reason), reason);
                    RetirementStock(state, PrivateRestoreForeignGood, 11, 9);
                },
                configure: binding =>
                {
                    primary = new PrivateRestoreMember(binding, "startup-failed", 4);
                    alternate = new PrivateRestoreMember(binding, "startup-other", 12);
                    if (failureStage == 2)
                    {
                        // A genuine registry load wins while the new permanent
                        // operations are being prepared, before election publishes.
                        effects.DuringTickRegistration = () =>
                        {
                            binding.Registry.BeginLoad(VersionedSaveLoadSource.SaveGame, "concurrent.sav", 99);
                            binding.Registry.PrepareLoad();
                            binding.Registry.EndLoad();
                        };
                    }
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary.Participant,
                        out var owner, out _));
                    Assert.IsNull(owner);
                    Assert.AreEqual(0, effects.Demand.Count);
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(failureStage == 0 ? 0 : 1, effects.TickRegistrations);
                    effects.RegisteredTick?.Invoke(0);
                    Assert.AreEqual(0, effects.Demand.Count, "An accepted permanent callback stays dormant after refusal.");
                }))
            lock (fixture.Gate)
            using (new PrivateRestoreEngineScope(fixture.Gate))
            {
                Assert.IsFalse(fixture.Runtime.IsCurrentWorldReady);
                Assert.IsFalse(fixture.Runtime.TryPublishEmptyPrivateArmoryCapacity(out _));
                CheckpointRetiredStock(fixture, primary, alternate);
                Assert.AreEqual(0, effects.Demand.Count);
            }
        }

        [TestMethod]
        public void NativeStorageArmoryStartupRetriesTickWithoutReinstallingCapacity()
        {
            var effects = new ArmoryStartupEffects { TickAvailable = false };
            using (new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    var participant = new PrivateRestoreMember(binding, "startup-retry", 0).Participant;
                    Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, participant,
                        out var refused, out string reason));
                    Assert.IsNull(refused);
                    StringAssert.Contains(reason, "tick registration refusal");
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(1, effects.TickRegistrations);
                    Assert.IsNull(effects.RegisteredTick);
                    Assert.AreEqual(0, effects.Demand.Count);

                    effects.TickAvailable = true;
                    Assert.IsTrue(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, participant,
                        out var owner, out reason), reason);
                    Assert.IsNotNull(owner);
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(2, effects.TickRegistrations);
                    Assert.IsNotNull(effects.RegisteredTick);
                    CollectionAssert.AreEqual(new[] { true }, effects.Demand);
                }))
            {
            }
        }

        [TestMethod]
        public void NativeStorageArmoryStartupCannotReenterOrDuplicatePermanentPreparation()
        {
            var effects = new ArmoryStartupEffects();
            using (new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    var primary = new PrivateRestoreMember(binding, "startup-reentry", 0).Participant;
                    effects.NativeOutcome = () =>
                    {
                        Assert.IsFalse(Monitor.IsEntered(binding.Gate));
                        Assert.IsFalse(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary,
                            out var reentered, out _));
                        Assert.IsNull(reentered);
                        return true;
                    };
                    effects.DuringTickRegistration = () => Assert.IsFalse(Monitor.IsEntered(binding.Gate));
                    Assert.IsTrue(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary,
                        out var owner, out string reason), reason);
                    Assert.IsNotNull(owner);
                    Assert.AreEqual(1, effects.NativeInstalls);
                    Assert.AreEqual(1, effects.TickRegistrations);
                    CollectionAssert.AreEqual(new[] { true }, effects.Demand);
                }))
            {
            }
        }

        [TestMethod]
        public void NativeStorageArmoryStartupReusesAlreadyReadyCapacity()
        {
            var effects = new ArmoryStartupEffects();
            using (new RuntimeBinding(false, false, protectedStorage: true, activate: false, retirementOnly: true,
                checkpointAvailable: true, armoryStartup: effects, configure: binding =>
                {
                    var primary = new PrivateRestoreMember(binding, "startup-existing", 0).Participant;
                    // Represent an already completed ordinary native startup.
                    // Native installation itself is outside this managed fixture.
                    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(NativeStorageRuntime).GetField("ready", fields).SetValue(binding.Runtime, true);
                    typeof(NativeStorageRuntime).GetField("retirementOnlyStartup", fields).SetValue(binding.Runtime, false);
                    Assert.IsTrue(binding.Runtime.TryRegisterPrivateArmoryCapacity(binding.Retirement, primary,
                        out var owner, out string reason), reason);
                    Assert.IsNotNull(owner);
                    Assert.AreEqual(0, effects.NativeInstalls);
                    Assert.AreEqual(0, effects.TickRegistrations);
                    CollectionAssert.AreEqual(new[] { true }, effects.Demand);
                }))
            {
            }
        }
    }
}
