using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Tests
{
    [TestClass]
    public unsafe class StableHorseAccessTests
    {
        [TestMethod]
        public void CountAndSelectionUseOwnLiveStablesAndFullyEmptySlots()
        {
            GameBuilding first = Stable(100, 1, 3);
            first.r_UsedHorses = 1;
            first.r_UsedHorse1GlobalId = 999;
            GameBuilding second = Stable(200, 1, 1);
            GameBuilding foreign = Stable(300, 2, 4);
            var world = new World();
            world.Buildings.Add(20, (IntPtr)(&second));
            world.Buildings.Add(10, (IntPtr)(&first));
            world.Buildings.Add(30, (IntPtr)(&foreign));
            var horses = new StableHorseAccess(world);

            Assert.AreEqual(3, horses.CountAvailable(1));
            IReadOnlyList<StableHorseSlot> slots = horses.FindAvailable(1, 3);
            Assert.AreEqual(3, slots.Count);
            Assert.AreEqual(1, slots[0].Slot);
            Assert.AreEqual(2, slots[1].Slot);
            Assert.AreEqual(20, slots[2].StableId);
            Assert.AreEqual(0, slots[2].Slot);
            Assert.AreEqual(10, horses.FindAvailable(1, 1)[0].StableId);

            first.r_AliveState = default;
            Assert.AreEqual(1, horses.CountAvailable(1));
        }

        [TestMethod]
        public void ExistingLinkCannotBeOverwrittenThenExactReleaseCanUndoReservation()
        {
            GameBuilding stable = Stable(100, 1, 2);
            GameUnit swordsman = Unit(0x80000001);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            world.Units.Add(5, (IntPtr)(&swordsman));
            var horses = new StableHorseAccess(world);
            var slots = horses.FindAvailable(1, 2);

            Assert.IsTrue(horses.TryReserve(slots[0], 5, swordsman.r_GlobalId));
            Assert.IsFalse(horses.TryReserve(slots[1], 5, swordsman.r_GlobalId));
            Assert.IsTrue(horses.Matches(slots[0], 5, swordsman.r_GlobalId));
            Assert.AreEqual(0u, stable.r_UsedHorse2GlobalId);
            Assert.AreEqual(2, (int)stable.r_TotalHorses);

            Assert.IsFalse(horses.TryRelease(slots[0], 5, 1));
            Assert.IsTrue(horses.TryRelease(slots[0], 5, swordsman.r_GlobalId));
            Assert.AreEqual(0, (int)swordsman.r_LinkedStableBuildingId);
            Assert.AreEqual(2, (int)stable.r_TotalHorses);
        }

        [TestMethod]
        public void TransferAndFailedTargetWriteRestoreTheSourceWithoutChangingHorseStock()
        {
            GameBuilding stable = Stable(100, 1, 2);
            GameUnit source = Unit(11);
            GameUnit target = Unit(22);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            world.Units.Add(1, (IntPtr)(&source));
            world.Units.Add(2, (IntPtr)(&target));
            var horses = new StableHorseAccess(world);
            var slot = horses.FindAvailable(1, 1)[0];
            Assert.IsTrue(horses.TryReserve(slot, 1, 11));
            stable.r_UsedHorses = 1;
            stable.r_HorseRechargeTimer = 73;

            world.FailNextLinkAfterWrite = true;
            Assert.ThrowsExactly<InvalidOperationException>(() => horses.TryTransfer(slot, 1, 11, 2, 22));
            Assert.IsTrue(horses.Matches(slot, 1, 11));
            Assert.AreEqual(0u, target.r_LinkedStableGlobalId);

            Assert.IsTrue(horses.TryTransfer(slot, 1, 11, 2, 22));
            Assert.IsTrue(horses.Matches(slot, 2, 22));
            Assert.AreEqual(0u, source.r_LinkedStableGlobalId);
            Assert.IsTrue(horses.TryTransfer(slot, 2, 22, 1, 11));
            Assert.IsTrue(horses.Matches(slot, 1, 11));
            Assert.AreEqual(2, (int)stable.r_TotalHorses);
            Assert.AreEqual(1, (int)stable.r_UsedHorses);
            Assert.AreEqual(73, (int)stable.r_HorseRechargeTimer);
        }

        [TestMethod]
        public void ConsumptionAndRollbackPreserveVanillasCountersIncludingStaleUsed()
        {
            var units = stackalloc GameUnit[4];
            GameBuilding stable = Stable(100, 1, 4);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            var horses = new StableHorseAccess(world);
            var slots = horses.FindAvailable(1, 4);
            for (int index = 0; index < 4; index++)
            {
                units[index] = Unit((uint)(10 + index));
                world.Units.Add(index + 1, (IntPtr)(units + index));
                Assert.IsTrue(horses.TryReserve(slots[index], index + 1, units[index].r_GlobalId));
            }

            stable.r_UsedHorses = 4;
            stable.r_HorseRechargeTimer = 73;
            Assert.IsTrue(horses.TryConsume(slots[0], 1, 10, false, true, out var instant));
            Assert.AreEqual(4, (int)stable.r_TotalHorses);
            Assert.IsTrue(horses.TryRollback(instant));
            Assert.IsTrue(horses.Matches(slots[0], 1, 10));

            world.FailNextUnlinkAfterWrite = true;
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                horses.TryConsume(slots[0], 1, 10, true, false, out _));
            Assert.IsTrue(horses.Matches(slots[0], 1, 10));
            Assert.AreEqual(4, (int)stable.r_TotalHorses);

            for (int index = 0; index < 4; index++)
            {
                Assert.IsTrue(horses.TryConsume(slots[index], index + 1, units[index].r_GlobalId, true, true, out _));
                Assert.AreEqual(3 - index, (int)stable.r_TotalHorses);
                Assert.AreEqual(4, (int)stable.r_UsedHorses);
                Assert.AreEqual(73, (int)stable.r_HorseRechargeTimer);
            }
        }

        [TestMethod]
        public void InconsistentLinksAndReusedIdsFailClosed()
        {
            GameBuilding stable = Stable(100, 1, 2);
            GameBuilding foreign = Stable(200, 2, 2);
            GameUnit unit = Unit(11);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            world.Buildings.Add(20, (IntPtr)(&foreign));
            world.Units.Add(1, (IntPtr)(&unit));
            var horses = new StableHorseAccess(world);
            var slot = horses.FindAvailable(1, 1)[0];

            Assert.AreEqual(StableHorseLinkStatus.NoLink, horses.FindLink(1, 11, 0, out _));
            Assert.IsTrue(horses.TryReserve(slot, 1, 11));
            foreign.r_UsedHorse1UnitId = 1;
            Assert.AreEqual(StableHorseLinkStatus.Inconsistent, horses.FindLink(1, 11, 0, out _));
            Assert.AreEqual(StableHorseLinkStatus.Linked, horses.FindLink(1, 11, 1, out _));
            Assert.AreEqual(StableHorseLinkStatus.Inconsistent, horses.FindLink(1, 11, 2, out _));

            stable.r_UsedHorse2UnitId = 2;
            Assert.IsFalse(horses.TryConsume(slot, 1, 11, true, false, out _));
            stable.r_UsedHorse2UnitId = 0;
            Assert.IsTrue(horses.TryConsume(slot, 1, 11, true, true, out var receipt));
            unit.r_GlobalId++;
            Assert.IsFalse(horses.TryRollback(receipt));
            Assert.IsFalse(horses.TryReserve(slot, 1, 11));
            unit.r_GlobalId--;
            stable.r_GlobalId++;
            Assert.IsFalse(horses.TryRollback(receipt));
            Assert.IsFalse(horses.TryReserve(slot, 1, 11));
            Assert.AreEqual(1, (int)stable.r_TotalHorses);
        }

        [TestMethod]
        public void SameCountButDifferentReservationsPreventRollback()
        {
            GameBuilding stable = Stable(100, 1, 3);
            GameUnit first = Unit(11);
            GameUnit second = Unit(22);
            GameUnit replacement = Unit(33);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            world.Units.Add(1, (IntPtr)(&first));
            world.Units.Add(2, (IntPtr)(&second));
            world.Units.Add(3, (IntPtr)(&replacement));
            var horses = new StableHorseAccess(world);
            var slots = horses.FindAvailable(1, 2);
            Assert.IsTrue(horses.TryReserve(slots[0], 1, 11));
            Assert.IsTrue(horses.TryReserve(slots[1], 2, 22));
            Assert.IsTrue(horses.TryConsume(slots[0], 1, 11, true, true, out var receipt));
            Assert.IsTrue(horses.TryTransfer(slots[1], 2, 22, 3, 33));

            Assert.IsFalse(horses.TryRollback(receipt));
            Assert.AreEqual(2, (int)stable.r_TotalHorses);
            Assert.IsTrue(horses.Matches(slots[1], 3, 33));
            Assert.AreEqual(0u, first.r_LinkedStableGlobalId);
        }

        [TestMethod]
        public void FailedReserveIsUndoneAndOwnershipChangePreservesTheExistingPair()
        {
            GameBuilding stable = Stable(100, 1, 2);
            GameUnit unit = Unit(11);
            var world = new World();
            world.Buildings.Add(10, (IntPtr)(&stable));
            world.Units.Add(1, (IntPtr)(&unit));
            var horses = new StableHorseAccess(world);
            var slot = horses.FindAvailable(1, 1)[0];

            world.FailNextLinkAfterWrite = true;
            Assert.ThrowsExactly<InvalidOperationException>(() => horses.TryReserve(slot, 1, 11));
            Assert.AreEqual(0u, unit.r_LinkedStableGlobalId);
            Assert.AreEqual(0u, stable.r_UsedHorse1GlobalId);
            Assert.IsTrue(horses.TryReserve(slot, 1, 11));

            stable.r_PlayerIdOwner = 2;
            Assert.IsFalse(horses.TryRelease(slot, 1, 11));
            Assert.AreEqual(100u, unit.r_LinkedStableGlobalId);
            Assert.AreEqual(11u, stable.r_UsedHorse1GlobalId);
        }

        private static GameBuilding Stable(uint globalId, ushort owner, byte stock) => new GameBuilding
        {
            r_GlobalId = globalId,
            r_PlayerIdOwner = owner,
            r_BuildingType = eStructs.STRUCT_STABLES,
            r_AliveState = AliveState.IsAlive,
            r_TotalHorses = stock
        };

        private static GameUnit Unit(uint globalId) => new GameUnit { r_GlobalId = globalId };

        private sealed class World : StableHorseAccess.IStableHorseWorld
        {
            public readonly Dictionary<int, IntPtr> Buildings = new Dictionary<int, IntPtr>();
            public readonly Dictionary<int, IntPtr> Units = new Dictionary<int, IntPtr>();
            public bool FailNextLinkAfterWrite;
            public bool FailNextUnlinkAfterWrite;

            public void GetStables(List<int> destination, int playerId) => destination.AddRange(Buildings.Keys);

            public GameBuilding* GetBuilding(int id) =>
                Buildings.TryGetValue(id, out IntPtr pointer) ? (GameBuilding*)pointer : null;

            public GameUnit* GetUnit(int id) =>
                Units.TryGetValue(id, out IntPtr pointer) ? (GameUnit*)pointer : null;

            public void Link(StableHorseSlot slot, int unitId, uint unitGlobalId)
            {
                GameBuilding* stable = GetBuilding(slot.StableId);
                (&stable->r_UsedHorse1UnitId)[slot.Slot] = (ushort)unitId;
                (&stable->r_UsedHorse1GlobalId)[slot.Slot] = unitGlobalId;
                GameUnit* unit = GetUnit(unitId);
                unit->r_LinkedStableBuildingId = (ushort)slot.StableId;
                unit->r_LinkedStableGlobalId = stable->r_GlobalId;
                if (FailNextLinkAfterWrite)
                {
                    FailNextLinkAfterWrite = false;
                    throw new InvalidOperationException("Injected link failure after write.");
                }
            }

            public void Unlink(StableHorseSlot slot, bool bidirectional)
            {
                GameBuilding* stable = GetBuilding(slot.StableId);
                ushort* id = &stable->r_UsedHorse1UnitId + slot.Slot;
                GameUnit* unit = GetUnit(*id);
                *id = 0;
                (&stable->r_UsedHorse1GlobalId)[slot.Slot] = 0;
                if (bidirectional && unit != null)
                {
                    unit->r_LinkedStableBuildingId = 0;
                    unit->r_LinkedStableGlobalId = 0;
                }

                if (FailNextUnlinkAfterWrite)
                {
                    FailNextUnlinkAfterWrite = false;
                    throw new InvalidOperationException("Injected unlink failure after write.");
                }
            }
        }
    }
}
