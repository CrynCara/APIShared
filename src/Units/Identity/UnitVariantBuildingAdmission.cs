using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Units.AiMilitary.Native;

namespace APIShared.Units
{
    // AI recruitment of a troop variant without the carrier's native building (build 24816905).
    // 0x40740 requests an entry only while the player owns the building the game recruits its type in: the value read at
    // 0x40B8C..0x40BEC (player block PB = 0x379ADD0 + player*0x583C: engineer and ladderman PB+0x1FC, tunneler PB+0x224,
    // type 37 through 0xBD320, other types below 70 the barracks PB+0x15C, 70..77 the mercenary post PB+0x24C, 78 and up the
    // Bedouin palisade PB+0x29C) is tested at 0x40BF3, and 0 ends the player's whole pass. Every source of the pass (defence
    // and raid lists, moat work, the siege subroles) reaches that one test. APIShared's raid admission owns 0x40BF3..0x40C02
    // (AiRaidAdmissionNative); its stub reads a per-player table on that path: when the entry just read (list cursor - 1,
    // moat_digger_type, or the siege subroles' field at [rsp+0x30]) names a variant with a RecruitBuilding and the player
    // owns such a building, the stub continues with that building as the recruitment building (EAX, passed as the recruit's
    // building argument). Bodyguards (0x40230) and economy protection (0x40430) read the same building slots at
    // 0x402E5/0x404F4 and skip the recruit at 0x4030B/0x4051A; APIShared owns both reads and admits their single field from
    // the same table. Moat work still needs a barracks, mercenary post or palisade of any kind (0x40A33), which is not changed.
    // The table is written by the AI recruitment Begin of each 0x40740 call (UnitVariantLordFiles) and cleared at End, except
    // the bodyguard and economy protection slots: both functions run just before the next 0x40740 call, so End publishes those
    // two again. A recruit that reaches the hook without the native building and whose variant building is gone meanwhile is
    // refused (reason 3, no peasant), as the game itself would not recruit it.
    // Gold types (0x1819D0) only store the building argument as the recruit's walk target (0x181DD0; the recruit hook
    // replaces it with the variant building anyway). European types (0x190CA0) ignore it; their parade place is answered by
    // the 0xBED20 detour, so European entries are admitted only while that detour is installed.
    internal static unsafe class UnitVariantBuildingAdmission
    {
        /// <summary>Counters for game tests (read by reflection): table slots published in Begin (and the guard slots at End),
        /// variant recruits whose player owned none of the carrier's native buildings at the recruit, and such recruits refused
        /// because the variant building was gone as well.</summary>
        internal static long SlotsPublished, RecruitsWithoutNativeBuilding, RefusedWithoutAnyBuilding;
        private const int PlayerBlockRva = 0x379ADD0, PlayerBlockSize = 0x583C;

        internal static bool IsReady => AiRaidAdmissionNative.IsReady && UnitVariantRecruitNative.IsReady;

        internal static void Clear(int player) => AiRaidAdmissionNative.ClearVariantRow(player);

        internal static void Publish(int player, UnitVariantLordFiles.LordPlan plan)
        {
            if (!IsReady || plan == null) return;
            var buildings = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string field in UnitVariantRecruitSlots.AdmittedFields) PublishField(player, plan, field, buildings);
        }

        // After a 0x40740 call: the slots read by 0x40230 and 0x40430 before the player's next call.
        internal static void PublishGuards(int player, UnitVariantLordFiles.LordPlan plan)
        {
            if (!IsReady || plan == null) return;
            var buildings = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string field in UnitVariantRecruitSlots.GuardFields) PublishField(player, plan, field, buildings);
        }

        private static void PublishField(int player, UnitVariantLordFiles.LordPlan plan, string field, Dictionary<string, int> buildings)
        {
            if (!plan.Numbers.TryGetValue(field, out int[] numbers) || !plan.Variants.TryGetValue(field, out var variants)) return;
            bool european = UnitVariantRecruitSpawnNative.IsReady;
            for (int i = 0; i < numbers.Length && i < variants.Length; i++)
            {
                int slot = UnitVariantRecruitSlots.AdmissionSlot(field, i);
                if (slot < 0) break;
                var variant = variants[i];
                if (!variant.HasValue || !UnitVariantAdmissionRules.Admits(numbers[i], european)) continue;
                UnitVariantValues row = UnitVariantValuesRuntime.Row(variant.Value.Owner, variant.Value.Id);
                if (row?.RecruitBuilding == null) continue;
                if (!buildings.TryGetValue(row.RecruitBuilding, out int building))
                    buildings[row.RecruitBuilding] = building = UnitVariantRecruitment.FindBuilding(row.RecruitBuilding, player);
                if (building > 0 && AiRaidAdmissionNative.SetVariantSlot(player, slot, numbers[i], building))
                    Interlocked.Increment(ref SlotsPublished);
            }
        }

        // The value 0x40740 tests for this type (0 = the player has none of the carrier's native buildings); -1 when the type
        // has no plain building slot (type 37 asks 0xBD320).
        internal static int NativeBuilding(long module, int player, int type)
        {
            int offset = UnitVariantAdmissionRules.NativeBuildingOffset(type);
            if (module == 0 || offset < 0 || player < 1 || player > 8) return -1;
            return *(int*)(module + PlayerBlockRva + (long)player * PlayerBlockSize + offset);
        }
    }

    // Pure rules of the variant building admission.
    internal static class UnitVariantAdmissionRules
    {
        internal const int FirstEuropean = 22, LastEuropean = 28;

        // Player block offset of the building 0x40740 requires for a type (0x40B8C..0x40BEC); -1 for type 37 (0xBD320).
        internal static int NativeBuildingOffset(int type)
        {
            if (type == 0x1E || type == 0x1D) return 0x1FC;
            if (type == 5) return 0x224;
            if (type == 0x25 || type <= 0) return -1;
            if (type < 0x46) return 0x15C;
            if (type < 0x4E) return 0x24C;
            return 0x29C;
        }

        // A list entry can be admitted when the recruit of its carrier still works without the native building: every gold type,
        // and European types only while their parade place is redirected (UnitVariantRecruitSpawnNative).
        internal static bool Admits(int carrier, bool europeanParadeReady)
        {
            if (carrier <= 0 || carrier == 0x25) return false;
            if (carrier >= FirstEuropean && carrier <= LastEuropean) return europeanParadeReady;
            return true;
        }
    }
}
