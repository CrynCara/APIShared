using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using APIShared.Economy;
using APIShared.Internal;
using BepInEx.Logging;
using HarmonyLib;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using APIShared.Simulation;
using APIShared.Units.AiMilitary.Native;

namespace APIShared.Units
{
    // Troop names in AI lord files (.lordjson) and AI recruitment of troop variants (single player and skirmish only).
    //
    // Loading: the game parses a .lordjson with JsonUtility.FromJson<LordRoot> (CustomisationFileManager.ProcessExtendedLordFile)
    // into int fields and drops the whole lord on a parse error. A prefix on JsonUtility.FromJson(string, Type) rewrites string
    // values in the troop fields to type numbers before parsing: a troop variant key or unique bare name (UnitCatalog) becomes its
    // carrier, a game type name (CHIMP_TYPE_ARCHER or ARCHER) its number. The checksum covers names and numbers only, so the
    // file keeps the checksum of the same file written with numbers; real multiplayer sends numbers and is not marked.
    //
    // Recruitment: 0x40740 (one AI player, every 50 ticks) takes idle peasants and sets their pending type (unit +0x922 raw),
    // advancing the list cursors in the player block (0x379ADD0 + p*0x583C: +0x3100 defence, +0x3104 raid, +0x3108 siege wall)
    // before each recruit; moat work and the siege subroles read single fields (UnitVariantRecruitSlots has the map). Right
    // before it the AI tick runs 0x40430 (economy protection) and 0x40230 (bodyguards), each with one single field. The group
    // assignment writes the role (unit +0xA82 raw: 1/4 defence, 2 raid, 5 moat digger, 6 economy protection, 7 bodyguard,
    // 0xA..0x14 the siege subrole). APIShared's AiMarketEvents brackets 0x40740 (Recruitment). Begin snapshots pending peasants
    // and cursors, End finds the new recruits, replays the cursor and marks a recruit when the lord file names a variant there.
    //
    // With the recruitment entries hooked (UnitVariantRecruitNative, 0x1819D0 and 0x190CA0) the decision moves into the native
    // recruit itself. The stubs of AiRaidAdmissionNative (0x40BF3 in 0x40740, 0x402E5 in 0x40230, 0x404F4 in 0x40430) record
    // the source of every recruit they let through (kind, type, moat flag, siege subrole at [rsp+0x30]); DecideRecruit takes
    // that record and reads the cursor the caller has just advanced, so every lord-file field is decided slot-exactly. Only
    // recruits without a record (engineers 0x2EAC0/0x40620, other AI callers, or the stubs not installed) use the share rule.
    // UnitVariantRecruitment applies the variant's building and costs, and End only closes the window. Without the recruit
    // hooks End and the tick scan decide afterwards by the unit's role and charge the cost difference against the carrier's
    // native prices.
    internal static unsafe class UnitVariantLordFiles
    {
        internal static readonly string[] ListFields = { "defensive_troops", "harrasment_troops", "siege_wall_troops" };
        internal static readonly string[] SingleFields = { "siege_moat_troop", "siege_herring_troop", "siege_storm_troop", "siege_cover_troop",
            "siege_shock_troop", "siege_reserve_troop", "moat_digger_type", "economy_protection_type", "bodyguard_type" };
        private const int PlayerBlockRva = 0x379ADD0, PlayerBlockSize = 0x583C, DefenceCursor = 0x3100, RaidCursor = 0x3104, WallCursor = 0x3108;
        // Recruitment role of the player's current 0x40740 call: 0 defence, 1 raid, 2 siege (chosen monthly by 0x2F080).
        private const int RoleOfCall = 0x30F8;
        private const int RoleOffset = 0xA82 - 0x65C; // GameUnit-relative
        private static long module;
        private static ManualLogSource log;
        private static Harmony harmony;
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, LordPlan> Plans = new Dictionary<string, LordPlan>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<long, Snapshot> Open = new Dictionary<long, Snapshot>();
        internal static long Translated, Marked, Considered;
        /// <summary>Counters for game tests (read by reflection): recruit decisions taken slot-exactly from a stub record, per
        /// source (lists, moat work, siege single fields and wall list, bodyguards, economy protection), and by the share rule.</summary>
        internal static long ExactList, ExactMoat, ExactSiege, ExactSiegeWall, ExactBodyguard, ExactEconomyProtection, ExactFixedSiegeType,
            ByShare;
        private static readonly HashSet<int> SeenPlayers = new HashSet<int>();
        // Fallback for AI recruits without a stub record (e.g. engineers): units seen per player (GlobalId),
        // units the 0x40740 observation already decided, and a per player and carrier counter for the share.
        private static readonly Dictionary<int, HashSet<uint>> Known = new Dictionary<int, HashSet<uint>>();
        private static readonly HashSet<uint> Decided = new HashSet<uint>();
        private static readonly Dictionary<(int, int), int> ShareCounter = new Dictionary<(int, int), int>();
        private static object world;
        private static int scanTicks;
        // The player whose 0x40740 call is running on the simulation thread (0 = none), set by Begin and cleared by End.
        private static int windowPlayer, windowThread;

        internal sealed class LordPlan
        {
            internal readonly Dictionary<string, int[]> Numbers = new Dictionary<string, int[]>(StringComparer.Ordinal);
            internal readonly Dictionary<string, (string Owner, string Id)?[]> Variants = new Dictionary<string, (string, string)?[]>(StringComparer.Ordinal);
            internal bool HasVariants;
            // Per carrier type: how many troop-field entries name a variant of it, and which, versus all entries of that carrier.
            internal readonly Dictionary<int, List<(string Owner, string Id)>> VariantEntries = new Dictionary<int, List<(string, string)>>();
            internal readonly Dictionary<int, int> CarrierEntries = new Dictionary<int, int>();
            internal void Count()
            {
                VariantEntries.Clear(); CarrierEntries.Clear();
                foreach (var field in Numbers)
                    for (int i = 0; i < field.Value.Length; i++)
                    {
                        int type = field.Value[i]; if (type <= 0) continue;
                        CarrierEntries[type] = (CarrierEntries.TryGetValue(type, out int n) ? n : 0) + 1;
                        var v = Variants.TryGetValue(field.Key, out var list) && i < list.Length ? list[i] : null;
                        if (!v.HasValue) continue;
                        if (!VariantEntries.TryGetValue(type, out var entries)) VariantEntries[type] = entries = new List<(string, string)>();
                        entries.Add(v.Value);
                    }
            }
        }

        private sealed class Snapshot { internal int Player; internal LordPlan Plan; internal int Defence, Raid, Wall; internal HashSet<int> Pending; }

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase)) return;
            module = context.ModuleHandle.ToInt64();
            harmony = new Harmony(APISharedPlugin.PluginGuid + ".unit-variant-lord-files");
            // UnityEngine.JSONSerializeModule is not referenced at build time; resolve the parser at runtime.
            var target = AccessTools.Method(AccessTools.TypeByName("UnityEngine.JsonUtility"), "FromJson", new[] { typeof(string), typeof(Type) })
                ?? throw new InvalidOperationException("JsonUtility.FromJson(string, Type) not found.");
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(UnitVariantLordFiles), nameof(FromJsonPrefix)));
            if (!AiMarketEvents.TryRegister(APISharedPlugin.PluginGuid, "unit-variants/ai-recruitment", Begin, End, out AiMarketRegistration registration, out string why, 100,
                error => RuntimeHealth.Failure(log, "unit-variants/ai-recruitment", false, "AI variant recruitment failed: " + error.Message)))
                NativeApiLog.Info(log, "AI variant recruitment unavailable: " + why);
            else
            {
                // Registrations start disabled. Begin itself returns early when the player's lord file names no variant.
                registration.SetEnabled(true);
                if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "unit-variants/ai-recruitment-scan", Scan, out string tickError, 100))
                    NativeApiLog.Info(log, "AI variant recruitment scan unavailable: " + tickError);
                NativeApiLog.Info(log, "Troop names in lord files and AI variant recruitment ready.");
            }
        }

        // ---- loading ----
        private static void FromJsonPrefix(ref string json, Type type)
        {
            if (type == null || type.Name != "LordRoot" || json == null || json.IndexOf('"') < 0) return;
            try
            {
                json = Translate(json, null, out int changed);
                if (changed > 0) { Interlocked.Add(ref Translated, changed); NativeApiLog.Info(log, "Lord file: " + changed + " troop name(s) translated to type numbers."); }
            }
            catch (Exception error) { NativeApiLog.Info(log, "Lord file troop names not translated: " + error.Message); }
        }

        private static Regex FieldPattern(string field) =>
            new Regex("\"" + Regex.Escape(field) + "\"\\s*:\\s*(\\[[^\\]]*\\]|\"[^\"]*\"|-?\\d+)", RegexOptions.CultureInvariant);

        // Rewrites names to numbers; fills plan (numbers and variants per position) when given.
        internal static string Translate(string json, LordPlan plan, out int changed)
        {
            int count = 0;
            var entries = UnitIdentityRuntime.Instance.Catalog;
            foreach (string field in ListFields.Concat(SingleFields))
            {
                bool list = Array.IndexOf(ListFields, field) >= 0;
                json = FieldPattern(field).Replace(json, m =>
                {
                    string value = m.Groups[1].Value;
                    string[] items = list && value.StartsWith("[", StringComparison.Ordinal)
                        ? value.Substring(1, value.Length - 2).Split(',') : new[] { value };
                    var numbers = new int[items.Length]; var variants = new (string, string)?[items.Length];
                    var text = new StringBuilder();
                    for (int i = 0; i < items.Length; i++)
                    {
                        string item = items[i].Trim();
                        if (item.StartsWith("\"", StringComparison.Ordinal))
                        {
                            string name = item.Trim('"');
                            numbers[i] = Resolve(entries, name, out variants[i]);
                            count++;
                        }
                        else int.TryParse(item, out numbers[i]);
                        if (i > 0) text.Append(", ");
                        text.Append(numbers[i]);
                    }
                    if (plan != null)
                    {
                        plan.Numbers[field] = numbers; plan.Variants[field] = variants;
                        if (variants.Any(v => v.HasValue)) plan.HasVariants = true;
                    }
                    string result = list && value.StartsWith("[", StringComparison.Ordinal) ? "[" + text + "]" : text.ToString();
                    return m.Value.Substring(0, m.Value.Length - value.Length) + result;
                });
            }
            changed = count;
            return json;
        }

        internal static int Resolve(UnitCatalogEntry[] entries, string name, out (string, string)? variant)
        {
            variant = null;
            if (UnitCatalog.Resolve(entries, name, out UnitCatalogEntry entry, out string reason))
            { variant = (entry.OwnerGuid, entry.VariantId); return entry.NativeType; }
            string upper = name.Trim().ToUpperInvariant();
            if (!upper.StartsWith("CHIMP_TYPE_", StringComparison.Ordinal)) upper = "CHIMP_TYPE_" + upper;
            if (Enum.TryParse(upper, out eChimps type) && type > eChimps.CHIMP_TYPE_NULL && type < eChimps.CHIMP_NUM_TYPES) return (int)type;
            NativeApiLog.Info(log, "Lord file troop name '" + name + "' not found (" + reason + "); 0 used.");
            return 0;
        }

        // Plan of a lord by its file name, read from the custom/extended lord folders on first use.
        private static LordPlan PlanFor(string lordName)
        {
            if (string.IsNullOrWhiteSpace(lordName)) return null;
            lock (Gate)
            {
                if (Plans.TryGetValue(lordName, out LordPlan cached)) return cached;
                LordPlan plan = null;
                try
                {
                    string root = UnityEngine.Application.persistentDataPath;
                    foreach (string dir in new[] { "CustomLords", "ExtendedLords" })
                    {
                        string folder = Path.Combine(root, dir);
                        if (!Directory.Exists(folder)) continue;
                        string file = Directory.GetFiles(folder, lordName + ".lordjson", SearchOption.AllDirectories).FirstOrDefault();
                        if (file == null) continue;
                        plan = new LordPlan();
                        Translate(File.ReadAllText(file), plan, out _);
                        if (!plan.HasVariants) plan = null;
                        else { plan.Count(); NativeApiLog.Info(log, "Lord '" + lordName + "' recruits troop variants: " + string.Join(", ",
                            plan.Variants.Where(f => f.Value.Any(v => v.HasValue)).Select(f => f.Key + "[" + string.Join(",",
                                f.Value.Select(v => v.HasValue ? v.Value.Item2 : "-")) + "]"))); }
                        break;
                    }
                }
                catch (Exception error) { NativeApiLog.Info(log, "Lord file of '" + lordName + "' unreadable: " + error.Message); plan = null; }
                if (plan == null) NativeApiLog.Info(log, "Lord '" + lordName + "': no troop variants in its lord file (or file not found under " +
                    UnityEngine.Application.persistentDataPath + ").");
                Plans[lordName] = plan;
                return plan;
            }
        }

        // ---- recruitment ----
        private static int* Cursor(int player, int offset) => (int*)(module + PlayerBlockRva + (long)player * PlayerBlockSize + offset);

        private static long Begin(AiMarketContext context)
        {
            if (context.Operation != AiMarketOperation.Recruitment || module == 0 || context.PlayerId < 1 || context.PlayerId > 8) return 0;
            UnitVariantBuildingAdmission.Clear(context.PlayerId);
            if (MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer == true) return 0;
            string lordName = GameAIManagerAPI.Instance.GetCustomAILordNameByPlayerId(context.PlayerId);
            if (SeenPlayers.Add(context.PlayerId)) NativeApiLog.Info(log, "AI recruitment of player " + context.PlayerId + ": lord '" + lordName + "'.");
            LordPlan plan = PlanFor(lordName);
            if (plan == null) return 0;
            // List entries naming a variant whose building the player owns may be recruited without the carrier's native building.
            UnitVariantBuildingAdmission.Publish(context.PlayerId, plan);
            var snapshot = new Snapshot { Player = context.PlayerId, Plan = plan, Defence = *Cursor(context.PlayerId, DefenceCursor),
                Raid = *Cursor(context.PlayerId, RaidCursor), Wall = *Cursor(context.PlayerId, WallCursor), Pending = PendingOf(context.PlayerId) };
            lock (Gate) Open[context.InvocationId] = snapshot;
            windowPlayer = context.PlayerId; windowThread = Thread.CurrentThread.ManagedThreadId;
            return context.InvocationId;
        }

        /// <summary>Decision for one AI recruit, taken inside the native recruitment call before the peasant is chosen.</summary>
        internal sealed class RecruitDecision
        {
            internal (string Owner, string Id)? Variant;
            internal string Source;
            // The source came from a stub record: the recruit passed the game's building test or the variant admission table.
            internal bool Recorded;
        }

        // Null: not a lord-file recruit (human, multiplayer, no plan, or no variant of this carrier in the plan).
        internal static RecruitDecision DecideRecruit(int player, int carrier)
        {
            if (module == 0 || player < 1 || player > 8 || carrier <= 0) return null;
            // Taken first, so a record never outlives the recruit it was written for.
            bool recorded = AiRaidAdmissionNative.TakeContext(player, out int kind, out int type, out int moat, out int subrole) && type == carrier;
            if (MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer == true) return null;
            if (!GamePlayerManagerAPI.Instance.IsAIPlayer(player)) return null;
            LordPlan plan = PlanFor(GameAIManagerAPI.Instance.GetCustomAILordNameByPlayerId(player));
            if (plan == null || !plan.VariantEntries.TryGetValue(carrier, out var entries)) return null;
            EnsureWorld();
            var decision = new RecruitDecision();
            if (recorded)
            {
                decision.Recorded = true;
                if (UnitVariantRecruitSlots.TryLocate(kind, moat != 0, *Cursor(player, RoleOfCall), subrole, *Cursor(player, DefenceCursor),
                    *Cursor(player, RaidCursor), *Cursor(player, WallCursor), out string located, out int at))
                {
                    if (located == null)
                    {
                        decision.Source = "siege subrole 0x" + subrole.ToString("X") + " (fixed type)";
                        Interlocked.Increment(ref ExactFixedSiegeType);
                        return decision;
                    }
                    if (ListEntry(plan, located, at, carrier, out var exact))
                    {
                        decision.Variant = exact; decision.Source = UnitVariantRecruitSlots.Describe(located, at);
                        CountExact(located);
                        return decision;
                    }
                }
            }
            else if (windowPlayer == player && windowThread == Thread.CurrentThread.ManagedThreadId)
            {
                // No record (the stubs are not installed): the list cursor of the pass, and moat work only as a guess.
                // 0x40740 advanced the list cursor before calling the recruit: the entry used is cursor - 1.
                int role = *Cursor(player, RoleOfCall);
                string field = role == 0 ? "defensive_troops" : role == 1 ? "harrasment_troops" : null;
                int index = field == null ? -1 : *Cursor(player, role == 0 ? DefenceCursor : RaidCursor) - 1;
                if (field != null && ListEntry(plan, field, index, carrier, out var listed))
                { decision.Variant = listed; decision.Source = field + "[" + index + "]"; return decision; }
                if (role == 0 && ListEntry(plan, "moat_digger_type", 0, carrier, out var digger))
                { decision.Variant = digger; decision.Source = "moat_digger_type"; return decision; }
            }
            decision.Variant = ShareStep(player, carrier, plan, entries);
            decision.Source = "share of carrier " + carrier;
            Interlocked.Increment(ref ByShare);
            return decision;
        }

        private static void CountExact(string field)
        {
            if (field == UnitVariantRecruitSlots.Defence || field == UnitVariantRecruitSlots.Raid) Interlocked.Increment(ref ExactList);
            else if (field == UnitVariantRecruitSlots.MoatDigger) Interlocked.Increment(ref ExactMoat);
            else if (field == UnitVariantRecruitSlots.Wall) Interlocked.Increment(ref ExactSiegeWall);
            else if (field == UnitVariantRecruitSlots.Bodyguard) Interlocked.Increment(ref ExactBodyguard);
            else if (field == UnitVariantRecruitSlots.EconomyProtection) Interlocked.Increment(ref ExactEconomyProtection);
            else Interlocked.Increment(ref ExactSiege);
        }

        private static bool ListEntry(LordPlan plan, string field, int index, int carrier, out (string, string)? variant)
        {
            variant = null;
            if (index < 0 || !plan.Numbers.TryGetValue(field, out int[] numbers) || index >= numbers.Length || numbers[index] != carrier) return false;
            if (plan.Variants.TryGetValue(field, out var list) && index < list.Length) variant = list[index];
            return true;
        }

        // Deterministic share: the count-th recruit of this carrier gets a variant when floor((count+1)*v/t) > floor(count*v/t).
        private static (string, string)? ShareStep(int player, int carrier, LordPlan plan, List<(string Owner, string Id)> entries)
        {
            int total = plan.CarrierEntries[carrier], count = ShareCounter.TryGetValue((player, carrier), out int c) ? c : 0;
            ShareCounter[(player, carrier)] = count + 1;
            return UnitVariantRecruitCosts.SharePick(count, entries.Count, total, out int pick) ? entries[pick] : ((string, string)?)null;
        }

        // Called by the recruit hook for every unit it decided, so the fallback paths leave it alone.
        internal static void RecordDecided(uint globalId)
        {
            Interlocked.Increment(ref Considered);
            lock (Gate) Decided.Add(globalId);
        }

        private static void EnsureWorld()
        {
            object current = MissionLifecycleService.NativeWorld;
            if (ReferenceEquals(current, world)) return;
            lock (Gate) { Known.Clear(); Decided.Clear(); ShareCounter.Clear(); }
            world = current;
        }

        private static HashSet<int> PendingOf(int player)
        {
            var set = new HashSet<int>();
            var units = GameUnitManagerAPI.Instance.GetUnitsAsSpan();
            for (int i = 0; i < units.Length; i++)
                if (units[i].r_ControllableForPlayerId == player && units[i].r_TransformIntoUnitOfType != eChimps.CHIMP_TYPE_NULL) set.Add(i + 1);
            return set;
        }

        private static void End(AiMarketContext context, long token, bool completed, int rawResult)
        {
            if (context.Operation == AiMarketOperation.Recruitment) UnitVariantBuildingAdmission.Clear(context.PlayerId);
            if (token == 0) return;
            Snapshot s;
            lock (Gate) { if (!Open.TryGetValue(token, out s)) return; Open.Remove(token); }
            if (windowPlayer == s.Player) windowPlayer = 0;
            // 0x40430 and 0x40230 run just before the player's next 0x40740 call and read their own slots.
            UnitVariantBuildingAdmission.PublishGuards(s.Player, s.Plan);
            // The recruit hook already decided every recruit of this call.
            if (UnitVariantRecruitNative.IsReady) return;
            var fresh = PendingOf(s.Player); fresh.ExceptWith(s.Pending);
            int d1 = *Cursor(s.Player, DefenceCursor), r1 = *Cursor(s.Player, RaidCursor);
            if (d1 != s.Defence || r1 != s.Raid || fresh.Count > 0)
                NativeApiLog.Info(log, $"AI recruitment call of player {s.Player}: completed {completed}, cursors defence {s.Defence}->{d1}, raid {s.Raid}->{r1}, new pending recruits {fresh.Count} ({string.Join(",", fresh)}).");
            if (!completed || fresh.Count == 0) return;
            int defence = s.Defence, raid = s.Raid, wall = s.Wall;
            foreach (int id in fresh.OrderBy(x => x))
            {
                if (!GameUnitManagerAPI.Instance.TryGetUnitById(id, out GameUnit* unit) || unit == null) continue;
                int carrier = (int)unit->r_TransformIntoUnitOfType, role = *(ushort*)((byte*)unit + RoleOffset);
                (string, string)? variant = null; int index = 0;
                string field = UnitVariantRecruitSlots.FieldOfRole(role);
                if (field == UnitVariantRecruitSlots.Defence) index = Next(s.Plan, field, ref defence);
                else if (field == UnitVariantRecruitSlots.Raid) index = Next(s.Plan, field, ref raid);
                else if (field == UnitVariantRecruitSlots.Wall) index = Next(s.Plan, field, ref wall, UnitVariantRecruitSlots.WallLength);
                Interlocked.Increment(ref Considered);
                lock (Gate) Decided.Add(unit->r_GlobalId);
                if (field != null && s.Plan.Variants.TryGetValue(field, out var list) && index < list.Length) variant = list[index];
                string what = $"AI recruit {id} of player {s.Player}: carrier {carrier}, role 0x{role:X}, {field ?? "unknown field"}[{index}]";
                if (!variant.HasValue) { NativeApiLog.Info(log, what + ": no variant."); continue; }
                var v = variant.Value;
                if (!UnitVariantRecruitment.TryAdmitLate(s.Player, carrier, v.Item1, v.Item2, out UnitVariantRecruitment.LateCharge charge, out string refused))
                { NativeApiLog.Info(log, what + ": " + v.Item1 + ":" + v.Item2 + " not given: " + refused); continue; }
                if (!UnitIdentityRuntime.Instance.TryMarkAs(v.Item1, v.Item2, carrier, id, unit->r_GlobalId, out string reason))
                { NativeApiLog.Info(log, what + ": " + v.Item1 + ":" + v.Item2 + " NOT marked: " + reason); continue; }
                charge.Apply(id, unit->r_GlobalId);
                Interlocked.Increment(ref Marked);
                NativeApiLog.Info(log, what + ": marked as " + v.Item1 + ":" + v.Item2 + ".");
            }
        }

        // Every 25 ticks: new units of AI players whose lord file names variants, not decided by the 0x40740 observation, are
        // marked by the share of variant entries among the lord file's entries of their carrier (deterministic Bresenham order).
        private static bool scanFailed;
        private static void Scan(int tick)
        {
            try { ScanCore(); }
            catch (Exception error)
            {
                if (!scanFailed) { scanFailed = true; NativeApiLog.Info(log, "AI variant recruitment scan failed: " + error); }
            }
        }

        private static void ScanCore()
        {
            if (++scanTicks % 25 != 0 || module == 0 || Plans.Count == 0) return;
            if (scanTicks % 2500 == 0) NativeApiLog.Info(log, "AI variant recruitment scan: " + Plans.Count + " lord plan(s), " + Known.Sum(k => k.Value.Count) + " unit(s) seen.");
            if (MissionLifecycleService.NativeClock?.Context.Mode.IsRealMultiplayer == true) return;
            EnsureWorld();
            if (world == null) return;
            for (int player = 1; player <= 8; player++)
            {
                LordPlan plan;
                lock (Gate) { string name = GameAIManagerAPI.Instance.GetCustomAILordNameByPlayerId(player); if (string.IsNullOrEmpty(name) || !Plans.TryGetValue(name, out plan) || plan == null) continue; }
                if (!Known.TryGetValue(player, out HashSet<uint> known)) Known[player] = known = new HashSet<uint>();
                var units = GameUnitManagerAPI.Instance.GetUnitsAsSpan();
                for (int i = 0; i < units.Length; i++)
                {
                    ref GameUnit u = ref units[i];
                    if (u.r_ControllableForPlayerId != player || u.r_GlobalId == 0 || u.r_AliveState != AliveState.IsAlive) continue;
                    // A recruit keeps its GlobalId when a peasant becomes the carrier: remember units only once they are a carrier.
                    int carrier = u.r_TransformIntoUnitOfType != eChimps.CHIMP_TYPE_NULL ? (int)u.r_TransformIntoUnitOfType : (int)u.r_UnitChimp;
                    if (!plan.VariantEntries.TryGetValue(carrier, out var entries)) continue;
                    if (!known.Add(u.r_GlobalId)) continue;
                    lock (Gate) if (Decided.Contains(u.r_GlobalId)) continue;
                    if (UnitIdentityRuntime.Instance.TryGetAny(i + 1, u.r_GlobalId, out _)) continue;
                    // A single field known by the unit's role (bodyguard, economy protection, moat digger, siege troop) decides
                    // exactly; lists and unknown roles use the share.
                    (string, string)? picked;
                    string single = GameUnitManagerAPI.Instance.TryGetUnitById(i + 1, out GameUnit* row) && row != null
                        ? UnitVariantRecruitSlots.FieldOfRole(*(ushort*)((byte*)row + RoleOffset)) : null;
                    if (single != null && !UnitVariantRecruitSlots.IsList(single) && ListEntry(plan, single, 0, carrier, out var byRole)) picked = byRole;
                    else picked = ShareStep(player, carrier, plan, entries);
                    if (!picked.HasValue) continue;
                    var v = picked.Value;
                    if (!UnitVariantRecruitment.TryAdmitLate(player, carrier, v.Item1, v.Item2, out UnitVariantRecruitment.LateCharge charge, out string refused))
                    { NativeApiLog.Info(log, $"AI unit {i + 1} of player {player} (carrier {carrier}): {v.Item1}:{v.Item2} not given: {refused}"); continue; }
                    if (UnitIdentityRuntime.Instance.TryMarkAs(v.Item1, v.Item2, carrier, i + 1, u.r_GlobalId, out string reason))
                    { charge.Apply(i + 1, u.r_GlobalId); Interlocked.Increment(ref Marked); NativeApiLog.Info(log, $"AI unit {i + 1} of player {player} (carrier {carrier}, outside the recruitment call): marked as {v.Item1}:{v.Item2}."); }
                    else NativeApiLog.Info(log, $"AI unit {i + 1} of player {player} (carrier {carrier}): {v.Item1}:{v.Item2} NOT marked: {reason}");
                }
            }
        }

        // Replays the native list cursor: wrap at 8 or at an empty entry, then advance.
        private static int Next(LordPlan plan, string field, ref int cursor, int length = 8)
        {
            int[] numbers = plan.Numbers.TryGetValue(field, out int[] n) ? n : Array.Empty<int>();
            if (cursor >= length || cursor < 0 || cursor >= numbers.Length || numbers[cursor] == 0) cursor = 0;
            return cursor++;
        }
    }
}
