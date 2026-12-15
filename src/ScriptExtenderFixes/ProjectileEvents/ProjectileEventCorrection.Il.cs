using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace APIShared.ScriptExtenderFixes
{
    internal static partial class ProjectileEventCorrection
    {
        private const string DelegateType = "RedBird.X64.Assembly.ContextHookDelegate";
        private const string OptionsType = "RedBird.X64.Hooks.Context.ContextHookOptions";
        private const string CpuContext = "RedBird.X64.Assembly.X64SmartCPUContext";

        internal static bool RewriteRegistrations(ILContext il)
        {
            var instructions = il.Body.Instructions;
            bool edited = false;
            for (int index = 0; index < sites.Length; index++)
            {
                var site = sites[index];
                var names = instructions.Where(i => i.MatchLdstr("c_game_unit_" + site.Kind + "_by_projectile_hook")).ToArray();
                if (names.Length != 1)
                    continue;

                var name = names[0];
                if (!name.Next.MatchCallvirt(out MethodReference register) ||
                    register.DeclaringType.FullName != "RedBird.X64.Hooks.Transaction.HookTransaction" ||
                    register.Name != "AddContextHook" || register.Parameters.Count != 5 ||
                    register.Parameters[2].ParameterType.FullName != DelegateType ||
                    register.Parameters[3].ParameterType.FullName != OptionsType ||
                    register.Parameters[4].ParameterType.FullName != "System.String")
                    continue;

                var pattern = name.Previous;
                while (pattern != null && pattern.OpCode != OpCodes.Ldstr)
                    pattern = pattern.Previous;
                if (pattern == null || !pattern.MatchLdstr(site.Pattern))
                    continue;

                // The original delegate and options are on top of the stack immediately before the name.
                // Preserve both as a unit if the callback, register options or native bytes do not match.
                var options = new VariableDefinition(il.Method.Module.TypeSystem.Object);
                il.Body.Variables.Add(options);
                var cursor = new ILCursor(il);
                cursor.Goto(name, MoveType.Before);
                cursor.MoveAfterLabels();
                cursor.Emit(OpCodes.Stloc, options);
                cursor.Emit(OpCodes.Ldloca, options);
                cursor.Emit(OpCodes.Ldc_I4, index);
                cursor.Emit(OpCodes.Call, typeof(ProjectileEventCorrection).GetMethod(nameof(SelectCallback), BindingFlags.Static | BindingFlags.NonPublic));
                cursor.Emit(OpCodes.Castclass, register.Parameters[2].ParameterType);
                cursor.Emit(OpCodes.Ldloc, options);
                cursor.Emit(OpCodes.Castclass, register.Parameters[3].ParameterType);
                edited = true;
            }
            return edited;
        }

        internal static bool RewriteCallback(ILContext il, string eventName, MethodInfo original)
        {
            if (original.DeclaringType?.DeclaringType?.FullName != BulkUnits)
                return false;
            var signature = original.GetParameters();
            var pointer = signature.Length == 1 ? signature[0].ParameterType.GetField("Pointer") : null;
            if (pointer == null || !pointer.FieldType.IsPointer ||
                pointer.FieldType.GetElementType().FullName != CpuContext)
                return false;
            var r13 = pointer.FieldType.GetElementType().GetField("R13");
            if (r13?.FieldType != typeof(ulong))
                return false;

            var instructions = il.Body.Instructions;
            if (instructions.Count(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference field &&
                field.DeclaringType.FullName == "SHCDESE.EventAPI.UnitR3EventHooks" && field.Name == eventName) != 1)
                return false;
            var projectile = FindStackRead(il, 0x50);
            var victim = FindStackRead(il, 0x30);
            if (projectile == null || victim == null)
                return false;

            victim.OpCode = OpCodes.Ldc_I4_S;
            victim.Operand = (sbyte)0x28;

            // Preserve the compiler's int* local and all reads of it (including diagnostic logging).
            // The address is valid for this callback invocation and no native stack word is changed.
            var id = new VariableDefinition(il.Method.Module.TypeSystem.Int32);
            il.Body.Variables.Add(id);
            projectile.OpCode = OpCodes.Ldfld;
            projectile.Operand = il.Method.Module.ImportReference(r13);
            var stride = projectile.Next;
            stride.OpCode = OpCodes.Ldc_I8;
            stride.Operand = (long)ProjectileStride;
            var cursor = new ILCursor(il);
            cursor.Goto(stride, MoveType.After);
            cursor.Emit(OpCodes.Div_Un);
            cursor.Emit(OpCodes.Conv_I4);
            cursor.Emit(OpCodes.Stloc, id);
            cursor.Emit(OpCodes.Ldloca, id);
            return true;
        }

        private static Instruction FindStackRead(ILContext il, int displacement)
        {
            var reads = il.Body.Instructions.Where(i => i.MatchLdcI4(displacement) &&
                i.Previous?.OpCode == OpCodes.Ldfld && i.Previous.Operand is FieldReference pointer &&
                pointer.Name == "Pointer" && i.Next.MatchCall(out MethodReference method) &&
                method is GenericInstanceMethod generic && generic.DeclaringType.FullName == CpuContext &&
                generic.Name == "GetStackPtr" && generic.GenericArguments.Count == 1 &&
                generic.GenericArguments[0].MetadataType == MetadataType.Int32).ToArray();
            return reads.Length == 1 ? reads[0] : null;
        }
    }
}
