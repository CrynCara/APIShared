using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Buildings;
using APIShared.Buildings.Variants;
using APIShared.Economy;
using APIShared.Internal;
using BepInEx.Logging;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units
{
    // Pure rules of AI variant recruitment: affordability, goods exchange and the deterministic share. No game access.
    internal static class UnitVariantRecruitCosts
    {
        // Refusal reasons as the game writes them to units+0x650 (0x1819D0 / 0x190CA0): 1 gold, 2 goods (good in +0x654), 3 no peasant.
        internal const int RefuseGold = 1, RefuseGoods = 2, RefuseNoPeasant = 3;
        internal const int GoodsCount = (int)eGoods.Count;

        // 0 when the variant's own costs can be paid from these stocks, else the refusal reason.
        internal static int CheckAffordable(int gold, Func<eGoods, int> stock, int? variantGold, IReadOnlyList<UnitVariantGoodsCost> goods,
            out eGoods missing)
        {
            missing = eGoods.STORED_NULL;
            if (variantGold.HasValue && gold < variantGold.Value) return RefuseGold;
            if (goods != null)
                foreach (UnitVariantGoodsCost cost in goods)
                    if (stock(cost.Good) < cost.Amount) { missing = cost.Good; return RefuseGoods; }
            return 0;
        }

        // Goods change after the game took 'taken' (per good) for the carrier: positive = take, negative = give back.
        // Null variant goods keep what the game took.
        internal static int[] NetGoods(IReadOnlyList<UnitVariantGoodsCost> variant, int[] taken)
        {
            var net = new int[GoodsCount];
            if (variant == null) return net;
            for (int g = 0; g < GoodsCount && taken != null && g < taken.Length; g++) net[g] -= taken[g];
            foreach (UnitVariantGoodsCost cost in variant) net[(int)cost.Good] += cost.Amount;
            return net;
        }

        // Gold after a recruit whose native price was suspended: the variant's price replaces the game's.
        internal static long GoldAfter(int goldBefore, int nativeCharged, int? variantGold) =>
            variantGold.HasValue ? (long)goldBefore - variantGold.Value : (long)goldBefore - nativeCharged;

        // A recruit that was already paid at the carrier's prices: the difference to the variant's prices, or false when the
        // player cannot pay it (nothing is changed then).
        internal static bool TryDifference(int gold, Func<eGoods, int> stock, int carrierGold, int[] carrierGoods, int? variantGold,
            IReadOnlyList<UnitVariantGoodsCost> variantGoods, out long goldAfter, out int[] net, out string reason)
        {
            goldAfter = variantGold.HasValue ? (long)gold + carrierGold - variantGold.Value : gold;
            net = NetGoods(variantGoods, carrierGoods);
            if (goldAfter < 0) { reason = "cannot pay " + variantGold + " gold"; return false; }
            for (int g = 0; g < net.Length; g++)
                if (net[g] > 0 && stock((eGoods)g) < net[g]) { reason = "cannot pay " + net[g] + " " + (eGoods)g; return false; }
            reason = string.Empty; return true;
        }

        // The count-th recruit of a carrier gets a variant when floor((count+1)*v/t) > floor(count*v/t); pick = which entry.
        internal static bool SharePick(int count, int variants, int total, out int pick)
        {
            pick = 0;
            if (variants <= 0 || total <= 0 || count < 0) return false;
            long before = (long)count * variants / total, after = (long)(count + 1) * variants / total;
            if (after <= before) return false;
            pick = (int)(before % variants);
            return true;
        }

        // Lowest building ID among living, owned candidates whose identity still matches; 0 when none.
        internal static int PickBuilding(IEnumerable<(int Id, bool Matches)> candidates)
        {
            int best = 0;
            foreach (var c in candidates)
                if (c.Matches && c.Id > 0 && (best == 0 || c.Id < best)) best = c.Id;
            return best;
        }
    }

    // Applies a variant's recruitment building and costs to AI recruits (single player and skirmish).
    internal static unsafe class UnitVariantRecruitment
    {
        // Native European goods rows (0x190CA0 reads them): 16 bytes per type 22..28, three goods then the horse flag (-1).
        internal const int EuropeanGoodsRva = 0x3219F0, FirstEuropean = 22, LastEuropean = 28;
        // Gold shown to the native price check while the variant's own price is applied (the game's check is gold >= price).
        internal const int SuspendedGold = 1000000000;
        // Raw offsets in the unit manager passed to the recruit functions: refusal reason and the missing good.
        internal const int FailureReason = 0x650, FailureGood = 0x654;

        /// <summary>Counters for game tests (read by reflection).</summary>
        internal static long Decisions, RecruitsRedirected, RedirectUnsupported, CostsCharged, RefusedNoBuilding, RefusedCosts,
            MarkedAtRecruit, MarkFailed, GoodsNotReturned, LateCharged;
        /// <summary>Owner charges (UnitVariantValues.RecruitCharge): paid, refused by CanPay (or its exception), and not charged
        /// although the recruit happened (Pay returned false or threw).</summary>
        internal static long ChargesPaid, ChargesRefused, ChargesFailed;
        private static long module;
        private static ManualLogSource log;
        private static readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);

        internal static void Configure(long moduleBase, ManualLogSource logger) { module = moduleBase; log = logger; }

        internal sealed class Plan
        {
            internal int Player, Carrier, BuildingId;
            internal (string Owner, string Id)? Variant;
            internal UnitVariantValues Values;
            internal int Refusal; internal eGoods Missing;
            internal bool ChargeRefused, WithoutNativeBuilding;
            internal int* Gold;
            internal string Source;
        }

        // ---- before the native recruit ----

        // Null when the recruit is none of this service's business.
        internal static Plan Prepare(int player, int carrier)
        {
            UnitVariantLordFiles.RecruitDecision decision = UnitVariantLordFiles.DecideRecruit(player, carrier);
            if (decision == null) return null;
            Interlocked.Increment(ref Decisions);
            var plan = new Plan { Player = player, Carrier = carrier, Source = decision.Source };
            if (!decision.Variant.HasValue) return plan;
            var v = decision.Variant.Value;
            UnitVariantValues values = UnitVariantValuesRuntime.Row(v.Item1, v.Item2);
            if (values != null && values.RecruitBuilding != null)
            {
                plan.BuildingId = FindBuilding(values.RecruitBuilding, player);
                if (plan.BuildingId == 0)
                {
                    // Let through by the admission table (no native building) while the variant building still stood: the game
                    // would not recruit here at all, so neither does the hook.
                    if (decision.Recorded && UnitVariantBuildingAdmission.NativeBuilding(module, player, carrier) == 0)
                    {
                        plan.Refusal = UnitVariantRecruitCosts.RefuseNoPeasant;
                        Interlocked.Increment(ref UnitVariantBuildingAdmission.RefusedWithoutAnyBuilding);
                        NativeApiLog.Info(log, $"AI recruit of player {player} ({decision.Source}): no living {values.RecruitBuilding} and no native building of carrier {carrier}; refused.");
                        return plan;
                    }
                    Interlocked.Increment(ref RefusedNoBuilding);
                    NativeApiLog.Info(log, $"AI recruit of player {player} ({decision.Source}): no living {values.RecruitBuilding}, recruited as carrier {carrier}.");
                    return plan;
                }
                // Admitted by the variant building alone (UnitVariantBuildingAdmission) when the native building slot is empty.
                if (UnitVariantBuildingAdmission.NativeBuilding(module, player, carrier) == 0)
                {
                    plan.WithoutNativeBuilding = true;
                    Interlocked.Increment(ref UnitVariantBuildingAdmission.RecruitsWithoutNativeBuilding);
                }
            }
            if (values != null && (values.RecruitGold.HasValue || values.RecruitGoods != null))
            {
                if (!GoodsWalletNative.Instance.TryGetGoldCell(player, out int* gold) || gold == null)
                {
                    ReportOnce("gold", "AI variant recruitment costs unavailable (player gold not readable); recruits stay carriers.");
                    return plan;
                }
                plan.Gold = gold;
                plan.Refusal = UnitVariantRecruitCosts.CheckAffordable(*gold, g => Stock(player, g), values.RecruitGold, values.RecruitGoods, out plan.Missing);
            }
            if (values != null && plan.Refusal == 0 && values.RecruitCharge != null && !CanPay(values.RecruitCharge, v.Item1, v.Item2, player))
            {
                // Refused like a lack of gold: the AI's purchase planner (0x40D11) reacts only to a goods refusal with a good.
                plan.Refusal = UnitVariantRecruitCosts.RefuseGold; plan.ChargeRefused = true;
                Interlocked.Increment(ref ChargesRefused);
            }
            plan.Variant = v; plan.Values = values;
            return plan;
        }

        // ---- around the native recruit ----

        internal delegate int Recruit(IntPtr units, int type, int building, int player, int checkOnly);

        internal static int Run(Plan plan, bool european, IntPtr units, int type, int building, int player, Recruit original)
        {
            if (plan.Refusal == UnitVariantRecruitCosts.RefuseNoPeasant && !plan.Variant.HasValue)
            {
                // The callers react to goods refusals only (0x40D00, 0x4036D, 0x4055D); this one ends the pass like a lack of peasants.
                *(int*)((byte*)units + FailureReason) = UnitVariantRecruitCosts.RefuseNoPeasant;
                return 0;
            }
            if (!plan.Variant.HasValue) return Record(plan, original(units, type, building, player, 0), null);
            if (plan.Refusal != 0)
            {
                *(int*)((byte*)units + FailureReason) = plan.Refusal;
                if (plan.Refusal == UnitVariantRecruitCosts.RefuseGoods) *(int*)((byte*)units + FailureGood) = (int)plan.Missing;
                Interlocked.Increment(ref RefusedCosts);
                NativeApiLog.Info(log, $"AI recruit of player {player} ({plan.Source}): cannot pay {plan.Variant.Value.Item1}:{plan.Variant.Value.Item2}" +
                    (plan.ChargeRefused ? " (" + plan.Values.RecruitCharge + ")" :
                    plan.Refusal == UnitVariantRecruitCosts.RefuseGold ? $" ({plan.Values.RecruitGold} gold)" : " (" + plan.Missing + ")") + "; refused.");
                return 0;
            }
            UnitVariantValues values = plan.Values;
            bool suspend = values != null && values.RecruitGold.HasValue && plan.Gold != null;
            bool exchangeGoods = values != null && values.RecruitGoods != null;
            int target = building;
            if (plan.BuildingId > 0)
            {
                // 0x190CA0 takes no building: the European parade target (0xBED20, UnitVariantRecruitSpawnNative) sends the marked
                // recruit to the variant building after it becomes the carrier.
                if (!european) target = plan.BuildingId;
                else if (!UnitVariantRecruitSpawnNative.IsReady) Interlocked.Increment(ref RedirectUnsupported);
            }
            int[] carrierGoods = european && exchangeGoods ? EuropeanGoods(type) : null;
            int[] before = carrierGoods == null ? null : Stocks(player, carrierGoods);
            int goldBefore = plan.Gold != null ? *plan.Gold : 0, charged = 0, id = 0;
            if (suspend) *plan.Gold = SuspendedGold;
            try { id = original(units, type, target, player, 0); }
            finally
            {
                if (suspend) { charged = SuspendedGold - *plan.Gold; *plan.Gold = goldBefore - charged; }
            }
            if (id <= 0) return id;
            if (target != building) Interlocked.Increment(ref RecruitsRedirected);
            if (!GameUnitManagerAPI.Instance.TryGetUnitById(id, out GameUnit* unit) || unit == null) return Record(plan, id, null);
            var v = plan.Variant.Value;
            bool marked = UnitIdentityRuntime.Instance.TryMarkAs(v.Item1, v.Item2, type, id, unit->r_GlobalId, out string reason);
            // The variant's gold is charged either way: the pre-check guaranteed it, the native price may have been more than the gold.
            if (suspend) *plan.Gold = (int)Math.Max(0, UnitVariantRecruitCosts.GoldAfter(goldBefore, charged, values.RecruitGold));
            if (!marked)
            {
                Interlocked.Increment(ref MarkFailed);
                NativeApiLog.Info(log, $"AI recruit {id} of player {player} ({plan.Source}): {v.Item1}:{v.Item2} NOT marked: {reason}");
                return Record(plan, id, unit);
            }
            if (exchangeGoods)
            {
                int[] taken = new int[UnitVariantRecruitCosts.GoodsCount];
                if (carrierGoods != null)
                {
                    int[] after = Stocks(player, carrierGoods);
                    for (int i = 0; i < carrierGoods.Length; i++) taken[carrierGoods[i]] += Math.Max(0, before[i] - after[i]);
                }
                ApplyGoods(player, UnitVariantRecruitCosts.NetGoods(values.RecruitGoods, taken));
            }
            bool ownerCharged = values?.RecruitCharge != null && PayCharge(values.RecruitCharge, v.Item1, v.Item2, player, id, unit->r_GlobalId);
            if (suspend || exchangeGoods || ownerCharged) Interlocked.Increment(ref CostsCharged);
            Interlocked.Increment(ref MarkedAtRecruit);
            Interlocked.Increment(ref UnitVariantLordFiles.Marked);
            NativeApiLog.Info(log, $"AI recruit {id} of player {player} ({plan.Source}): marked as {v.Item1}:{v.Item2}" +
                (target != building ? $", walks to building {target}" : "") +
                (plan.WithoutNativeBuilding ? ", without the carrier's native building" : "") +
                (ownerCharged ? ", charged " + values.RecruitCharge : "") +
                (european && plan.BuildingId > 0 && UnitVariantRecruitSpawnNative.IsReady ? $", parades at building {plan.BuildingId}" : "") + (suspend ? $", paid {values.RecruitGold} gold instead of {charged}" : "") + ".");
            return Record(plan, id, unit);
        }

        private static int Record(Plan plan, int id, GameUnit* unit)
        {
            if (id > 0 && (unit != null || GameUnitManagerAPI.Instance.TryGetUnitById(id, out unit)) && unit != null)
                UnitVariantLordFiles.RecordDecided(unit->r_GlobalId);
            return id;
        }

        // ---- recruits decided after the native recruit (fallback without the recruit hooks, scan) ----

        internal struct LateCharge
        {
            internal int Player; internal int* Gold; internal long GoldAfter; internal int[] Net; internal bool Any;
            internal UnitVariantRecruitCharge Charge; internal string Owner, Id;
            internal void Apply(int unitId, uint globalId)
            {
                if (!Any) return;
                if (Gold != null) *Gold = (int)GoldAfter;
                if (Net != null) ApplyGoods(Player, Net);
                if (Charge != null) PayCharge(Charge, Owner, Id, Player, unitId, globalId);
                Interlocked.Increment(ref LateCharged);
                Interlocked.Increment(ref CostsCharged);
            }
        }

        // B2 and the cost difference for a recruit already paid at the carrier's native prices.
        internal static bool TryAdmitLate(int player, int carrier, string owner, string id, out LateCharge charge, out string reason)
        {
            charge = default;
            UnitVariantValues values = UnitVariantValuesRuntime.Row(owner, id);
            if (values == null || !values.HasRecruitment) { reason = string.Empty; return true; }
            if (values.RecruitBuilding != null && FindBuilding(values.RecruitBuilding, player) == 0)
            { Interlocked.Increment(ref RefusedNoBuilding); reason = "no living " + values.RecruitBuilding; return false; }
            charge = new LateCharge { Player = player, Owner = owner, Id = id };
            if (values.RecruitGold.HasValue || values.RecruitGoods != null)
            {
                if (!GoodsWalletNative.Instance.TryGetGoldCell(player, out int* gold) || gold == null)
                { reason = "player gold not readable"; return false; }
                int carrierGold = values.RecruitGold.HasValue ? GameUnitManagerAPI.Instance.GetUnitGoldCost((eChimps)carrier) : 0;
                var carrierGoods = new int[UnitVariantRecruitCosts.GoodsCount];
                foreach (int good in EuropeanGoods(carrier)) carrierGoods[good]++;
                if (!UnitVariantRecruitCosts.TryDifference(*gold, g => Stock(player, g), carrierGold, carrierGoods, values.RecruitGold,
                    values.RecruitGoods, out long after, out int[] net, out reason))
                { Interlocked.Increment(ref RefusedCosts); return false; }
                charge.Gold = values.RecruitGold.HasValue ? gold : null; charge.GoldAfter = after;
                charge.Net = values.RecruitGoods != null ? net : null; charge.Any = true;
            }
            if (values.RecruitCharge != null)
            {
                if (!CanPay(values.RecruitCharge, owner, id, player))
                {
                    Interlocked.Increment(ref RefusedCosts); Interlocked.Increment(ref ChargesRefused);
                    reason = "cannot pay " + values.RecruitCharge; return false;
                }
                charge.Charge = values.RecruitCharge; charge.Any = true;
            }
            reason = string.Empty; return true;
        }

        // ---- owner charges ----

        // Never throws: an exception refuses the recruit (logged once per variant).
        internal static bool CanPay(UnitVariantRecruitCharge charge, string owner, string id, int player)
        {
            try { return charge.CanPay(player); }
            catch (Exception error)
            {
                ReportOnce("can-pay:" + owner + ":" + id, $"AI recruitment charge '{charge}' of {owner}:{id}: CanPay failed ({error.GetType().Name}: {error.Message}); recruits are refused while it fails.");
                return false;
            }
        }

        // Never throws: false when the owner did not charge (the recruit stays).
        internal static bool PayCharge(UnitVariantRecruitCharge charge, string owner, string id, int player, int unitId, uint globalId)
        {
            bool paid;
            try { paid = charge.Pay(player, unitId, globalId); }
            catch (Exception error)
            {
                paid = false;
                ReportOnce("pay:" + owner + ":" + id, $"AI recruitment charge '{charge}' of {owner}:{id}: Pay failed ({error.GetType().Name}: {error.Message}).");
            }
            if (paid) { Interlocked.Increment(ref ChargesPaid); return true; }
            Interlocked.Increment(ref ChargesFailed);
            NativeApiLog.Info(log, $"AI recruit {unitId} of player {player} ({owner}:{id}): '{charge}' was not charged; the recruit stays.");
            return false;
        }

        // ---- game access ----

        // The player's living building of this variant with the lowest ID, 0 when none (or the variant is not registered).
        internal static int FindBuilding(string key, int player)
        {
            if (!UnitVariantValues.TrySplitBuildingKey(key, out string owner, out string id) ||
                !BuildingVariants.TryFind(owner, id, out BuildingVariant variant)) return 0;
            var candidates = new List<(int, bool)>();
            foreach (BuildingVariantMark mark in BuildingVariants.Current.Marks)
            {
                if (!ReferenceEquals(mark.Variant, variant)) continue;
                bool live = BuildingAccess.TryGetById(mark.BuildingId, out GameBuilding* building, out _) && building != null &&
                    building->r_AliveState == AliveState.IsAlive && building->r_GlobalId == mark.GlobalId && building->r_PlayerIdOwner == player;
                candidates.Add((mark.BuildingId, live));
            }
            return UnitVariantRecruitCosts.PickBuilding(candidates);
        }

        // Goods the game takes for a European carrier (one each), from the live native row; empty for other types.
        internal static int[] EuropeanGoods(int type)
        {
            if (module == 0 || type < FirstEuropean || type > LastEuropean) return Array.Empty<int>();
            int* row = (int*)(module + EuropeanGoodsRva + (type - FirstEuropean) * 16);
            var goods = new List<int>(3);
            for (int i = 0; i < 3; i++)
                if (row[i] > 0 && row[i] < UnitVariantRecruitCosts.GoodsCount) goods.Add(row[i]);
            return goods.ToArray();
        }

        private static int Stock(int player, eGoods good) => GamePlayerManagerAPI.Instance.GetGoodAmount(player, good);

        private static int[] Stocks(int player, int[] goods)
        {
            var result = new int[goods.Length];
            for (int i = 0; i < goods.Length; i++) result[i] = Stock(player, (eGoods)goods[i]);
            return result;
        }

        // Takes first, then gives back (the space the game just freed takes the returned goods).
        private static void ApplyGoods(int player, int[] net)
        {
            for (int g = 0; g < net.Length; g++)
                if (net[g] > 0) GamePlayerManagerAPI.Instance.RemoveGood(player, (eGoods)g, net[g]);
            for (int g = 0; g < net.Length; g++)
                if (net[g] < 0 && !GamePlayerManagerAPI.Instance.TryAddGood(player, (eGoods)g, -net[g]))
                {
                    Interlocked.Increment(ref GoodsNotReturned);
                    NativeApiLog.Info(log, $"AI recruit of player {player}: {-net[g]} {(eGoods)g} could not be given back (no storage space).");
                }
        }

        private static void ReportOnce(string key, string text)
        {
            lock (reported) if (!reported.Add(key)) return;
            NativeApiLog.Info(log, text);
        }
    }
}
