using System;
using System.Collections.Generic;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared
{
    /// <summary>A candidate stall and its live identity. A candidate does not reserve a horse.</summary>
    public readonly struct StableHorseSlot
    {
        internal StableHorseSlot(int stableId, uint stableGlobalId, int ownerPlayerId, int slot)
        {
            StableId = stableId;
            StableGlobalId = stableGlobalId;
            OwnerPlayerId = ownerPlayerId;
            Slot = slot;
        }

        /// <summary>One-based Script Extender building ID.</summary>
        public int StableId { get; }
        /// <summary>Global ID of the building when this candidate was read.</summary>
        public uint StableGlobalId { get; }
        /// <summary>Owner of the stable when the candidate was read.</summary>
        public int OwnerPlayerId { get; }
        /// <summary>Zero-based horse slot within the stable.</summary>
        public int Slot { get; }
    }

    /// <summary>Result of looking up a unit's stall reservation.</summary>
    public enum StableHorseLinkStatus
    {
        /// <summary>No reservation was found within the requested lookup scope.</summary>
        NoLink,
        /// <summary>Exactly one matching bidirectional link was found.</summary>
        Linked,
        /// <summary>The identity or links are partial, contradictory, or ambiguous.</summary>
        Inconsistent
    }

    /// <summary>Receipt for restoring a consumed horse during the same synchronous simulation operation.</summary>
    public readonly struct StableHorseConsumption
    {
        internal StableHorseConsumption(StableHorseSlot slot, int unitId, uint unitGlobalId,
            int totalBefore, int totalAfter, int used, int recharge, (ulong, ulong, ulong, ulong) otherSlots)
        {
            Slot = slot;
            UnitId = unitId;
            UnitGlobalId = unitGlobalId;
            TotalBefore = totalBefore;
            TotalAfter = totalAfter;
            Used = used;
            Recharge = recharge;
            OtherSlots = otherSlots;
        }

        internal StableHorseSlot Slot { get; }
        internal int UnitId { get; }
        internal uint UnitGlobalId { get; }
        internal int TotalBefore { get; }
        internal int TotalAfter { get; }
        internal int Used { get; }
        internal int Recharge { get; }
        internal (ulong, ulong, ulong, ulong) OtherSlots { get; }

        /// <summary>Whether this receipt identifies an applied consumption operation.</summary>
        public bool IsValid => Slot.StableGlobalId != 0;
    }

    /// <summary>
    /// Checked access to the four horse slots of a live stable. Read in the game's normal
    /// synchronized presentation or simulation context. Mutate only in an authorized,
    /// serialized simulation operation, on every simulating peer when applicable.
    /// Candidates contain identities, not pointers. Discard them on mission changes.
    /// Extender exceptions propagate after an attempted rollback of partial writes.
    /// </summary>
    public sealed unsafe class StableHorseAccess
    {
        /// <summary>Live game access, available once the Extender's unit and building managers are ready.</summary>
        public static StableHorseAccess Current { get; } = new StableHorseAccess(new GameStableHorseWorld());

        private const int SlotCount = 4;
        [ThreadStatic] private static List<int> countBuffer;
        private readonly IStableHorseWorld world;

        internal StableHorseAccess(IStableHorseWorld world) => this.world = world;

        /// <summary>Counts available horses without sorting or constructing candidates.</summary>
        public int CountAvailable(int playerId)
        {
            if (playerId <= 0)
                return 0;

            var stableIds = countBuffer ?? (countBuffer = new List<int>());
            stableIds.Clear();
            world.GetStables(stableIds, playerId);
            int count = 0;
            foreach (int id in stableIds)
            {
                if (TryGetStable(id, playerId, out GameBuilding* stable))
                    count += Available(stable);
            }

            return count;
        }

        /// <summary>Returns up to the requested number of candidates in ascending building-ID and slot order.</summary>
        public IReadOnlyList<StableHorseSlot> FindAvailable(int playerId, int maximum)
        {
            var candidates = new List<StableHorseSlot>();
            if (playerId <= 0 || maximum <= 0)
                return candidates;

            var stableIds = new List<int>();
            world.GetStables(stableIds, playerId);
            stableIds.Sort();
            foreach (int id in stableIds)
            {
                if (!TryGetStable(id, playerId, out GameBuilding* stable))
                    continue;

                int available = Available(stable);
                for (int slot = 0; slot < SlotCount && available > 0; slot++)
                {
                    if (!SlotIsFree(stable, slot))
                        continue;

                    candidates.Add(new StableHorseSlot(id, stable->r_GlobalId, playerId, slot));
                    if (candidates.Count == maximum)
                        return candidates;
                    available--;
                }
            }

            return candidates;
        }

        /// <summary>Links a free candidate to an unlinked unit of the same stable identity. Leaves horse counts unchanged.</summary>
        public bool TryReserve(StableHorseSlot slot, int unitId, uint unitGlobalId)
        {
            if (!TryGetStable(slot, out GameBuilding* stable) || Available(stable) == 0 ||
                !SlotIsFree(stable, slot.Slot) ||
                !TryGetUnit(unitId, unitGlobalId, out GameUnit* unit) || !BacklinkIsFree(unit))
            {
                return false;
            }

            bool linked = false;
            try
            {
                world.Link(slot, unitId, unitGlobalId);
                linked = SlotMatches(stable, slot.Slot, unitId, unitGlobalId) && BacklinkMatches(unit, slot);
                return linked;
            }
            finally
            {
                if (!linked)
                    ClearWrittenLink(slot, unitId, unitGlobalId);
            }
        }

        /// <summary>Checks the candidate and both sides of the link against current identities.</summary>
        public bool Matches(StableHorseSlot slot, int unitId, uint unitGlobalId) =>
            TryGetLinked(slot, unitId, unitGlobalId, out _, out _);

        /// <summary>
        /// Releases the exact reservation without reducing the horse stock. If the stable is gone
        /// or has changed identity, clears only the still-matching backlink of the original unit.
        /// </summary>
        public bool TryRelease(StableHorseSlot slot, int unitId, uint unitGlobalId)
        {
            if (!TryGetUnit(unitId, unitGlobalId, out GameUnit* unit) || !BacklinkMatches(unit, slot))
                return false;

            if (!TryGetStable(slot, out GameBuilding* stable))
            {
                // An ownership change does not invalidate the original pair. Leave it intact.
                if (slot.StableGlobalId != 0 &&
                    (!TryGetStable(slot.StableId, 0, out stable) || stable->r_GlobalId != slot.StableGlobalId))
                {
                    ClearBacklink(unit);
                }
                return false;
            }

            if (!SlotMatches(stable, slot.Slot, unitId, unitGlobalId))
                return false;

            bool released = false;
            try
            {
                world.Unlink(slot, bidirectional: true);
                released = SlotIsFree(stable, slot.Slot) && BacklinkIsFree(unit);
                return released;
            }
            finally
            {
                if (!released)
                    RestoreLink(slot, unitId, unitGlobalId);
            }
        }

        /// <summary>Transfers an exact reservation to an unlinked replacement without changing horse accounting.</summary>
        public bool TryTransfer(StableHorseSlot slot, int sourceId, uint sourceGlobalId, int targetId, uint targetGlobalId)
        {
            if (!TryGetLinked(slot, sourceId, sourceGlobalId, out GameBuilding* stable, out GameUnit* source) ||
                !TryGetUnit(targetId, targetGlobalId, out GameUnit* target) || !BacklinkIsFree(target))
            {
                return false;
            }

            int total = stable->r_TotalHorses;
            int used = stable->r_UsedHorses;
            int recharge = stable->r_HorseRechargeTimer;
            bool transferred = false;
            try
            {
                world.Unlink(slot, bidirectional: true);
                if (!SlotIsFree(stable, slot.Slot) || !BacklinkIsFree(source))
                    return false;

                world.Link(slot, targetId, targetGlobalId);
                transferred = SlotMatches(stable, slot.Slot, targetId, targetGlobalId) &&
                    BacklinkMatches(target, slot) && BacklinkIsFree(source) &&
                    AccountingMatches(stable, total, used, recharge);
                return transferred;
            }
            finally
            {
                if (!transferred)
                {
                    ClearWrittenLink(slot, targetId, targetGlobalId);
                    RestoreLink(slot, sourceId, sourceGlobalId);
                }
            }
        }

        /// <summary>
        /// Resolves the unit's reservation. With a positive owner, checks the referenced owned stable
        /// and rejects duplicate matching slots there. With owner zero, searches all live stables
        /// for partial or duplicate links as well as the expected match.
        /// </summary>
        public StableHorseLinkStatus FindLink(int unitId, uint unitGlobalId, int requiredStableOwner, out StableHorseSlot slot)
        {
            slot = default;
            if (requiredStableOwner < 0 || !TryGetUnit(unitId, unitGlobalId, out GameUnit* unit))
                return StableHorseLinkStatus.Inconsistent;

            if (requiredStableOwner > 0 && BacklinkIsFree(unit))
                return StableHorseLinkStatus.NoLink;

            int stableId = unit->r_LinkedStableBuildingId;
            uint stableGlobalId = unit->r_LinkedStableGlobalId;
            var stableIds = new List<int>();
            if (requiredStableOwner == 0)
                world.GetStables(stableIds, 0);
            else
                stableIds.Add(stableId);

            foreach (int id in stableIds)
            {
                if (!TryGetStable(id, requiredStableOwner, out GameBuilding* stable))
                    continue;

                for (int index = 0; index < SlotCount; index++)
                {
                    var pair = ReadSlot(stable, index);
                    bool exact = pair.UnitId == unitId && pair.GlobalId == unitGlobalId;
                    bool related = pair.UnitId == unitId || pair.GlobalId == unitGlobalId;
                    if (!exact && (requiredStableOwner != 0 || !related))
                        continue;

                    if (!exact || slot.StableGlobalId != 0 || id != stableId ||
                        stable->r_GlobalId != stableGlobalId)
                    {
                        slot = default;
                        return StableHorseLinkStatus.Inconsistent;
                    }

                    slot = new StableHorseSlot(id, stableGlobalId, stable->r_PlayerIdOwner, index);
                }
            }

            if (slot.StableGlobalId != 0)
                return StableHorseLinkStatus.Linked;
            return BacklinkIsFree(unit) ? StableHorseLinkStatus.NoLink : StableHorseLinkStatus.Inconsistent;
        }

        /// <summary>
        /// Unlinks a horse and optionally reduces the stock by one. Strict validation checks all occupied
        /// slots against live units and reciprocal links. The receipt belongs to this synchronous operation.
        /// </summary>
        public bool TryConsume(StableHorseSlot slot, int unitId, uint unitGlobalId, bool reduceStock,
            bool validateAllLinks, out StableHorseConsumption receipt)
        {
            receipt = default;
            if (!TryGetLinked(slot, unitId, unitGlobalId, out GameBuilding* stable, out GameUnit* unit) ||
                !TryCountOccupied(slot, stable, validateAllLinks, out int occupied))
            {
                return false;
            }

            int total = stable->r_TotalHorses;
            int used = stable->r_UsedHorses;
            int recharge = stable->r_HorseRechargeTimer;
            if (total < 1 || total > SlotCount || used > SlotCount || occupied < 1 || occupied > total)
                return false;

            int totalAfter = reduceStock ? total - 1 : total;
            var otherSlots = CaptureOtherSlots(stable, slot.Slot);
            var change = new StableHorseConsumption(slot, unitId, unitGlobalId, total, totalAfter, used,
                recharge, otherSlots);
            bool consumed = false;
            try
            {
                stable->r_TotalHorses = (byte)totalAfter;
                world.Unlink(slot, bidirectional: true);
                consumed = SlotIsFree(stable, slot.Slot) && BacklinkIsFree(unit) &&
                    AccountingMatches(stable, totalAfter, used, recharge) &&
                    CaptureOtherSlots(stable, slot.Slot) == otherSlots;
                if (consumed)
                    receipt = change;
                return consumed;
            }
            finally
            {
                if (!consumed)
                    TryRollback(change);
            }
        }

        /// <summary>Restores a receipt if the original identities, counters and compatible slot state still match.</summary>
        public bool TryRollback(StableHorseConsumption receipt)
        {
            StableHorseSlot slot = receipt.Slot;
            if (!receipt.IsValid || !TryGetStable(slot, out GameBuilding* stable) ||
                !TryGetUnit(receipt.UnitId, receipt.UnitGlobalId, out GameUnit* unit) ||
                !CanRestoreLink(stable, slot, unit, receipt.UnitId, receipt.UnitGlobalId) ||
                (stable->r_TotalHorses != receipt.TotalBefore && stable->r_TotalHorses != receipt.TotalAfter) ||
                stable->r_UsedHorses != receipt.Used || stable->r_HorseRechargeTimer != receipt.Recharge ||
                CaptureOtherSlots(stable, slot.Slot) != receipt.OtherSlots)
            {
                return false;
            }

            if (!RestoreLink(slot, receipt.UnitId, receipt.UnitGlobalId))
                return false;

            stable->r_TotalHorses = (byte)receipt.TotalBefore;
            return AccountingMatches(stable, receipt.TotalBefore, receipt.Used, receipt.Recharge);
        }

        private bool TryGetStable(int id, int owner, out GameBuilding* stable)
        {
            stable = id > 0 && id <= ushort.MaxValue ? world.GetBuilding(id) : null;
            return stable != null && stable->r_GlobalId != 0 &&
                stable->r_AliveState == AliveState.IsAlive && stable->r_BuildingType == eStructs.STRUCT_STABLES &&
                (owner == 0 || stable->r_PlayerIdOwner == owner);
        }

        private bool TryGetStable(StableHorseSlot slot, out GameBuilding* stable) =>
            TryGetStable(slot.StableId, slot.OwnerPlayerId, out stable) &&
            stable->r_GlobalId == slot.StableGlobalId && slot.Slot >= 0 && slot.Slot < SlotCount;

        private bool TryGetUnit(int id, uint globalId, out GameUnit* unit)
        {
            unit = id > 0 && id <= ushort.MaxValue && globalId != 0 ? world.GetUnit(id) : null;
            return unit != null && unit->r_GlobalId == globalId;
        }

        private bool TryGetLinked(StableHorseSlot slot, int unitId, uint unitGlobalId,
            out GameBuilding* stable, out GameUnit* unit)
        {
            unit = null;
            return TryGetStable(slot, out stable) && TryGetUnit(unitId, unitGlobalId, out unit) &&
                SlotMatches(stable, slot.Slot, unitId, unitGlobalId) && BacklinkMatches(unit, slot);
        }

        private bool RestoreLink(StableHorseSlot slot, int unitId, uint unitGlobalId)
        {
            if (!TryGetStable(slot, out GameBuilding* stable) ||
                !TryGetUnit(unitId, unitGlobalId, out GameUnit* unit) ||
                !CanRestoreLink(stable, slot, unit, unitId, unitGlobalId))
            {
                return false;
            }

            if (!SlotMatches(stable, slot.Slot, unitId, unitGlobalId) || !BacklinkMatches(unit, slot))
                world.Link(slot, unitId, unitGlobalId);
            return Matches(slot, unitId, unitGlobalId);
        }

        private void ClearWrittenLink(StableHorseSlot slot, int unitId, uint unitGlobalId)
        {
            if (TryGetStable(slot, out GameBuilding* stable) && SlotMatches(stable, slot.Slot, unitId, unitGlobalId))
                world.Unlink(slot, bidirectional: false);
            if (TryGetUnit(unitId, unitGlobalId, out GameUnit* unit) && BacklinkMatches(unit, slot))
                ClearBacklink(unit);
        }

        private bool TryCountOccupied(StableHorseSlot slot, GameBuilding* stable, bool strict,
            out int occupied)
        {
            occupied = 0;
            for (int index = 0; index < SlotCount; index++)
            {
                var pair = ReadSlot(stable, index);
                if (pair.UnitId == 0 && pair.GlobalId == 0)
                    continue;
                if (pair.UnitId == 0 || pair.GlobalId == 0)
                    return false;

                if (strict)
                {
                    if (!TryGetUnit(pair.UnitId, pair.GlobalId, out GameUnit* unit) || !BacklinkMatches(unit, slot))
                        return false;
                    for (int earlier = 0; earlier < index; earlier++)
                    {
                        var other = ReadSlot(stable, earlier);
                        if (other.UnitId == pair.UnitId || other.GlobalId == pair.GlobalId)
                            return false;
                    }
                }

                occupied++;
            }

            return true;
        }

        private static bool CanRestoreLink(GameBuilding* stable, StableHorseSlot slot, GameUnit* unit,
            int unitId, uint unitGlobalId) =>
            (SlotIsFree(stable, slot.Slot) || SlotMatches(stable, slot.Slot, unitId, unitGlobalId)) &&
            (BacklinkIsFree(unit) || BacklinkMatches(unit, slot));

        private static int Available(GameBuilding* stable)
        {
            int free = 0;
            for (int index = 0; index < SlotCount; index++)
            {
                if (SlotIsFree(stable, index))
                    free++;
            }

            return Math.Min(free, Math.Max(0, Math.Min(SlotCount, (int)stable->r_TotalHorses) -
                Math.Min(SlotCount, (int)stable->r_UsedHorses)));
        }

        private static bool AccountingMatches(GameBuilding* stable, int total, int used, int recharge) =>
            stable->r_TotalHorses == total && stable->r_UsedHorses == used && stable->r_HorseRechargeTimer == recharge;

        private static bool SlotIsFree(GameBuilding* stable, int slot) => SlotMatches(stable, slot, 0, 0);

        private static bool SlotMatches(GameBuilding* stable, int slot, int unitId, uint globalId)
        {
            var pair = ReadSlot(stable, slot);
            return pair.UnitId == unitId && pair.GlobalId == globalId;
        }

        private static (int UnitId, uint GlobalId) ReadSlot(GameBuilding* stable, int slot)
        {
            switch (slot)
            {
                case 0: return (stable->r_UsedHorse1UnitId, stable->r_UsedHorse1GlobalId);
                case 1: return (stable->r_UsedHorse2UnitId, stable->r_UsedHorse2GlobalId);
                case 2: return (stable->r_UsedHorse3UnitId, stable->r_UsedHorse3GlobalId);
                case 3: return (stable->r_UsedHorse4UnitId, stable->r_UsedHorse4GlobalId);
                default: throw new ArgumentOutOfRangeException(nameof(slot));
            }
        }

        private static (ulong, ulong, ulong, ulong) CaptureOtherSlots(GameBuilding* stable, int excludedSlot) =>
            (CaptureSlot(stable, 0, excludedSlot), CaptureSlot(stable, 1, excludedSlot),
                CaptureSlot(stable, 2, excludedSlot), CaptureSlot(stable, 3, excludedSlot));

        private static ulong CaptureSlot(GameBuilding* stable, int index, int excludedSlot)
        {
            if (index == excludedSlot)
                return 0;
            var pair = ReadSlot(stable, index);
            return ((ulong)pair.GlobalId << 16) | (uint)pair.UnitId;
        }

        private static bool BacklinkIsFree(GameUnit* unit) =>
            unit->r_LinkedStableBuildingId == 0 && unit->r_LinkedStableGlobalId == 0;

        private static bool BacklinkMatches(GameUnit* unit, StableHorseSlot slot) =>
            unit->r_LinkedStableBuildingId == slot.StableId && unit->r_LinkedStableGlobalId == slot.StableGlobalId;

        private static void ClearBacklink(GameUnit* unit)
        {
            unit->r_LinkedStableBuildingId = 0;
            unit->r_LinkedStableGlobalId = 0;
        }

        internal unsafe interface IStableHorseWorld
        {
            void GetStables(List<int> destination, int playerId);
            GameBuilding* GetBuilding(int id);
            GameUnit* GetUnit(int id);
            void Link(StableHorseSlot slot, int unitId, uint unitGlobalId);
            void Unlink(StableHorseSlot slot, bool bidirectional);
        }

        private sealed class GameStableHorseWorld : IStableHorseWorld
        {
            public void GetStables(List<int> destination, int playerId)
            {
                var api = GameBuildingManagerAPI.Instance;
                if (playerId > 0)
                    api.GetAllBuildings(destination, AliveState.IsAlive, eStructs.STRUCT_STABLES, PlayerRelationship.Self, playerId);
                else
                    api.GetAllBuildings(destination, AliveState.IsAlive, eStructs.STRUCT_STABLES);
            }

            public GameBuilding* GetBuilding(int id) =>
                BuildingAccess.TryGetById(id, out GameBuilding* building, out _) ? building : null;

            public GameUnit* GetUnit(int id) =>
                UnitAccess.TryGetById(id, out GameUnit* unit, out _) ? unit : null;

            public void Link(StableHorseSlot slot, int unitId, uint unitGlobalId) =>
                GameBuildingManagerAPI.Instance.SetStablesUnitIdLink(slot.StableId, slot.Slot,
                    unitId, unchecked((int)unitGlobalId), bidirectional: true);

            public void Unlink(StableHorseSlot slot, bool bidirectional) =>
                GameBuildingManagerAPI.Instance.UnlinkStablesUnitIdLink(slot.StableId, slot.Slot, bidirectional);
        }
    }
}
