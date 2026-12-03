using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using MonoMod.Cil;
using CilInstruction = Mono.Cecil.Cil.Instruction;
using CilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace APIShared.Economy
{
    // Capacity admission uses only the exact audited SE wrapper shape.
    internal static class NativeStorageSeContract
    {
        internal const string TypeName = "SHCDESE.Detours.BulkBuildingDetours";
        internal const string DelegateName = "c_game_add_good_to_goodsyard_delegate";
        internal const string HandleName = "c_game_add_good_to_goodsyard_hook";
        private const string ArgsName = "SHCDESE.EventAPI.Buildings.AddGoodToGoodsyardEventArgs";
        private const string EventsName = "SHCDESE.EventAPI.BuildingR3EventHooks";
        private const string HandleTypeName = "RedBird.Abstractions.Hooks.Transaction.DetourHandle`1";
        internal static CilInstruction Find(ILContext il)
        {
            var method = il.Method;
            // Cecil uses its generic-instance notation rather than reflection's assembly-qualified form.
            const string manager = "RedBird.Core.Memory.NativePointer`1<SHCDESE.Interop.GameBuildingManager>";
            string[] parameters = { manager, "System.Int32", "System.Int32", "SHCDESE.Interop.eGoods", "System.Int32", "System.Int32", "System.Int32" };
            if (method.HasThis || method.ReturnType.MetadataType != MetadataType.Int64 ||
                !method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters) || il.Body.ExceptionHandlers.Count != 0) throw Invalid();
            IList<CilInstruction> body = il.Body.Instructions;
            // This deliberately binds the installed straight-line wrapper. Additional branches,
            // callbacks or return normalization require an explicit upstream-contract re-audit.
            if (body.Count != 47) throw Invalid();
            int at = ReadEventBlock(body, 0, 0, out int pre);
            if (!LocalIsArgs(il, pre) || !Field(body[at++], TypeName, HandleName) ||
                !Original(body[at++]) || !body[at++].MatchLdarg(0)) throw Invalid();
            string[] getters = { "get_BuildingId", "get_BuildingGlobalId", "get_Good", "get_AddAmount", "get_Capacity", "get_Add" };
            string[] returns = { "System.Int32", "System.Int32", "SHCDESE.Interop.eGoods", "System.Int32", "System.Int32", "System.Boolean" };
            for (int index = 0; index < getters.Length; index++)
                if (!body[at++].MatchLdloc(pre) || !Call(body[at++], ArgsName, getters[index], returns[index])) throw Invalid();
            if (!body[at++].MatchLdcI4(0) || body[at++].OpCode != CilOpCodes.Cgt_Un) throw Invalid();
            CilInstruction call = body[at++];
            if (!(call.Operand is MethodReference invoke) || call.OpCode != CilOpCodes.Callvirt || invoke.Name != "Invoke" ||
                invoke.DeclaringType.FullName != TypeName + "/" + DelegateName || invoke.ReturnType.MetadataType != MetadataType.Int64 ||
                !invoke.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters)) throw Invalid();
            at = ReadEventBlock(body, at, 1, out int post);
            if (!LocalIsArgs(il, post) || at != body.Count - 1 || body[at].OpCode != CilOpCodes.Ret) throw Invalid();
            return call;
        }

        private static int ReadEventBlock(IList<CilInstruction> body, int at, int phase, out int local)
        {
            if (at < 0 || at > body.Count - 14 || !body[at++].MatchLdcI4(phase)) throw Invalid();
            for (int argument = 1; argument <= 6; argument++) if (!body[at++].MatchLdarg(argument)) throw Invalid();
            if (!body[at++].MatchLdcI4(1) || body[at++].OpCode != CilOpCodes.Ceq) throw Invalid();
            CilInstruction create = body[at++];
            string[] constructor = { "SHCDESE.EventAPI.EventHookPhase", "System.Int32", "System.Int32", "SHCDESE.Interop.eGoods", "System.Int32", "System.Int32", "System.Boolean" };
            if (create.OpCode != CilOpCodes.Newobj || !(create.Operand is MethodReference ctor) || ctor.Name != ".ctor" ||
                ctor.DeclaringType.FullName != ArgsName || !ctor.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(constructor) ||
                !body[at++].MatchStloc(out local) || !Field(body[at++], EventsName, "OnGoodsyardAddGood") || !body[at++].MatchLdloc(local)) throw Invalid();
            CilInstruction raise = body[at++];
            if (raise.OpCode != CilOpCodes.Callvirt || !(raise.Operand is MethodReference method) || method.Name != "Raise" ||
                method.ReturnType.MetadataType != MetadataType.Void || method.Parameters.Count != 1 ||
                !(method.DeclaringType is GenericInstanceType hook) || hook.ElementType.FullName != "SHCDESE.EventAPI.R3EventHook`1" ||
                hook.GenericArguments.Count != 1 || hook.GenericArguments[0].FullName != ArgsName) throw Invalid();
            return at;
        }

        private static bool LocalIsArgs(ILContext il, int local) => local >= 0 && local < il.Body.Variables.Count &&
            il.Body.Variables[local].VariableType.FullName == ArgsName;
        private static bool Field(CilInstruction instruction, string owner, string name) => instruction.OpCode == CilOpCodes.Ldsfld &&
            instruction.Operand is FieldReference field && field.DeclaringType.FullName == owner && field.Name == name;
        private static bool Call(CilInstruction instruction, string owner, string name, string returns) => instruction.OpCode == CilOpCodes.Callvirt &&
            instruction.Operand is MethodReference method && method.DeclaringType.FullName == owner && method.Name == name &&
            method.ReturnType.FullName == returns && method.Parameters.Count == 0;
        private static bool Original(CilInstruction instruction) => instruction.OpCode == CilOpCodes.Callvirt &&
            instruction.Operand is MethodReference method && method.Name == "get_Original" && method.Parameters.Count == 0 &&
            method.DeclaringType is GenericInstanceType handle && handle.ElementType.FullName == HandleTypeName &&
            handle.GenericArguments.Count == 1 && handle.GenericArguments[0].FullName == TypeName + "/" + DelegateName;

        private static InvalidOperationException Invalid() => new InvalidOperationException("The installed SE native-storage Pre/Original/Post IL contract changed.");
    }
}
