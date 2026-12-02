using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Units;

namespace APIShared.ScriptExtenderFixes
{
    internal static class PooledInterpolateEventDelivery
    {
        private const BindingFlags InternalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly Type HookType = typeof(R3EventHook<UnitUnityVisualInterpolateEventArgs>);
        private static readonly MethodInfo Rent = HookType.GetMethod("RentArgs", InternalInstance);
        private static readonly MethodInfo Return = HookType.GetMethod("ReturnArgs", InternalInstance);
        private static readonly MethodInfo HasSubscribers = HookType.GetProperty("HasSubscribers", InternalInstance)?.GetGetMethod(true);
        private static readonly MethodInfo Raise = HookType.GetMethod("Raise", InternalInstance);
        private static readonly MethodInfo Reset = typeof(UnitUnityVisualInterpolateEventArgs).GetMethod("Reset", InternalInstance,
            null, new[] { typeof(EventHookPhase), typeof(Chimp) }, null);
        private static readonly FieldInfo Publisher = typeof(UnitR3EventHooks).GetField(nameof(UnitR3EventHooks.OnUnitUnityVisualInterpolate));

        internal static bool UsesPooledArgs(IEnumerable<CodeInstruction> instructions) =>
            Rent != null && instructions.Any(instruction => instruction.Calls(Rent));

        internal static CodeInstruction Validate(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.Where(instruction => instruction.opcode != OpCodes.Nop).ToList();
            int hasSubscribers = UniqueCall(body, HasSubscribers);
            int rent = UniqueCall(body, Rent);
            int raise = UniqueCall(body, Raise);
            int returned = UniqueCall(body, Return);
            if (hasSubscribers < 3 || rent <= hasSubscribers || raise < rent + 7 || returned < raise + 7 ||
                returned + 1 >= body.Count || body[raise].blocks.Count != 0)
                throw new InvalidOperationException("Extender interpolate hook lacks the audited pooled delivery and release sites");

            int hookLocal = LoadedLocal(body[raise - 2]);
            int argsLocal = LoadedLocal(body[raise - 1]);
            var publisher = body[hasSubscribers - 3];
            if (hookLocal < 0 || argsLocal < 0 || hookLocal == argsLocal ||
                publisher.opcode != OpCodes.Ldsfld || !Equals(publisher.operand, Publisher) ||
                !body[hasSubscribers - 2].IsStloc() || LoadedLocal(body[hasSubscribers - 1]) != hookLocal ||
                (body[hasSubscribers + 1].opcode != OpCodes.Brfalse && body[hasSubscribers + 1].opcode != OpCodes.Brfalse_S) ||
                LoadedLocal(body[rent - 1]) != hookLocal ||
                !ResetsArgs(body, raise - 6, argsLocal, OpCodes.Ldarg_2) ||
                !ResetsArgs(body, returned - 6, argsLocal, OpCodes.Ldnull) ||
                LoadedLocal(body[returned - 2]) != hookLocal || LoadedLocal(body[returned - 1]) != argsLocal ||
                body[returned + 1].opcode != OpCodes.Endfinally ||
                body.Count(instruction => LoadedLocal(instruction) == argsLocal) != 4)
                throw new InvalidOperationException("Extender interpolate args are used outside the audited reset, raise and release sequence");
            return body[raise];
        }

        private static bool ResetsArgs(List<CodeInstruction> body, int index, int local, OpCode loadChimp) =>
            Reset != null && LoadedLocal(body[index]) == local && body[index + 1].opcode == OpCodes.Ldc_I4_0 &&
            body[index + 2].opcode == loadChimp && body[index + 3].Calls(Reset);

        private static int UniqueCall(List<CodeInstruction> body, MethodInfo method)
        {
            if (method == null) return -1;
            int index = body.FindIndex(instruction => instruction.Calls(method));
            return index == body.FindLastIndex(instruction => instruction.Calls(method)) ? index : -1;
        }

        private static int LoadedLocal(CodeInstruction instruction)
        {
            if (instruction.opcode == OpCodes.Ldloc_0) return 0;
            if (instruction.opcode == OpCodes.Ldloc_1) return 1;
            if (instruction.opcode == OpCodes.Ldloc_2) return 2;
            if (instruction.opcode == OpCodes.Ldloc_3) return 3;
            if (instruction.opcode != OpCodes.Ldloc && instruction.opcode != OpCodes.Ldloc_S) return -1;
            return instruction.operand is LocalVariableInfo local ? local.LocalIndex : Convert.ToInt32(instruction.operand);
        }

        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            CodeInstruction raise = Validate(body);
            var copy = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PooledInterpolateEventDelivery), nameof(CopyPayload)));
            body.Insert(body.IndexOf(raise), copy.MoveLabelsFrom(raise));
            return body;
        }

        // Only this notification is copied. The Extender still owns the rented payload and its
        // finally block. R3 delivers one shared copy to every observer, including observers added during delivery.
        internal static UnitUnityVisualInterpolateEventArgs CopyPayload(UnitUnityVisualInterpolateEventArgs args) =>
            args == null ? null : new UnitUnityVisualInterpolateEventArgs(args.Phase, args.Chimp)
            {
                SkipOriginalFunction = args.SkipOriginalFunction
            };
    }
}
