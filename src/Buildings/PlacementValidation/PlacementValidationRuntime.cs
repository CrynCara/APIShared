using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using APIShared.Internal;
using APIShared.Patching;
using BepInEx.Logging;
using HarmonyLib;
using RedBird.Core.Memory;
using SHCDESE.Detours;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Buildings;
using SHCDESE.Interop;

namespace APIShared.Buildings
{
    internal static class PlacementValidationRuntime
    {
        private const string Owner = "APIShared.PlacementValidation";
        private static readonly Harmony harmony = new Harmony(Owner);
        private static ManualLogSource logger;
        [ThreadStatic] private static Frame<BuildingPlacementValidationEventArgs, BuildingPlacementSnapshot> placement;
        [ThreadStatic] private static Frame<IsGameBuildingAdjacentToOtherEventArgs, BuildingAdjacencySnapshot> adjacency;

        internal static void Initialize(ManualLogSource log)
        {
            logger = log;
            Install("Placement", FindPlacement, ValidatePlacement);
            Install("Adjacency", FindAdjacency, ValidateAdjacency);
        }

        internal static MethodInfo FindPlacement() => FindTarget(
            "c_game_player_build_placement_validator_hook_impl", typeof(long), typeof(IntPtr), typeof(int),
            typeof(int), typeof(int), typeof(eMappers), typeof(int), typeof(byte));

        internal static MethodInfo FindAdjacency() => FindTarget(
            "c_game_is_player_building_within_range_to_same_type_hook_impl", typeof(ulong),
            typeof(NativePointer<GameBuildingManager>), typeof(int), typeof(int), typeof(int), typeof(int), typeof(eStructs));

        private static MethodInfo FindTarget(string name, Type result, params Type[] parameters)
        {
            var target = typeof(BulkBuildingDetours).GetMethod(name, BindingFlags.Public | BindingFlags.Static,
                null, parameters, null);
            if (target == null || target.ReturnType != result)
                throw new MissingMethodException(typeof(BulkBuildingDetours).FullName, name);
            return target;
        }

        private static void Install(string name, Func<MethodInfo> find, Action<List<CodeInstruction>> validate)
        {
            try
            {
                var target = find();
                if (Harmony.GetPatchInfo(target) != null)
                    throw new InvalidOperationException("The Extender wrapper already has a managed patch.");
                validate(PatchProcessor.GetOriginalInstructions(target));
                harmony.Patch(target, prefix: Patch("Begin" + name), finalizer: Patch("End" + name),
                    transpiler: Patch("Transform" + name));
            }
            catch (Exception error)
            {
                RuntimeHealth.Failure(logger, Owner + "/" + name, true,
                    "Effective building " + name.ToLowerInvariant() + " observation is unavailable: " + error.Message);
            }
        }

        private static HarmonyMethod Patch(string name) => new HarmonyMethod(Callback(name));
        private static MethodInfo Callback(string name) => typeof(PlacementValidationRuntime)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

        internal static void ValidatePlacement(List<CodeInstruction> instructions) => FindPlacementSites(instructions);
        internal static void ValidateAdjacency(List<CodeInstruction> instructions) => FindAdjacencySites(instructions);

        private static (int Pre, int Post) FindPlacementSites(List<CodeInstruction> instructions) =>
            FindSites<BuildingPlacementValidationEventArgs>(instructions,
                "c_game_player_build_placement_validator_delegate",
                new[] { "get_PlayerId", "get_TileX", "get_TileY", "get_Mappers", "get_Unknown1", "get_Unknown2" },
                new[] { "get_CustomValidationRules", "get_ForceBlockPlacementState" });

        private static (int Pre, int Post) FindAdjacencySites(List<CodeInstruction> instructions) =>
            FindSites<IsGameBuildingAdjacentToOtherEventArgs>(instructions,
                "c_game_is_player_building_within_range_to_same_type_delegate",
                new[] { "get_PlayerId", "get_TileX", "get_TileY", "get_PotentialRange", "get_Building" },
                new[] { "set_ReturnValue" });

        private static (int Pre, int Post) FindSites<TArgs>(List<CodeInstruction> instructions,
            string originalName, string[] arguments, string[] afterOriginal) where TArgs : EventHookBase
        {
            Type eventType = typeof(TArgs);
            var dispatch = typeof(R3EventHook<TArgs>).GetMethod("Raise", BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { eventType }, null);
            if (dispatch == null || dispatch.ReturnType != typeof(void))
                throw new InvalidOperationException("The Extender event dispatch signature differs.");

            var raises = Enumerable.Range(0, instructions.Count)
                .Where(i => Calls(instructions[i], dispatch)).ToArray();
            if (raises.Length != 2 || raises.Any(i => i + 1 == instructions.Count ||
                instructions[i].labels.Count != 0 || instructions[i].blocks.Count != 0 ||
                instructions[i + 1].blocks.Count != 0) || instructions[raises[0] + 1].labels.Count != 0)
                throw new InvalidOperationException("The expected Pre and Post dispatch boundaries differ.");
            int pre = raises[0], post = raises[1];
            Type originalType = typeof(BulkBuildingDetours).GetNestedType(
                originalName, BindingFlags.Public | BindingFlags.NonPublic);
            var originalCalls = Enumerable.Range(pre + 1, post - pre - 1)
                .Where(i => Calls(instructions[i], originalType, "Invoke")).ToArray();
            if (originalCalls.Length != 1)
                throw new InvalidOperationException("Expected one Original call between Pre and Post.");
            int original = originalCalls[0];
            if (!OrderedCalls(instructions, pre + 1, original, eventType, arguments) ||
                !OrderedCalls(instructions, original + 1, post, eventType, afterOriginal))
                throw new InvalidOperationException("The effective arguments or result handoff differ.");
            if (eventType == typeof(IsGameBuildingAdjacentToOtherEventArgs) &&
                !OrderedCalls(instructions, pre + 1, original, typeof(EventHookBase), new[] { "get_SkipOriginalFunction" }))
                throw new InvalidOperationException("The adjacency cancellation boundary differs.");
            return (pre, post);
        }

        private static bool OrderedCalls(List<CodeInstruction> instructions, int start, int end, Type owner, string[] names)
        {
            int match = 0;
            for (int i = start; i < end && match < names.Length; i++)
                if (Calls(instructions[i], owner, names[match]))
                    match++;
            return match == names.Length;
        }

        private static bool Calls(CodeInstruction code, MethodInfo target) =>
            (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) && Equals(code.operand, target);

        private static bool Calls(CodeInstruction code, Type owner, string name) =>
            owner != null && (code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) &&
            code.operand is MethodInfo method && method.DeclaringType == owner && method.Name == name;

        private static IEnumerable<CodeInstruction> TransformPlacement(IEnumerable<CodeInstruction> input, ILGenerator generator) =>
            SafeTranspiler.Run(APISharedPlugin.PluginGuid, Owner + "/Placement", input, codes =>
            {
                var instructions = codes.ToList();
                return AddObservation(instructions, FindPlacementSites(instructions), generator,
                    typeof(BuildingPlacementValidationEventArgs), nameof(CapturePlacement), nameof(BindPlacementPost), nameof(ClearPlacement));
            }, logger);

        private static IEnumerable<CodeInstruction> TransformAdjacency(IEnumerable<CodeInstruction> input, ILGenerator generator) =>
            SafeTranspiler.Run(APISharedPlugin.PluginGuid, Owner + "/Adjacency", input, codes =>
            {
                var instructions = codes.ToList();
                return AddObservation(instructions, FindAdjacencySites(instructions), generator,
                    typeof(IsGameBuildingAdjacentToOtherEventArgs), nameof(CaptureAdjacency), nameof(BindAdjacencyPost), nameof(ClearAdjacency));
            }, logger);

        private static List<CodeInstruction> AddObservation(List<CodeInstruction> instructions,
            (int Pre, int Post) sites, ILGenerator generator, Type argsType, string capture, string bindPost, string clear)
        {
            LocalBuilder args = generator.DeclareLocal(argsType);
            // A cancelled adjacency call can branch to the instruction after Post; its label stays
            // on that instruction so the cancellation path only runs the invocation finalizer.
            instructions.Insert(sites.Post + 1, new CodeInstruction(OpCodes.Call, Callback(clear)));
            instructions.InsertRange(sites.Post, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Call, Callback(bindPost)) });
            instructions.InsertRange(sites.Pre + 1, new[] {
                new CodeInstruction(OpCodes.Ldloc, args), new CodeInstruction(OpCodes.Call, Callback(capture)) });
            instructions.InsertRange(sites.Pre, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, args) });
            return instructions;
        }

        // Harmony keeps each previous frame on the wrapper invocation's own stack. This handles
        // nested calls and exceptions without allocations, counters, or retaining Pre arguments.
        internal static void BeginPlacement(out Frame<BuildingPlacementValidationEventArgs, BuildingPlacementSnapshot> __state)
        { __state = placement; placement = default; }
        internal static void EndPlacement(Frame<BuildingPlacementValidationEventArgs, BuildingPlacementSnapshot> __state) =>
            placement = __state;
        internal static void CapturePlacement(BuildingPlacementValidationEventArgs args)
        {
            if (args.Phase != EventHookPhase.Pre) return;
            placement.Value = new BuildingPlacementSnapshot(args);
            placement.Captured = true;
        }
        internal static void BindPlacementPost(BuildingPlacementValidationEventArgs args) =>
            placement.Post = args.Phase == EventHookPhase.Post ? args : null;
        internal static void ClearPlacement() => placement = default;

        internal static void BeginAdjacency(out Frame<IsGameBuildingAdjacentToOtherEventArgs, BuildingAdjacencySnapshot> __state)
        { __state = adjacency; adjacency = default; }
        internal static void EndAdjacency(Frame<IsGameBuildingAdjacentToOtherEventArgs, BuildingAdjacencySnapshot> __state) =>
            adjacency = __state;
        internal static void CaptureAdjacency(IsGameBuildingAdjacentToOtherEventArgs args)
        {
            if (args.Phase != EventHookPhase.Pre) return;
            adjacency.Value = new BuildingAdjacencySnapshot(args);
            adjacency.Captured = true;
        }
        internal static void BindAdjacencyPost(IsGameBuildingAdjacentToOtherEventArgs args) =>
            adjacency.Post = args.Phase == EventHookPhase.Post ? args : null;
        internal static void ClearAdjacency() => adjacency = default;

        internal static bool TryGetActivePlacement(out BuildingPlacementSnapshot snapshot)
        {
            bool available = placement.Captured && placement.Post == null;
            snapshot = available ? placement.Value : default;
            return available;
        }

        internal static bool TryGetPlacement(BuildingPlacementValidationEventArgs post, out BuildingPlacementSnapshot snapshot) =>
            TryGet(placement, post, out snapshot);
        internal static bool TryGetAdjacency(IsGameBuildingAdjacentToOtherEventArgs post, out BuildingAdjacencySnapshot snapshot) =>
            TryGet(adjacency, post, out snapshot);

        private static bool TryGet<TArgs, TSnapshot>(Frame<TArgs, TSnapshot> frame, TArgs post, out TSnapshot snapshot)
            where TArgs : EventHookBase
        {
            bool available = frame.Captured && post != null && ReferenceEquals(frame.Post, post);
            snapshot = available ? frame.Value : default;
            return available;
        }

        internal struct Frame<TArgs, TSnapshot> where TArgs : EventHookBase
        {
            internal bool Captured;
            internal TSnapshot Value;
            internal TArgs Post;
        }
    }
}
