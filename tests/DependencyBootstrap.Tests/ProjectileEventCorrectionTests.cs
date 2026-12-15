using System;
using System.Linq;
using System.Reflection;
using APIShared.ScriptExtenderFixes;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;
using R3;
using RedBird.Core.Memory;
using RedBird.X64.Assembly;
using RedBird.X64.Hooks.Context;
using SHCDESE.Detours;
using SHCDESE.EventAPI;

namespace APIShared.DependencyBootstrap
{
    internal static unsafe class ProjectileEventCorrectionTests
    {
        private const string Kill = "OnUnitKilledByProjectile";
        private const string Damage = "OnUnitTakeProjectileDamageEx";

        internal static void Run()
        {
            Type units = typeof(BulkUnitDetours);
            var version = units.Assembly.GetName().Version;
            if (version != new Version(2, 15, 0, 0) && version != new Version(2, 15, 2, 0))
            {
                Console.WriteLine("SKIP: no audited projectile-event fixture for Extender " + version);
                return;
            }

            using (var dmd = new DynamicMethodDefinition(units.GetConstructors().Single()))
            using (var il = new ILContext(dmd.Definition))
            {
                Require(ProjectileEventCorrection.RewriteRegistrations(il), "Missing Extender registration edits.");
                Require(il.Body.Instructions.Count(i => i.Operand is MethodReference m &&
                    m.DeclaringType.Name == nameof(ProjectileEventCorrection) && m.Name == "SelectCallback") == 2,
                    "Expected the correction at both Extender registration calls.");
                dmd.Generate();
            }

            byte* stack = stackalloc byte[0x90];
            *(int*)(stack + 0x28) = 487;
            *(int*)(stack + 0x30) = 620;
            *(int*)(stack + 0x50) = 913;
            *(ushort*)(stack + 0x80) = 261;
            var cpu = new X64SmartCPUContext { RSP = (ulong)stack, R13 = 218 * 0xE8, RBX = 71 };
            var context = new NativePointer<X64SmartCPUContext>(&cpu);

            var (originalKill, fixedKill) = Callbacks(Kill);
            (long unit, long projectile) killed = default;
            EventHookPhase phase = default;
            using (UnitR3EventHooks.OnUnitKilledByProjectile.Observable.Subscribe(args =>
            {
                killed = (args.AttackedUnitId, args.ProjectileId);
                phase = args.Phase;
            }))
            {
                originalKill(context);
                Require(killed == (620, 913), "Kill fixture did not reproduce both saved-register reads.");
                fixedKill(context);
                Require(killed == (487, 218) && phase == EventHookPhase.Pre,
                    "Kill event did not report the actual victim and projectile in Pre.");
            }

            var (originalDamage, fixedDamage) = Callbacks(Damage);
            (long unit, long attacker, long projectile, int amount) damage = default;
            int calls = 0;
            fixedDamage(context);
            Require(cpu.RBX == 71, "Ex event changed damage without subscribers.");
            using (UnitR3EventHooks.OnUnitTakeProjectileDamageEx.Observable.Subscribe(args =>
            {
                damage = (args.AttackedUnitId, args.AttackingUnitId, args.ProjectileId, args.Damage);
                phase = args.Phase;
                args.Damage = 39;
                calls++;
            }))
            {
                originalDamage(context);
                Require(damage == (620, 261, 913, 71) && cpu.RBX == 39,
                    "Ex fixture did not reproduce the original IDs and writable damage.");
                cpu.RBX = 71;
                fixedDamage(context);
                Require(damage == (487, 261, 218, 71) && cpu.RBX == 39 && calls == 2 && phase == EventHookPhase.Pre,
                    "Ex correction changed delivery, attacker or writable damage.");
            }

            var killOptions = ContextHookOptions.Default;
            Require(ReferenceEquals(killOptions, ProjectileEventCorrection.WithProjectileRegister(killOptions, Kill)),
                "The installed kill registration already captures R13.");
            var damageOptions = new ContextHookOptions { Registers = X64SmartCPUContextRegs.Volatile | X64SmartCPUContextRegs.RBX };
            var amended = (ContextHookOptions)ProjectileEventCorrection.WithProjectileRegister(damageOptions, Damage);
            Require(amended.Registers == (damageOptions.Registers | X64SmartCPUContextRegs.R13) &&
                (damageOptions.Registers & X64SmartCPUContextRegs.R13) == 0 &&
                amended.Placement == damageOptions.Placement && amended.HookSize == damageOptions.HookSize,
                "Ex options did not add just R13 to the existing publication.");
            Console.WriteLine("PASS: original and corrected Extender projectile callbacks, both registration edits and register options.");
        }

        private static (ContextHookDelegate Original, ContextHookDelegate Corrected) Callbacks(string eventName)
        {
            var closure = typeof(BulkUnitDetours).GetNestedType("<>c", BindingFlags.NonPublic);
            object target = closure.GetField("<>9", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            foreach (var method in closure.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var args = method.GetParameters();
                if (method.ReturnType != typeof(void) || args.Length != 1 || args[0].ParameterType != typeof(NativePointer<X64SmartCPUContext>))
                    continue;
                using (var dmd = new DynamicMethodDefinition(method))
                using (var il = new ILContext(dmd.Definition))
                {
                    if (!il.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld &&
                        i.Operand is FieldReference field && field.DeclaringType.Name == "UnitR3EventHooks" && field.Name == eventName))
                        continue;
                    var original = (ContextHookDelegate)method.CreateDelegate(typeof(ContextHookDelegate), target);
                    Require(ProjectileEventCorrection.RewriteCallback(il, eventName, method), eventName + " fixture IL did not match.");
                    Require(!ProjectileEventCorrection.RewriteCallback(il, eventName, method), eventName + " was rewritten twice.");
                    return (original, (ContextHookDelegate)ProjectileEventCorrection.CompileCallback(dmd, original));
                }
            }
            throw new InvalidOperationException("Missing Extender callback for " + eventName);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }
    }
}
