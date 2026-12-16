using System;
using System.Collections.Generic;
using System.Linq;
using SHCDESE.Interop;

namespace APIShared.Units
{
    /// <summary>A troop variant's own values where they differ from its native carrier (the variant's "type row").
    /// Null keeps the carrier's value. Values apply to every unit marked as the variant, on every peer alike.</summary>
    /// <remarks>Projectile values are the damage one hit of that projectile class does to the variant before the game's
    /// modifiers (player bonus, flight height, special cases), in the same units as the game's per-type tables
    /// (e.g. arrow against a knight 150, a heavy camel 250, a pikeman 1000). The game's final damage is scaled by
    /// variant value / carrier value, so every native modifier and other mods' multipliers still apply.</remarks>
    public sealed class UnitVariantValues
    {
        /// <summary>Highest accepted damage value.</summary>
        public const int MaximumDamage = 100000;
        /// <summary>Damage of one archer arrow (projectile type 1).</summary>
        public int? ArrowDamageTaken { get; set; }
        /// <summary>Damage of one crossbow bolt (and the game's other non-siege bolts).</summary>
        public int? BoltDamageTaken { get; set; }
        /// <summary>Damage of one slinger stone (projectile type 33).</summary>
        public int? SlingDamageTaken { get; set; }
        /// <summary>Damage of one thrown javelin/lance (projectile type 38).</summary>
        public int? JavelinDamageTaken { get; set; }

        /// <summary>Highest accepted speed step.</summary>
        public const int MaximumSpeed = 20;
        /// <summary>Walking speed step as in the game's per-type table (lower is faster: archer 1, heavy camel 2, slowest 6).
        /// Applied as a difference to the carrier's step whenever the game computes the step for a new tile, so terrain,
        /// height and the carrier's running/state changes still add on top. Minimum effective step 1.</summary>
        public int? Speed { get; set; }

        /// <summary>Highest accepted attack range.</summary>
        public const int MaximumAttackRange = 200;
        /// <summary>Ranged attack reach in the game's range units, as in its per-projectile range table (archer arrow 54,
        /// crossbow bolt 54, slinger stone 22). Replaces the carrier's reach in the target search and in the
        /// "ammunition and target in reach" check. The projectile class stays the carrier's; for ballistic projectiles
        /// (arrows, bolts, stones, javelins: the game's flight classes 0, 6 and 9) the launch speed is scaled so that the
        /// flight reach keeps the carrier's ratio to its range (launch * sqrt(variant range / native range of the
        /// projectile)) and is raised further when a shot needs more, with the Script Extender's per-type range formula.
        /// Has no effect on carriers without a ranged attack.</summary>
        /// <remarks>Unit: one map tile. The game compares the squared Euclidean distance between the shooter's and the
        /// target's tile coordinates (world position / 8) with range squared. The map grid runs diagonally on the isometric
        /// screen, so along a screen-horizontal or screen-vertical line a range of R reaches about R * 1.41 tiles counted
        /// on screen (range 10: about 14 tiles), along the grid axes exactly R tiles. Range 1 reaches only the four
        /// orthogonally adjacent tiles.</remarks>
        public int? AttackRange { get; set; }

        /// <summary>Highest accepted pathfinding type (exclusive): the game's unit type count.</summary>
        public const int PathfindingTypeCount = 89;
        /// <summary>Native unit type (eChimps value 1..88) whose pathfinding rules the variant uses instead of its carrier's:
        /// the pathfinding profile (large or default), the connection-class permissions (ladders and the other passage
        /// classes), the ladder mode of the path-component search and the per-tile surface check (large units may not
        /// enter walls and building tiles). Example: a camel variant with the spearman's type may climb ladders and walk on
        /// walls; a pikeman variant with the archer's type may climb ladders. Every other type rule (animations, combat,
        /// orders) stays the carrier's.</summary>
        /// <remarks>Plans already computed keep their route; new path requests use the variant's rules. The ladder mode
        /// is published with the mark and reconciled as live unit state changes. When the mark is removed, the previous
        /// value is restored if the same live unit still holds the value written by this service. The Script Extender's per-type surface-check bypass
        /// still applies when the variant's type and its carrier share the same surface class; otherwise the variant's type
        /// decides.</remarks>
        public int? PathfindingAs { get; set; }

        /// <summary>Building variant in which AI players recruit the variant: the full key "&lt;ownerGuid&gt;:&lt;variantId&gt;" of a
        /// registered <see cref="APIShared.Buildings.Variants.BuildingVariant"/> (split at the first ':'). Null recruits in the
        /// carrier's native building.</summary>
        /// <remarks>Applies to AI recruitment from lord files only (single player and skirmish). An AI player gets the variant only
        /// while it owns a living building marked with this variant; otherwise the recruit stays the plain carrier. A recruit of a
        /// gold-only carrier (mercenary, Arabian, Bedouin and support types) walks to that building (the player's lowest building
        /// ID). A European carrier (archer to knight) walks to a parade tile around that building's entrance (its access tile or footprint centre for buildings without
        /// one) instead of its barracks parade place (each unit its own walkable tile, ring by ring in unit ID order), and its periodic return to the parade place
        /// goes there as well, for every AI-owned unit of the variant while the player owns such a building (otherwise the barracks
        /// again). Every troop field of the lord file is read slot-exactly (defensive_troops, harrasment_troops, moat_digger_type,
        /// the siege troop fields and siege_wall_troops, bodyguard_type, economy_protection_type), and an entry naming the variant
        /// is recruited even when the player owns none of the carrier's native buildings (barracks, mercenary post, Bedouin
        /// palisade), as long as it owns this building (European carriers only while APIShared's parade target hook is
        /// installed). Moat work still needs one of those native buildings of any kind, as the game asks for it before it reads
        /// the digger type. Human recruitment stays with the variant's owner.</remarks>
        public string RecruitBuilding { get; set; }

        /// <summary>Highest accepted recruitment gold and goods amount.</summary>
        public const int MaximumRecruitCost = 100000;
        /// <summary>Gold an AI player pays for one recruit of the variant instead of the carrier's price. Null keeps the price the
        /// game charges for the carrier.</summary>
        /// <remarks>An AI player that cannot pay is refused the recruit, as the game refuses a broke AI.</remarks>
        public int? RecruitGold { get; set; }
        /// <summary>Goods an AI player pays for one recruit of the variant instead of the carrier's goods (each good at most once;
        /// gold is <see cref="RecruitGold"/>). Null keeps the carrier's goods; an empty list makes the recruit free of goods.</summary>
        /// <remarks>Applied to the confirmed recruit. Explicit variant goods replace the carrier's materials for this
        /// attempt. The game retains the carrier's horse requirement.</remarks>
        public IReadOnlyList<UnitVariantGoodsCost> RecruitGoods { get; set; }
        /// <summary>An owner-provided cost an AI player pays for one recruit of the variant on top of <see cref="RecruitGold"/> and
        /// <see cref="RecruitGoods"/>, for anything that is not a native good (for example a mod's own stock). Null charges nothing more.</summary>
        /// <remarks>Applies where the other AI recruitment values apply (lord-file recruitment, single player and skirmish). See
        /// <see cref="UnitVariantRecruitCharge"/> for when the callbacks run and what they may do.</remarks>
        public UnitVariantRecruitCharge RecruitCharge { get; set; }

        /// <summary>Voice bank the variant speaks with instead of its carrier's: a native bank key from
        /// <see cref="APIShared.Audio.UnitVoiceCatalog.VoiceBanks"/> (for example "assassin"), or an owner bank
        /// "&lt;ownerGuid&gt;:&lt;bankId&gt;" registered with <see cref="APIShared.Audio.UnitVoiceBanks"/>. Null keeps the carrier's voice.</summary>
        /// <remarks>Presentation only, on every peer alike. Replaces selection and order voices (troop dispatcher, including
        /// engineer actions inside it) when the selected units of the voiced type are mostly this variant, and the spearman's ladder
        /// push of a marked unit (see <see cref="APIShared.Audio.UnitVoiceSource.UnitId"/>). A native bank answers with its cue of the
        /// same situation and position; an owner bank with its line for that situation. Situations the target lacks, recruitment
        /// acknowledgements, death and pain sounds keep the carrier's sound. Mod callbacks of UnitVoiceEvents with a higher order
        /// can still choose another target.</remarks>
        public string VoiceBank { get; set; }

        internal UnitVariantValues Copy()
        {
            var copy = (UnitVariantValues)MemberwiseClone();
            if (RecruitGoods != null) copy.RecruitGoods = RecruitGoods.ToArray();
            return copy;
        }

        internal bool HasRecruitment => RecruitBuilding != null || RecruitGold.HasValue || RecruitGoods != null || RecruitCharge != null;
        internal bool HasRecruitCosts => RecruitGold.HasValue || RecruitGoods != null || RecruitCharge != null;

        internal bool IsEmpty => !Speed.HasValue && !AttackRange.HasValue && !PathfindingAs.HasValue && !ArrowDamageTaken.HasValue &&
            !BoltDamageTaken.HasValue && !SlingDamageTaken.HasValue && !JavelinDamageTaken.HasValue && !HasRecruitment && VoiceBank == null;

        // Splits a building variant key at its first ':'.
        internal static bool TrySplitBuildingKey(string key, out string owner, out string id)
        {
            owner = id = null;
            int at = key == null ? -1 : key.IndexOf(':');
            if (at <= 0 || at >= key.Length - 1) return false;
            owner = key.Substring(0, at); id = key.Substring(at + 1);
            return true;
        }

        private static bool IsNativeBank(string key)
        {
            foreach (var bank in APIShared.Audio.UnitVoiceCatalog.VoiceBanks)
                if (string.Equals(bank.Key, key, StringComparison.Ordinal)) return true;
            return false;
        }

        internal bool Validate(out string reason)
        {
            foreach (int? value in new[] { ArrowDamageTaken, BoltDamageTaken, SlingDamageTaken, JavelinDamageTaken })
                if (value.HasValue && (value.Value < 0 || value.Value > MaximumDamage))
                { reason = "Damage values must be 0 to " + MaximumDamage + "."; return false; }
            if (Speed.HasValue && (Speed.Value < 1 || Speed.Value > MaximumSpeed))
            { reason = "Speed must be 1 to " + MaximumSpeed + "."; return false; }
            if (AttackRange.HasValue && (AttackRange.Value < 1 || AttackRange.Value > MaximumAttackRange))
            { reason = "Attack range must be 1 to " + MaximumAttackRange + "."; return false; }
            if (PathfindingAs.HasValue && (PathfindingAs.Value < 1 || PathfindingAs.Value >= PathfindingTypeCount))
            { reason = "Pathfinding type must be 1 to " + (PathfindingTypeCount - 1) + "."; return false; }
            if (RecruitBuilding != null && !TrySplitBuildingKey(RecruitBuilding, out _, out _))
            { reason = "The recruitment building must be a building variant key \"<ownerGuid>:<variantId>\"."; return false; }
            if (VoiceBank != null && !APIShared.Audio.UnitVoiceAttribution.ValidBankName(VoiceBank, IsNativeBank, out _))
            { reason = "The voice bank must be a native bank key of UnitVoiceCatalog.VoiceBanks or \"<ownerGuid>:<bankId>\"."; return false; }
            if (RecruitGold.HasValue && (RecruitGold.Value < 0 || RecruitGold.Value > MaximumRecruitCost))
            { reason = "Recruitment gold must be 0 to " + MaximumRecruitCost + "."; return false; }
            if (RecruitGoods != null)
            {
                var seen = new HashSet<eGoods>();
                foreach (UnitVariantGoodsCost cost in RecruitGoods)
                {
                    if (!UnitVariantGoodsCost.IsPayable(cost.Good))
                    { reason = "Recruitment goods must be stored goods other than gold."; return false; }
                    if (cost.Amount < 1 || cost.Amount > MaximumRecruitCost)
                    { reason = "Recruitment goods amounts must be 1 to " + MaximumRecruitCost + "."; return false; }
                    if (!seen.Add(cost.Good)) { reason = "Each recruitment good may be listed once."; return false; }
                }
            }
            reason = string.Empty; return true;
        }
    }

    /// <summary>A deterministic, owner-provided reservation for one local AI recruit.</summary>
    public sealed class UnitVariantRecruitReservation
    {
        /// <summary>Commits the reservation to the marked unit, or releases it when recruitment did not take place.
        /// Exactly one callback runs on the simulation thread. Both callbacks must complete without throwing.</summary>
        public UnitVariantRecruitReservation(Action<int, uint> commit, Action release)
        {
            Commit = commit ?? throw new ArgumentNullException(nameof(commit));
            Release = release ?? throw new ArgumentNullException(nameof(release));
        }

        internal Action<int, uint> Commit { get; }
        internal Action Release { get; }
    }

    /// <summary>An owner-provided AI recruitment cost. Reserve before the game takes a peasant.</summary>
    public sealed class UnitVariantRecruitCharge
    {
        /// <summary>The callback reserves stock for a player and returns null for insufficient stock.
        /// It runs under the engine monitor and must leave stock unchanged on refusal or exception.</summary>
        public UnitVariantRecruitCharge(string description, Func<int, UnitVariantRecruitReservation> reserve)
        {
            Reserve = reserve ?? throw new ArgumentNullException(nameof(reserve));
            Description = string.IsNullOrWhiteSpace(description) ? "custom cost" : description;
        }

        /// <summary>Text describing the required stock.</summary>
        public string Description { get; }
        internal Func<int, UnitVariantRecruitReservation> Reserve { get; }

        /// <summary>Text form for diagnostics.</summary>
        public override string ToString() => Description;
    }

    /// <summary>One good and its amount in a troop variant's recruitment costs (<see cref="UnitVariantValues.RecruitGoods"/>).</summary>
    public readonly struct UnitVariantGoodsCost
    {
        /// <summary>Creates a goods cost.</summary>
        public UnitVariantGoodsCost(eGoods good, int amount) { Good = good; Amount = amount; }
        /// <summary>The stored good (wood to metal armour, not gold).</summary>
        public eGoods Good { get; }
        /// <summary>Amount taken per recruit, 1 or more.</summary>
        public int Amount { get; }
        /// <summary>Text form, for logs.</summary>
        public override string ToString() => Amount + " " + Good;
        internal static bool IsPayable(eGoods good) => good > eGoods.STORED_NULL && good < eGoods.Count && good != eGoods.STORED_GOLD;
    }
}
