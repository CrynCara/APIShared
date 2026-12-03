using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using CrusaderDE;
using Noesis;
using SHCDESE.Interop;
using Member = Platform_Multiplayer.MPLobbyMember;
using Path = System.IO.Path;

namespace APIShared.Automation
{
    internal sealed class SkirmishLobbySetup
    {
        private static readonly FieldInfo SetupField = typeof(FRONT_Multiplayer)
            .GetField("MPsetupData", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly SkirmishSetupPlan plan;
        private readonly FileHeader map;
        private readonly List<Member> opponents = new List<Member>();
        private Member[] participants;
        private int[] ids, starts;
        private int?[] teams;
        private ResolvedAi[] ai;
        private EngineInterface.MultiplayerSetupData setup;

        internal SkirmishLobbySetup(SkirmishSetupPlan plan, FileHeader map)
        {
            this.plan = plan;
            this.map = map;
            int count = plan.Opponents.Length + (plan.Spectator ? 0 : 1);
            if (map.maxPlayers < count)
                throw new InvalidOperationException("The selected map does not support " + count + " participants.");
        }

        internal IEnumerable<AutomationWait> AddOpponents(Func<FRONT_Multiplayer> requireLobby)
        {
            foreach (var slot in plan.Opponents)
            {
                var lobby = requireLobby();
                var before = Members(lobby);
                int? type = slot.Lord.HasValue ? (int)slot.Lord.Value - 1 : (int?)null;
                if (type.HasValue)
                    lobby.SkirmishAIAddClick(type.Value.ToString(CultureInfo.InvariantCulture));
                else
                    AddCustomLord(lobby, slot.CustomLord);

                Member added = null;
                yield return AutomationWait.Until("AI added: " + (slot.CustomLord ?? slot.Lord.ToString()), () =>
                {
                    var now = Members(requireLobby());
                    if (before.Any(member => !now.Contains(member)) || now.Length > before.Length + 1)
                        throw new InvalidOperationException("Unexpected changes to the Skirmish roster.");
                    if (now.Length == before.Length) return false;
                    added = now.Single(member => !before.Contains(member));
                    if (!added.SkirmishMember || added.SkirmishHumanMember ||
                        (type.HasValue ? added.GetLordType() != type.Value || !string.IsNullOrEmpty(added.customLordName)
                            : !string.Equals(added.customLordName, slot.CustomLord, StringComparison.Ordinal)))
                        throw new InvalidOperationException("The lobby added a different AI than requested.");
                    return true;
                });
                opponents.Add(added);
            }
        }

        private static void AddCustomLord(FRONT_Multiplayer lobby, string name)
        {
            // Vanilla's custom-lord command populates the picker and applies its standard AIV/AIC defaults.
            lobby.SkirmishAIAddClick("98");
            var list = lobby.FindName("CustomLordList") as ListView;
            var rows = list?.ItemsSource?.Cast<object>().OfType<FileRow>()
                .Where(row => string.Equals(row.lord?.lordName, name, StringComparison.Ordinal)).ToArray();
            if (rows?.Length != 1)
                throw new InvalidOperationException("Expected exactly one installed custom lord named " + name + ".");
            if (rows[0].lord.aivs.Count == 0 || rows[0].lord.configs.Count == 0)
                throw new InvalidOperationException("The custom lord has no default AIV or AIC: " + name);
            list.SelectedItem = rows[0];
            lobby.ButtonClicked("AddCustomLord");
        }

        internal void Apply(FRONT_Multiplayer lobby)
        {
            var room = lobby.currentLobby;
            var roster = Members(lobby);
            var humans = roster.Where(member => member.SkirmishHumanMember).ToArray();
            if (humans.Length != (plan.Spectator ? 0 : 1) || roster.Length != humans.Length + opponents.Count ||
                opponents.Any(member => !roster.Contains(member)))
                throw new InvalidOperationException("The observed Skirmish roster does not match the request.");
            participants = humans.Concat(opponents).ToArray();
            ids = participants.Select(member => room.getThisPlayerFromSteamID(member.id.m_SteamID)).ToArray();
            if (ids.Any(id => id <= 0 || id > SkirmishSetupRules.MaxPlayers) || ids.Distinct().Count() != ids.Length)
                throw new InvalidOperationException("The final Skirmish player IDs are invalid.");

            setup = ReadSetup(lobby);
            var placements = (plan.Spectator ? Enumerable.Empty<SkirmishSlotPlacement>() : new[] { plan.Human })
                .Concat(plan.Opponents.Select(slot => slot.Placement)).ToArray();
            teams = placements.Select(placement => placement?.Team).ToArray();
            starts = SkirmishSetupRules.AssignStarts(setup.start_keep_location_order, map.keep_locations,
                ids, placements.Select(placement => placement?.StartPosition).ToArray());
            ai = new ResolvedAi[opponents.Count];
            for (int i = 0; i < ai.Length; i++)
            {
                int id = ids[i + humans.Length];
                var selection = lobby.AIVs?[id - 1];
                if (selection == null) throw new InvalidOperationException("The AI selection is unavailable for player " + id + ".");
                ai[i] = new ResolvedAi(plan.Opponents[i], selection, id);
            }

            for (int i = 0; i < ids.Length; i++)
                if (teams[i].HasValue) room.setTeam(participants[i], teams[i].Value);
            Array.Copy(starts, setup.start_keep_location_order, starts.Length);
            GameData.Instance.setKeepOrder(setup.start_keep_location_order);
            foreach (var selection in ai) selection.Apply();
            setup.peacetime = plan.PeaceTimeMinutes ?? setup.peacetime;
            setup.starting_gamespeed = plan.GameSpeed ?? setup.starting_gamespeed;
            setup.autosave = plan.AutosaveMinutes ?? setup.autosave;
            if (plan.StartingGoods.HasValue) setup.starting_goods_level = (int)plan.StartingGoods.Value;
            if (plan.AutoTrade.HasValue) setup.allow_autotrading = plan.AutoTrade.Value ? 1 : 0;
            if (plan.PrebuiltCastles.HasValue)
                setup.advopt_pre_build = plan.PrebuiltCastles.Value ? 1 : 0;
        }

        internal void Verify(FRONT_Multiplayer lobby)
        {
            var roster = Members(lobby);
            var room = lobby.currentLobby;
            if (plan.PrebuiltCastles == true && setup.advanced_skirmish_options == 0)
                throw new InvalidOperationException("Enable advanced Skirmish rules to request prebuilt castles.");
            if (roster.Length != ids.Length || participants.Any(member => !roster.Contains(member)) ||
                !ReferenceEquals(setup, ReadSetup(lobby)) || !starts.SequenceEqual(setup.start_keep_location_order))
                throw new InvalidOperationException("Skirmish participants or start positions changed before Play.");
            for (int i = 0; i < ids.Length; i++)
                if (room.getThisPlayerFromSteamID(participants[i].id.m_SteamID) != ids[i] ||
                    (teams[i].HasValue && room.getTeam(participants[i]) != teams[i].Value))
                    throw new InvalidOperationException("A Skirmish player ID or team changed before Play.");
            foreach (var selection in ai) selection.Verify(lobby);
            if ((plan.PeaceTimeMinutes.HasValue && plan.PeaceTimeMinutes != setup.peacetime) ||
                (plan.GameSpeed.HasValue && plan.GameSpeed != setup.starting_gamespeed) ||
                (plan.AutosaveMinutes.HasValue && plan.AutosaveMinutes != setup.autosave) ||
                (plan.StartingGoods.HasValue && (int)plan.StartingGoods != setup.starting_goods_level) ||
                (plan.PrebuiltCastles.HasValue && plan.PrebuiltCastles != (setup.advopt_pre_build != 0)) ||
                (plan.AutoTrade.HasValue && plan.AutoTrade != (setup.allow_autotrading != 0)))
                throw new InvalidOperationException("A requested Skirmish rule changed before Play.");
        }

        private static Member[] Members(FRONT_Multiplayer lobby) =>
            lobby.currentLobby.members.Where(member => !member.dummyToBeKicked).ToArray();

        private static EngineInterface.MultiplayerSetupData ReadSetup(FRONT_Multiplayer lobby) =>
            SetupField?.GetValue(lobby) as EngineInterface.MultiplayerSetupData ??
                throw new InvalidOperationException("The game's local Skirmish setup is unavailable.");

        private sealed class ResolvedAi
        {
            private readonly FRONT_Multiplayer.MPAIVInfo target;
            private readonly int id;
            private readonly CustomisationFileManager.CustomAIV[] aivs;
            private readonly CustomisationFileManager.CustomLordConfig aic;
            private readonly SkirmishAivSet? shippedSet;
            private readonly int rotation;

            internal ResolvedAi(SkirmishSetupPlan.Ai slot, FRONT_Multiplayer.MPAIVInfo target, int id)
            {
                this.target = target;
                this.id = id;
                int type = slot.Lord.HasValue ? (int)slot.Lord.Value - 1 : -1;
                string name = slot.CustomLord ?? string.Empty;
                if (slot.Aivs != null)
                {
                    var catalog = CustomisationFileManager.Instance.getLordAIVList(type, name);
                    aivs = slot.Aivs.Select(aiv => ResolveAiv(aiv, type, catalog)).ToArray();
                    if (aivs.Select(aiv => (aiv.builtIn, aiv.checksum)).Distinct().Count() != aivs.Length)
                        throw new InvalidOperationException("The same AIV was selected more than once for player " + id + ".");
                    int? fixedIndex = null;
                    if (aivs.Length == 1)
                    {
                        var reference = slot.Aivs[0];
                        // Keep the normal shipped bank and its origin flag when choosing a single shipped variant.
                        // A custom candidate is the first entry in the explicitly imported bank.
                        if (reference.Variant.HasValue) shippedSet = reference.Set;
                        fixedIndex = (reference.Variant ?? 1) - 1;
                    }
                    rotation = SkirmishSetupRules.LobbyRotation(fixedIndex, slot.Rotation);
                }
                if (slot.Aic != null)
                    aic = Find(CustomisationFileManager.Instance.getLordLordList(type, name), slot.Aic,
                        item => item.name, item => item.path, ".lordjson", "AIC");
            }

            internal void Apply()
            {
                if (aivs != null)
                {
                    target.builtIn = shippedSet == SkirmishAivSet.Default;
                    target.community = shippedSet == SkirmishAivSet.Community;
                    target.historical = shippedSet == SkirmishAivSet.Historical;
                    target.aivs.Clear();
                    target.aivs.AddRange(aivs);
                    target.rotation = rotation;
                }
                if (aic != null)
                {
                    target.builtInLord = false;
                    target.lordConfig = aic;
                }
            }

            internal void Verify(FRONT_Multiplayer lobby)
            {
                if (!ReferenceEquals(lobby.AIVs?[id - 1], target) ||
                    (aivs != null && (target.builtIn != (shippedSet == SkirmishAivSet.Default) ||
                        target.community != (shippedSet == SkirmishAivSet.Community) ||
                        target.historical != (shippedSet == SkirmishAivSet.Historical) ||
                        target.rotation != rotation || !aivs.SequenceEqual(target.aivs))) ||
                    (aic != null && (target.builtInLord || !ReferenceEquals(target.lordConfig, aic))))
                    throw new InvalidOperationException("The requested AI configuration changed before Play for player " + id + ".");
            }

            private static CustomisationFileManager.CustomAIV ResolveAiv(SkirmishAiv reference, int targetType,
                IEnumerable<CustomisationFileManager.CustomAIV> catalog)
            {
                if (!reference.Variant.HasValue)
                {
                    var match = Find(catalog, reference.NameOrPath, item => item.AIVName, item => item.path, ".aivjson", "AIV");
                    if (match.data == null || match.data.Length == 0)
                        throw new InvalidOperationException("The selected AIV has no data: " + reference.NameOrPath);
                    return match;
                }
                int variant = reference.Variant.Value;
                bool community = reference.Set == SkirmishAivSet.Community;
                bool historical = reference.Set == SkirmishAivSet.Historical;
                // Vanilla's loader falls back to the default designs for newer lords. Its catalog only
                // publishes the distinct community and historical sets through the Abbot.
                if ((community || historical) && targetType >= (int)AILords.SK_ABBOT)
                    throw new InvalidOperationException("This lord has no separate " + reference.Set + " AIV set.");
                var data = AIVLoader.getAIVData(targetType, variant - 1, community, historical);
                if (data == null || data.Length == 0)
                    throw new InvalidOperationException("The requested shipped AIV is unavailable for this lord.");
                return new CustomisationFileManager.CustomAIV
                {
                    AIVName = reference.Set + " " + variant,
                    builtIn = true,
                    lordType = targetType,
                    checksum = (ulong)(variant + (community ? 50 : historical ? 60 : 0)),
                    data = data
                };
            }

            private static T Find<T>(IEnumerable<T> catalog, string identity,
                Func<T, string> name, Func<T, string> directory, string extension, string kind) where T : class
            {
                bool byPath = Path.IsPathRooted(identity);
                string expected = byPath ? Path.GetFullPath(identity) : identity;
                var matches = (catalog ?? Enumerable.Empty<T>()).Where(item =>
                {
                    if (!byPath) return string.Equals(name(item), expected, StringComparison.Ordinal);
                    // The game catalog stores a directory and an extensionless name as separate fields.
                    string folder = directory(item);
                    return !string.IsNullOrEmpty(folder) && string.Equals(
                        Path.GetFullPath(Path.Combine(folder, name(item) + extension)), expected, StringComparison.OrdinalIgnoreCase);
                }).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException("Expected exactly one game-indexed " + kind + " for " + identity + ".");
                return matches[0];
            }
        }
    }
}
