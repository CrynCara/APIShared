using System;
using System.Collections.Generic;
using System.Linq;
using SHCDESE.Interop;

namespace APIShared.Automation
{
    /// <summary>Local Skirmish setup. Set optional fields before the automation step begins.</summary>
    public sealed class SkirmishStartOptions
    {
        /// <summary>Creates a setup for a unique map basename or full path and AI slots in addition order.</summary>
        public SkirmishStartOptions(string map, IEnumerable<SkirmishAiSlot> opponents)
        {
            if (string.IsNullOrWhiteSpace(map)) throw new ArgumentException("A map is required.", nameof(map));
            Map = map;
            Opponents = Array.AsReadOnly((opponents ?? throw new ArgumentNullException(nameof(opponents))).ToArray());
        }

        /// <summary>Map basename or full path.</summary>
        public string Map { get; }
        /// <summary>AI slots, in the order in which they are added to the lobby.</summary>
        public IReadOnlyList<SkirmishAiSlot> Opponents { get; }
        /// <summary>Starts with AI players only when true. Otherwise the local human occupies a slot.</summary>
        public bool Spectator { get; set; }
        /// <summary>Optional placement of the local human. Omit in spectator mode.</summary>
        public SkirmishSlotPlacement Human { get; set; }
        /// <summary>Minutes of peace, or null to use the lobby value. Zero explicitly disables peace.</summary>
        public int? PeaceTimeMinutes { get; set; }
        /// <summary>Initial engine speed from 10 through 90, or null to use the lobby value.</summary>
        public int? GameSpeed { get; set; }
        /// <summary>Whether AI starts with completed castles. Enabling this requires advanced Skirmish rules.
        /// Null uses the lobby value.</summary>
        public bool? PrebuiltCastles { get; set; }
        /// <summary>Whether the in-game market permits automatic trading. Null uses the lobby value.</summary>
        public bool? AutoTrade { get; set; }
        /// <summary>Lobby autosave interval in minutes, 0, 5, 10 or 20. Null uses the lobby value.</summary>
        public int? AutosaveMinutes { get; set; }
        /// <summary>Starting goods as shown by the lobby. Null uses the lobby value.</summary>
        public SkirmishStartingGoods? StartingGoods { get; set; }
        /// <summary>Sets the stock Extreme Troops option for this local Skirmish. Null keeps the lobby value.
        /// Explicit values are applied during Unity-thread lobby setup and verified after <see cref="BeforeLaunch"/>
        /// before Play. The engine and map still determine the mission's effective unit capacity.</summary>
        public bool? ExtremeTroops { get; set; }
        /// <summary>Optional synchronous Unity callback after setup and before final validation and Play.</summary>
        public Action BeforeLaunch { get; set; }
    }

    /// <summary>Team and authored map start for one lobby participant.</summary>
    public sealed class SkirmishSlotPlacement
    {
        /// <summary>Creates a placement. Map starts are zero-based and teams are one-based.</summary>
        public SkirmishSlotPlacement(int? startPosition = null, int? team = null)
        {
            if (startPosition.HasValue && (startPosition < 0 || startPosition >= SkirmishSetupRules.MaxPlayers))
                throw new ArgumentOutOfRangeException(nameof(startPosition));
            if (team.HasValue && (team <= 0 || team > SkirmishSetupRules.MaxPlayers))
                throw new ArgumentOutOfRangeException(nameof(team));
            StartPosition = startPosition;
            Team = team;
        }

        /// <summary>Zero-based authored keep slot. Null lets Vanilla choose from unclaimed positions.</summary>
        public int? StartPosition { get; }
        /// <summary>One-based lobby team. Equal teams are allied. Null keeps the lobby assignment.</summary>
        public int? Team { get; }
    }

    /// <summary>A built-in or installed custom opponent and optional per-slot overrides.</summary>
    public sealed class SkirmishAiSlot
    {
        /// <summary>Creates an opponent identified by its built-in lord enum.</summary>
        public SkirmishAiSlot(AILords lord) => Lord = lord;

        /// <summary>Creates an opponent identified by the exact game catalog name of an installed custom lord.</summary>
        public SkirmishAiSlot(string customLord)
        {
            if (string.IsNullOrWhiteSpace(customLord)) throw new ArgumentException("A custom lord name is required.", nameof(customLord));
            CustomLord = customLord;
        }

        /// <summary>Built-in lord, when selected.</summary>
        public AILords? Lord { get; }
        /// <summary>Installed custom lord name, when selected.</summary>
        public string CustomLord { get; }
        /// <summary>Optional team and authored map start.</summary>
        public SkirmishSlotPlacement Placement { get; set; }
        /// <summary>Ordered candidate set. Null uses the lord's current selection. Specify one entry to fix the castle design.</summary>
        public IEnumerable<SkirmishAiv> Aivs { get; set; }
        /// <summary>Optional fixed rotation, in degrees clockwise from the original AIV. Requires a single explicit AIV.</summary>
        public int? AivRotationDegrees { get; set; }
        /// <summary>Exact name or absolute path of an AIC in this lord's game catalog. Null retains the lord's configuration.</summary>
        public string Aic { get; set; }
    }

    /// <summary>A reference to a shipped or game-indexed castle design.</summary>
    public sealed class SkirmishAiv
    {
        /// <summary>References a one-based variant in a built-in set of the selected built-in lord.</summary>
        public SkirmishAiv(int variant, SkirmishAivSet set = SkirmishAivSet.Default)
        {
            if (!Enum.IsDefined(typeof(SkirmishAivSet), set)) throw new ArgumentOutOfRangeException(nameof(set));
            if (variant < 1 || variant > (set == SkirmishAivSet.Historical ? 1 : SkirmishSetupRules.MaxPlayers))
                throw new ArgumentOutOfRangeException(nameof(variant));
            Variant = variant;
            Set = set;
        }

        /// <summary>References a castle design by exact catalog name or absolute path.</summary>
        public SkirmishAiv(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath)) throw new ArgumentException("An AIV reference is required.", nameof(nameOrPath));
            NameOrPath = nameOrPath;
        }

        /// <summary>One-based shipped variant, when selected.</summary>
        public int? Variant { get; }
        /// <summary>Set of the shipped variant.</summary>
        public SkirmishAivSet Set { get; }
        /// <summary>Exact catalog name or absolute path, when selected.</summary>
        public string NameOrPath { get; }
    }

    /// <summary>Sets of castle designs shipped with the game.</summary>
    public enum SkirmishAivSet
    {
        /// <summary>The original castle designs.</summary>
        Default,
        /// <summary>The game's community designs.</summary>
        Community,
        /// <summary>The game's historical design.</summary>
        Historical
    }

    /// <summary>Starting goods levels offered by the Skirmish lobby.</summary>
    public enum SkirmishStartingGoods
    {
        /// <summary>The lowest starting goods setting.</summary>
        Low = 1,
        /// <summary>The middle starting goods setting.</summary>
        Medium,
        /// <summary>The highest starting goods setting.</summary>
        High
    }
}
