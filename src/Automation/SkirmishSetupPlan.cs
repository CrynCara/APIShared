using System;
using System.Collections.Generic;
using System.Linq;
using SHCDESE.API;
using SHCDESE.Interop;

namespace APIShared.Automation
{
    internal sealed class SkirmishSetupPlan
    {
        internal sealed class Ai
        {
            internal readonly AILords? Lord;
            internal readonly string CustomLord;
            internal readonly SkirmishSlotPlacement Placement;
            internal readonly SkirmishAiv[] Aivs;
            internal readonly int? Rotation;
            internal readonly string Aic;

            internal Ai(SkirmishAiSlot slot)
            {
                if (slot == null) throw new ArgumentException("An AI slot is null.");
                if (slot.Lord.HasValue && !SkirmishSetupRules.IsBuiltIn(slot.Lord.Value))
                    throw new ArgumentException("Invalid built-in lord: " + slot.Lord);
                Lord = slot.Lord;
                CustomLord = slot.CustomLord;
                Placement = slot.Placement;
                Aivs = slot.Aivs?.Take(GameAIVManagerAPI.MAX_AIV_VARIANTS_PER_BANK + 1).ToArray();
                Rotation = slot.AivRotationDegrees;
                Aic = slot.Aic;
                if (Aivs != null && (Aivs.Length == 0 || Aivs.Length > GameAIVManagerAPI.MAX_AIV_VARIANTS_PER_BANK ||
                    Aivs.Any(aiv => aiv == null || (!Lord.HasValue && aiv.Variant.HasValue))))
                    throw new ArgumentException("Provide a nonempty supported AIV candidate set for the chosen lord.");
                if (Rotation.HasValue && (Aivs?.Length != 1 ||
                    (Rotation != 0 && Rotation != 90 && Rotation != 180 && Rotation != 270)))
                    throw new ArgumentException("A fixed 0, 90, 180 or 270 degree rotation requires exactly one AIV.");
                if (Aic != null && string.IsNullOrWhiteSpace(Aic))
                    throw new ArgumentException("The AIC reference is empty.");
            }
        }

        internal readonly string Map;
        internal readonly Ai[] Opponents;
        internal readonly bool Spectator;
        internal readonly SkirmishSlotPlacement Human;
        internal readonly int? PeaceTimeMinutes, GameSpeed, AutosaveMinutes;
        internal readonly bool? PrebuiltCastles, AutoTrade;
        internal readonly SkirmishStartingGoods? StartingGoods;
        private readonly int? extremeTroopsFlag;
        internal readonly Action BeforeLaunch;

        internal SkirmishSetupPlan(SkirmishStartOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            Map = options.Map;
            Spectator = options.Spectator;
            Human = options.Human;
            PeaceTimeMinutes = options.PeaceTimeMinutes;
            GameSpeed = options.GameSpeed;
            AutosaveMinutes = options.AutosaveMinutes;
            PrebuiltCastles = options.PrebuiltCastles;
            AutoTrade = options.AutoTrade;
            StartingGoods = options.StartingGoods;
            bool? extremeTroops = options.ExtremeTroops;
            if (extremeTroops.HasValue)
                extremeTroopsFlag = extremeTroops.Value ? 1 : 0;
            BeforeLaunch = options.BeforeLaunch;
            int humans = Spectator ? 0 : 1;
            if (Spectator && Human != null) throw new ArgumentException("Spectator mode has no human slot.", nameof(options));
            int players = humans + options.Opponents.Count;
            if (players < 2 || players > SkirmishSetupRules.MaxPlayers)
                throw new ArgumentException("A local Skirmish requires two through eight participants.", nameof(options));
            if (PeaceTimeMinutes < 0 || PeaceTimeMinutes > 60)
                throw new ArgumentOutOfRangeException(nameof(options), "Choose peace time from 0 through 60 minutes.");
            // Vanilla applies the starting speed before the first PlayState exposes spectator mode.
            if (GameSpeed < 10 || GameSpeed > 90)
                throw new ArgumentOutOfRangeException(nameof(options), "The requested speed is outside the engine's Skirmish range.");
            if (AutosaveMinutes.HasValue && AutosaveMinutes != 0 && AutosaveMinutes != 5 &&
                AutosaveMinutes != 10 && AutosaveMinutes != 20)
                throw new ArgumentOutOfRangeException(nameof(options), "Choose autosave 0, 5, 10 or 20 minutes.");
            if (StartingGoods.HasValue && !Enum.IsDefined(typeof(SkirmishStartingGoods), StartingGoods.Value))
                throw new ArgumentOutOfRangeException(nameof(options), "Choose a lobby starting goods level.");
            Opponents = options.Opponents.Select(slot => new Ai(slot)).ToArray();
            var positions = Opponents.Select(ai => ai.Placement?.StartPosition).Append(Human?.StartPosition)
                .Where(slot => slot.HasValue).ToArray();
            if (positions.Distinct().Count() != positions.Length)
                throw new ArgumentException("Two participants request the same start position.", nameof(options));
        }

        internal void ApplyRules(EngineInterface.MultiplayerSetupData setup)
        {
            if (extremeTroopsFlag.HasValue)
                setup.extreme_troops = extremeTroopsFlag.Value;
            setup.peacetime = PeaceTimeMinutes ?? setup.peacetime;
            setup.starting_gamespeed = GameSpeed ?? setup.starting_gamespeed;
            setup.autosave = AutosaveMinutes ?? setup.autosave;
            if (StartingGoods.HasValue) setup.starting_goods_level = (int)StartingGoods.Value;
            if (AutoTrade.HasValue) setup.allow_autotrading = AutoTrade.Value ? 1 : 0;
            if (PrebuiltCastles.HasValue)
                setup.advopt_pre_build = PrebuiltCastles.Value ? 1 : 0;
        }

        internal void VerifyRules(EngineInterface.MultiplayerSetupData setup)
        {
            if ((extremeTroopsFlag.HasValue && extremeTroopsFlag != setup.extreme_troops) ||
                (PeaceTimeMinutes.HasValue && PeaceTimeMinutes != setup.peacetime) ||
                (GameSpeed.HasValue && GameSpeed != setup.starting_gamespeed) ||
                (AutosaveMinutes.HasValue && AutosaveMinutes != setup.autosave) ||
                (StartingGoods.HasValue && (int)StartingGoods != setup.starting_goods_level) ||
                (PrebuiltCastles.HasValue && PrebuiltCastles != (setup.advopt_pre_build != 0)) ||
                (AutoTrade.HasValue && AutoTrade != (setup.allow_autotrading != 0)))
                throw new InvalidOperationException("A requested Skirmish rule changed before Play.");
        }
    }

    internal static class SkirmishSetupRules
    {
        // The managed Lobby and its native Skirmish setup have eight addressable participants/keep slots.
        internal const int MaxPlayers = GamePlayerManagerAPI.MAX_PLAYERS;
        internal const int Unassigned = -10; // Vanilla's empty keep slot.
        internal static bool IsBuiltIn(AILords lord) => Enum.IsDefined(typeof(AILords), lord) &&
            lord > AILords.SK_NULL && lord < AILords.SK_X1;

        internal static int[] AssignStarts(int[] current, int[,] mapPositions, int[] playerIds, int?[] positions)
        {
            if (current?.Length != MaxPlayers || mapPositions == null || mapPositions.GetLength(0) < MaxPlayers ||
                mapPositions.GetLength(1) < 2)
                throw new InvalidOperationException("The map's start position table is unavailable.");
            var available = Enumerable.Range(0, MaxPlayers).Where(slot => mapPositions[slot, 0] >= 0).ToArray();
            if (available.Length < playerIds.Length)
                throw new InvalidOperationException("The map does not have enough authored start positions.");
            var result = Enumerable.Repeat(Unassigned, MaxPlayers).ToArray();
            for (int i = 0; i < playerIds.Length; i++)
            {
                if (!positions[i].HasValue) continue;
                int slot = positions[i].Value;
                if (!available.Contains(slot) || result[slot] != Unassigned)
                    throw new InvalidOperationException("Unavailable authored start position: " + slot + ".");
                result[slot] = playerIds[i] - 1;
            }
            for (int i = 0; i < playerIds.Length; i++)
            {
                if (positions[i].HasValue) continue;
                // Keep Vanilla's assignment where possible. An explicit pin may have displaced it.
                int previous = Array.IndexOf(current, playerIds[i] - 1);
                int slot = available.Contains(previous) && result[previous] == Unassigned
                    ? previous : available.First(candidate => result[candidate] == Unassigned);
                result[slot] = playerIds[i] - 1;
            }
            return result;
        }

        // StartSkirmishGame projects -1 - rotation into the native selector. A nonnegative selector fixes
        // the candidate. Adding 100 through 400 also fixes its orientation.
        internal static int LobbyRotation(int? candidateIndex, int? degrees) => candidateIndex.HasValue
            ? -1 - candidateIndex.Value - (degrees.HasValue ? (degrees.Value / 90 + 1) * 100 : 0)
            : 0;
    }
}
