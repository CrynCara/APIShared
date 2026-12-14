using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using APIShared.GameModes;
using APIShared.Internal;
using BepInEx.Logging;
using SHCDESE.API;
using SHCDESE.Extensions;
using SHCDESE.Interop;

namespace APIShared.Buildings.Variants
{
    // Building variants named in AI lord files (.lordjson), single player and skirmish only.
    //
    // A lord file may carry a field which the game's JsonUtility ignores, at the top level or inside "lord":
    //   "building_variants": [ { "variant": "<ownerGuid>:<variantId>", "replaces": "STRUCT_BARRACKS_STONE", "nth": 2 } ]
    // In every castle plan of that lord, the nth step (one-based, in plan order) which builds the named native structure
    // becomes the registered building variant. "replaces" is an eStructs or eMappers name, with or without its prefix,
    // and must be the variant's own building type. "nth" defaults to 1.
    //
    // One APIShared planner does this for all lords: it asks the Script Extender for the lord of the plan's AI player (the
    // skirmish setup, which the game fills before the mission loads), reads that lord's file from the custom/extended lord
    // folders and assigns through BuildingVariantPlan.TryAssign. Variants are looked up only through the registry.
    internal static class BuildingVariantLordFiles
    {
        internal const string FieldName = "building_variants", RegistrationId = "lord-files/building-variants";
        internal const int MaximumEntries = 32;
        private static readonly string[] LordFolders = { "CustomLords", "ExtendedLords" };
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Cached> Files = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Reported = new HashSet<string>(StringComparer.Ordinal);
        private static ManualLogSource log;
        private static string root;

        internal readonly struct Entry
        {
            internal Entry(string owner, string id, string replaces, int nth) { Owner = owner; Id = id; Replaces = replaces; Nth = nth; }
            internal readonly string Owner, Id, Replaces;
            internal readonly int Nth;
            public override string ToString() => Owner + ":" + Id + " for " + Replaces + " #" + Nth;
        }

        private sealed class Cached
        {
            internal string Path;
            internal DateTime Stamp;
            internal List<Entry> Entries;
        }

        // On the Unity thread, after the building variant registry.
        internal static void Initialize(ManualLogSource logger)
        {
            log = logger;
            // Unity's path is read here on the main thread; the planner runs on the loading thread.
            root = UnityEngine.Application.persistentDataPath;
            if (BuildingVariants.TryRegisterPlanner(APISharedPlugin.PluginGuid, RegistrationId, Plan, out string reason))
                NativeApiLog.Info(log, "Building variants in AI lord files ready.");
            else NativeApiLog.Info(log, "Building variants in AI lord files unavailable: " + reason);
        }

        // ---- parsing (pure) ----

        private static readonly Regex ListPattern = new Regex("\"" + FieldName + "\"\\s*:\\s*\\[(?<body>[^\\]]*)\\]", RegexOptions.CultureInvariant);
        private static readonly Regex ObjectPattern = new Regex("\\{(?<body>[^{}]*)\\}", RegexOptions.CultureInvariant);
        private static readonly Regex VariantPattern = new Regex("\"variant\"\\s*:\\s*\"(?<v>[^\"]*)\"", RegexOptions.CultureInvariant);
        private static readonly Regex ReplacesPattern = new Regex("\"replaces\"\\s*:\\s*(\"(?<v>[^\"]*)\"|(?<v>-?\\d+))", RegexOptions.CultureInvariant);
        private static readonly Regex NthPattern = new Regex("\"nth\"\\s*:\\s*(?<v>-?\\d+)", RegexOptions.CultureInvariant);

        // Entries of the lord file in file order. Invalid entries are skipped and described in problems.
        internal static List<Entry> Parse(string json, List<string> problems)
        {
            var entries = new List<Entry>();
            if (string.IsNullOrEmpty(json)) return entries;
            Match list = ListPattern.Match(json);
            if (!list.Success)
            {
                if (json.IndexOf("\"" + FieldName + "\"", StringComparison.Ordinal) >= 0) problems?.Add(FieldName + " is not a list of objects.");
                return entries;
            }
            int index = 0;
            foreach (Match item in ObjectPattern.Matches(list.Groups["body"].Value))
            {
                string body = item.Groups["body"].Value, where = FieldName + "[" + index++ + "]: ";
                if (entries.Count >= MaximumEntries) { problems?.Add(where + "more than " + MaximumEntries + " entries; the rest is ignored."); break; }
                Match variant = VariantPattern.Match(body), replaces = ReplacesPattern.Match(body), nth = NthPattern.Match(body);
                if (!variant.Success || !TrySplitKey(variant.Groups["v"].Value, out string owner, out string id))
                { problems?.Add(where + "\"variant\" must be \"<ownerGuid>:<variantId>\"."); continue; }
                if (!replaces.Success || replaces.Groups["v"].Value.Trim().Length == 0)
                { problems?.Add(where + "\"replaces\" names no native structure."); continue; }
                int n = 1;
                if (nth.Success && (!int.TryParse(nth.Groups["v"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 1))
                { problems?.Add(where + "\"nth\" must be 1 or more."); continue; }
                entries.Add(new Entry(owner, id, replaces.Groups["v"].Value.Trim(), n));
            }
            return entries;
        }

        // "<owner>:<id>", split at the first colon; both parts required.
        private static bool TrySplitKey(string key, out string owner, out string id)
        {
            owner = id = null;
            int colon = key == null ? -1 : key.IndexOf(':');
            if (colon <= 0 || colon == key.Length - 1) return false;
            owner = key.Substring(0, colon).Trim();
            id = key.Substring(colon + 1).Trim();
            return owner.Length > 0 && id.Length > 0;
        }

        // An eStructs or eMappers name (prefix optional) or an eStructs number, as the structure it builds.
        internal static bool TryResolveStructure(string name, out eStructs structure)
        {
            structure = eStructs.STRUCT_NULL;
            if (string.IsNullOrWhiteSpace(name)) return false;
            string text = name.Trim().ToUpperInvariant();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
            {
                structure = (eStructs)number;
                return number > 0 && Enum.IsDefined(typeof(eStructs), structure);
            }
            if (text.StartsWith("MAPPER_", StringComparison.Ordinal))
                return TryMapper(text, out structure);
            if (text.StartsWith("STRUCT_", StringComparison.Ordinal))
                return TryStruct(text, out structure);
            return TryStruct("STRUCT_" + text, out structure) || TryMapper("MAPPER_" + text, out structure);
        }

        private static bool TryStruct(string text, out eStructs structure) =>
            Enum.TryParse(text, false, out structure) && Enum.IsDefined(typeof(eStructs), structure) && structure != eStructs.STRUCT_NULL;

        private static bool TryMapper(string text, out eStructs structure)
        {
            structure = eStructs.STRUCT_NULL;
            if (!Enum.TryParse(text, false, out eMappers mapper) || !Enum.IsDefined(typeof(eMappers), mapper)) return false;
            structure = StructureOf((int)mapper);
            return structure != eStructs.STRUCT_NULL;
        }

        // The native structure a castle step's mapper builds (the Script Extender's mirror of the game's conversion).
        internal static eStructs StructureOf(int mapper) => mapper <= 0 ? eStructs.STRUCT_NULL : ((eMappers)mapper).ConvertToEStructs();

        // One-based step of the nth step building the structure, or 0; count tells how many such steps the plan has.
        internal static int FindStep(int stepCount, Func<int, eStructs> structureOfStep, eStructs structure, int nth, out int count)
        {
            count = 0;
            int found = 0;
            for (int step = 1; step <= stepCount; step++)
            {
                if (structureOfStep(step) != structure) continue;
                if (++count == nth) found = step;
            }
            return found;
        }

        // ---- planner ----

        private static void Plan(BuildingVariantPlan plan)
        {
            if (!Applies(out string mode)) return;
            string lord = GameAIManagerAPI.Instance.GetCustomAILordNameByPlayerId(plan.PlayerId);
            if (string.IsNullOrWhiteSpace(lord)) return;
            List<Entry> entries = EntriesOf(lord);
            if (entries.Count == 0) return;
            string who = "lord '" + lord + "'", where = who + ", player " + plan.PlayerId + ", castle " + (plan.LayoutIndex + 1);
            foreach (Entry entry in entries)
            {
                if (!BuildingVariants.TryFind(entry.Owner, entry.Id, out BuildingVariant variant))
                { Once(who + ": building variant " + entry.Owner + ":" + entry.Id + " is not installed; the castle stays Vanilla."); continue; }
                if (!variant.IsEnabled())
                { Once(who + ": building variant " + variant + " is switched off; the castle stays Vanilla."); continue; }
                if (!TryResolveStructure(entry.Replaces, out eStructs structure))
                { Once(who + ": \"replaces\": \"" + entry.Replaces + "\" is no native structure or mapper."); continue; }
                if (structure != variant.BuildingType)
                { Once(who + ": " + variant + " is a " + variant.BuildingType + ", not a " + structure + "; entry ignored."); continue; }
                int step = FindStep(plan.StepCount, s => StructureOf(plan.GetMapper(s)), structure, entry.Nth, out int count);
                if (step == 0)
                { NativeApiLog.Info(log, "Building variants (lord file, " + mode + "): " + where + ": " + count + " step(s) build " + structure + ", #" + entry.Nth + " missing; " + variant + " not assigned."); continue; }
                if (plan.TryAssign(step, variant, (eMappers)plan.GetMapper(step), BuildingVariantPlanAnchor.StepTile, out string reason))
                    NativeApiLog.Info(log, "Building variants (lord file, " + mode + "): " + where + ": step " + step + " (" + structure + " #" + entry.Nth + " of " + count + ") assigned to " + variant + ".");
                else NativeApiLog.Info(log, "Building variants (lord file, " + mode + "): " + where + ": step " + step + " NOT assigned to " + variant + ": " + reason);
            }
        }

        // Single player and skirmish only: lord files are local, so real multiplayer peers could differ. Campaign, missions,
        // tutorial and the map editor have no skirmish lord setup, and a name left from an earlier setup must not apply.
        private static bool Applies(out string mode)
        {
            GameModeSnapshot snapshot = GameModeHelper.Capture();
            mode = snapshot.Kind.ToString();
            if (snapshot.IsRealMultiplayer) return false;
            switch (snapshot.Kind)
            {
                case GameModeKind.MapEditor:
                case GameModeKind.Campaign:
                case GameModeKind.StandaloneMission:
                case GameModeKind.Tutorial:
                    return false;
                default: return true;
            }
        }

        // The lord's entries; the file is read again when it changed.
        private static List<Entry> EntriesOf(string lord)
        {
            lock (Gate)
            {
                try
                {
                    Files.TryGetValue(lord, out Cached cached);
                    string path = cached != null && File.Exists(cached.Path) ? cached.Path : FindLordFile(lord);
                    if (path == null) { Files.Remove(lord); return new List<Entry>(); }
                    DateTime stamp = File.GetLastWriteTimeUtc(path);
                    if (cached != null && cached.Path == path && cached.Stamp == stamp) return cached.Entries;
                    var problems = new List<string>();
                    List<Entry> entries = Parse(File.ReadAllText(path), problems);
                    foreach (string problem in problems) NativeApiLog.Info(log, "Lord file of '" + lord + "': " + problem);
                    if (entries.Count != 0)
                        NativeApiLog.Info(log, "Lord '" + lord + "' names building variants: " + string.Join("; ", entries.Select(e => e.ToString())) + ".");
                    Files[lord] = new Cached { Path = path, Stamp = stamp, Entries = entries };
                    return entries;
                }
                catch (Exception error)
                {
                    Once("Lord file of '" + lord + "' unreadable for building variants: " + error.Message);
                    return new List<Entry>();
                }
            }
        }

        private static string FindLordFile(string lord)
        {
            if (string.IsNullOrEmpty(root) || lord.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            foreach (string folder in LordFolders)
            {
                string directory = Path.Combine(root, folder);
                if (!Directory.Exists(directory)) continue;
                string file = Directory.GetFiles(directory, lord + ".lordjson", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (file != null) return file;
            }
            return null;
        }

        private static void Once(string text)
        {
            lock (Reported) if (!Reported.Add(text)) return;
            NativeApiLog.Info(log, "Building variants: " + text);
        }
    }
}
