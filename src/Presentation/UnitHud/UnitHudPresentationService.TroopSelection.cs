using APIShared.GameModes;
using BepInEx.Logging;
using CrusaderDE;
using MonoMod.RuntimeDetour;
using Noesis;
using R3;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.MapLoader;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace APIShared
{
    internal sealed unsafe partial class UnitHudPresentationService
    {
        private static bool TryCaptureSelectedUnits(out List<UnitHudUnitSnapshot> result)
        {
            result = new List<UnitHudUnitSnapshot>();
            return TryCaptureSelectedUnits(result, new HashSet<int>(), out _, out _);
        }

        private static bool TryCaptureSelectedUnits(List<UnitHudUnitSnapshot> result, HashSet<int> seen,
            out LocalSelectionSnapshot selection, out int unreadableIndex)
        {
            result.Clear();
            seen.Clear();
            unreadableIndex = -1;
            if (!TryGetTroopSelection(out selection)) return false;
            for (int i = 0; i < selection.Count; i++)
            {
                int unitId = selection[i].UnitId;
                if (unitId <= 0 || !seen.Add(unitId)) return false;
                if (!TryCapture(unitId, out UnitHudUnitSnapshot snapshot) ||
                    snapshot.VanillaType != selection[i].UnitType)
                {
                    unreadableIndex = i;
                    return false;
                }
                result.Add(snapshot);
            }
            return true;
        }

        private static void ApplyTroopGroupSelection(
            IReadOnlyList<UnitHudUnitSnapshot> selected, IReadOnlyList<UnitHudUnitSnapshot> group, bool keepGroup)
        {
            // The game's command consumes IDs to remove. Both lists come from the
            // same validated readback, so a keep click sends only its complement.
            if (group.Count == 0 || (keepGroup && group.Count == selected.Count)) return;
            IEnumerable<UnitHudUnitSnapshot> removed = group;
            if (keepGroup)
            {
                var groupIds = new HashSet<int>(group.Select(unit => unit.GameId));
                removed = selected.Where(unit => !groupIds.Contains(unit.GameId));
            }
            EngineInterface.TroopSelectionChanged(removed.Select(unit => unit.GameId).ToArray());
        }

        private bool HasRenderedTroopSelectionChanged()
        {
            if (!hasRenderedTroopSelection || !TryGetTroopSelection(out LocalSelectionSnapshot selection))
                return false;
            if (lastRenderedTroopSelection == null) return true;
            // The immutable selection normally has reference identity across frames. A partial
            // render also watches the first unreadable live record, which can recover with the
            // same selection. Further unreadable records are discovered on the next render.
            if (!ReferenceEquals(selection, lastRenderedTroopSelection))
            {
                if (selection.Count != lastRenderedTroopSelection.Count) return true;
                for (int index = 0; index < selection.Count; index++)
                    if (lastRenderedTroopSelection[index].UnitId != selection[index].UnitId ||
                        lastRenderedTroopSelection[index].UnitType != selection[index].UnitType)
                        return true;
            }
            if (unreadableTroopSelectionIndex < 0) return false;
            var unreadable = selection[unreadableTroopSelectionIndex];
            return IsCurrentTroopSelectionUnit(unreadable.UnitId, unreadable.UnitType);
        }

        private void RememberRenderedTroopSelection(LocalSelectionSnapshot selection, int unreadableIndex)
        {
            lastRenderedTroopSelection = selection;
            unreadableTroopSelectionIndex = unreadableIndex;
            hasRenderedTroopSelection = true;
        }

        private static bool TryGetTroopSelection(out LocalSelectionSnapshot selection)
        {
            int localPlayerId = LocalSelectionAPI.CurrentSelectionPlayerId();
            return LocalSelectionAPI.TryCapture(localPlayerId, out selection);
        }

        private static bool TryCapture(int unitId, out UnitHudUnitSnapshot snapshot)
        {
            snapshot = null;
            if (!TryGetLiveUnit(unitId, out GameUnit* unit)) return false;
            snapshot = new UnitHudUnitSnapshot(unitId, unit->r_GlobalId, (int)unit->r_UnitChimp, unit->r_ControllableForPlayerId, true);
            return true;
        }

        private static bool IsCurrentTroopSelectionUnit(int unitId, int unitType) =>
            TryGetLiveUnit(unitId, out GameUnit* unit) && (int)unit->r_UnitChimp == unitType;

        private static bool TryGetLiveUnit(int unitId, out GameUnit* unit)
        {
            unit = null;
            return unitId > 0 && GameUnitManagerAPI.Instance != null &&
                APIShared.UnitAccess.TryGetById(unitId, out unit, out _) && unit != null &&
                APIShared.UnitAccess.IsReallyAlive(unit) && unit->r_GlobalId != 0;
        }

        private IReadOnlyList<UnitHudCategorySnapshot> CaptureSelectedCategories()
        {
            if (!HasCategories(UnitHudSurface.TroopSelection)) return Array.Empty<UnitHudCategorySnapshot>();
            HudWorkBuffers buffers = RentHudBuffers();
            try
            {
                Dictionary<string, List<UnitHudUnitSnapshot>> grouped = buffers.Grouped;
                TryCaptureSelectedUnits(buffers.Selected, buffers.Seen, out _, out _);
                foreach (UnitHudUnitSnapshot unit in buffers.Selected)
                {
                    CategoryRegistration category = Classify(unit, UnitHudSurface.TroopSelection);
                    if (category == null) continue;
                    if (!grouped.TryGetValue(category.Key, out List<UnitHudUnitSnapshot> items)) grouped[category.Key] = items = buffers.RentGroup();
                    items.Add(unit);
                }
                foreach (CategoryRegistration category in CategoryCopy())
                    if (grouped.TryGetValue(category.Key, out List<UnitHudUnitSnapshot> units))
                        buffers.Categories.Add(Snapshot(category, units));
                return buffers.Categories.ToArray();
            }
            finally
            {
                buffers.Clear();
                lock (sync) hudBufferPool.Push(buffers);
            }
        }
    }
}
