using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using APIShared.ScriptExtenderFixes;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace APIShared.DependencyBootstrap
{
    // BepInEx activation boundary for preloader consumers.
    internal static class HookRuntime
    {
        private static PairActivation activation;
        private static ILHook chainHook;
        private static readonly Func<bool> validateActivationPair = ValidateActivationPair;
        public const string CoreHash = "8255B28902886085C578B9E427D3073C97002DB85176D2090CDEDA90EF14CE70";

        // Reached only through the listener after Chainloader ready, never from Finish.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Install()
        {
            if (chainHook != null) return;
            activation = PairActivation.Prepare();
            var assembly = typeof(BepInEx.Bootstrap.Chainloader).Assembly;
            if (!HashMatches(assembly.Location, CoreHash)) { EarlyPluginActivation.Unavailable("Unsupported Chainloader binary."); ProbeTrace.Warning("unknown BepInEx binary"); return; }
            var type = typeof(BepInEx.Bootstrap.Chainloader);
            var loaded = type.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            if (loaded == null || (bool)loaded.GetValue(null)) { EarlyPluginActivation.Unavailable("Chainloader already ran or its contract changed."); ProbeTrace.Warning("Chainloader already ran or contract changed"); return; }
            var method = type.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
            using (var copy = new DynamicMethodDefinition(method))
            using (var context = new ILContext(copy.Definition))
            {
                ModifyChainloader(context);
                var compiled = copy.Generate().CreateDelegate(typeof(Action));
                RuntimeHelpers.PrepareDelegate(compiled);
                GC.KeepAlive(compiled);
            }
            chainHook = new ILHook(method, ModifyChainloader);
            ProjectileEventCorrection.Register();
        }

        private static bool Calls(Instruction instruction, string type, string name)
        {
            if (instruction == null) return false;
            var method = instruction.Operand as MethodReference;
            return (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
                method != null && method.DeclaringType.FullName == type && method.Name == name;
        }

        internal static void ModifyChainloader(ILContext il)
        {
            // Validate every insertion site before editing. No offsets are used as match criteria.
            var instructions = il.Body.Instructions;
            var sorts = instructions.Where(i => Calls(i, "BepInEx.Utility", "TopologicalSort")).ToArray();
            var adds = instructions.Where(i => Calls(i, "UnityEngine.GameObject", "AddComponent")).ToArray();
            var closure = FindWinnerClosure(il);
            var failed = il.Body.Variables.Where(v => v.VariableType.FullName == "System.Collections.Generic.HashSet`1<System.String>").ToArray();
            if (failed.Length != 1) throw new InvalidOperationException("Missing or ambiguous loader failure set");
            if (sorts.Length != 1 || adds.Length != 1 ||
                !Calls(sorts[0].Next, "System.Linq.Enumerable", "ToList") ||
                !Calls(adds[0].Previous, "System.Reflection.Assembly", "GetType"))
                throw new InvalidOperationException("Chainloader insertion contract mismatch");
            var addMethod = (MethodReference)adds[0].Operand;
            if (addMethod.Parameters.Count != 1 || addMethod.Parameters[0].ParameterType.FullName != "System.Type")
                throw new InvalidOperationException("AddComponent signature mismatch");
            RejectBoundary(il, adds[0]);
            RejectBoundary(il, sorts[0].Next.Next);
            var cursor = new ILCursor(il);
            cursor.Goto(adds[0], MoveType.Before);
            cursor.MoveAfterLabels();
            cursor.Emit(OpCodes.Dup); // PluginInfo, GameObject, Type -> same stack after callback.
            cursor.Emit(OpCodes.Ldloc, failed[0]);
            cursor.Emit(OpCodes.Call, Callback(nameof(BeforePlugin)));
            cursor.Goto(sorts[0].Next, MoveType.After);
            cursor.Emit(OpCodes.Ldloc, closure); // The sorted list stays untouched below this object.
            cursor.Emit(OpCodes.Call, Callback(nameof(Snapshot)));
        }

        private static MethodInfo Callback(string name) => typeof(HookRuntime)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

        private static VariableDefinition FindWinnerClosure(ILContext il)
        {
            // DMD imports type references; Resolve() would invoke an unrelated Cecil resolver.
            var fields = il.Body.Instructions.Select(i => i.Operand as FieldReference)
                .Where(f => f != null && f.Name == "pluginsByGUID").ToArray();
            if (fields.Length == 0 || fields.Any(f => f.FullName != fields[0].FullName))
                throw new InvalidOperationException("Missing or ambiguous winner field");
            var field = fields[0];
            var loadedAssembly = typeof(BepInEx.Bootstrap.Chainloader).Assembly;
            if (!field.DeclaringType.FullName.StartsWith("BepInEx.Bootstrap.Chainloader/", StringComparison.Ordinal) ||
                !(field.DeclaringType.Scope is AssemblyNameReference scope) || scope.FullName != loadedAssembly.FullName)
                throw new InvalidOperationException("Winner field assembly/type mismatch");
            var type = loadedAssembly.GetType(field.DeclaringType.FullName.Replace('/', '+'), false);
            var reflected = type?.GetField("pluginsByGUID", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var dictionary = field.FieldType as GenericInstanceType;
            if (reflected == null || reflected.IsStatic || reflected.FieldType != typeof(Dictionary<string, BepInEx.PluginInfo>) ||
                dictionary == null || dictionary.ElementType.FullName != "System.Collections.Generic.Dictionary`2" ||
                dictionary.GenericArguments.Count != 2 || dictionary.GenericArguments[0].FullName != "System.String" ||
                dictionary.GenericArguments[1].FullName != "BepInEx.PluginInfo" ||
                dictionary.GenericArguments[1].Scope.ToString() != loadedAssembly.FullName)
                throw new InvalidOperationException("Winner field signature mismatch");
            var locals = il.Body.Variables.Where(v => v.VariableType.FullName == field.DeclaringType.FullName &&
                v.VariableType.Scope.ToString() == field.DeclaringType.Scope.ToString()).ToArray();
            if (locals.Length != 1) throw new InvalidOperationException("Missing or ambiguous winner local");
            return locals[0];
        }

        private static void RejectBoundary(ILContext il, Instruction target)
        {
            if (target == null || il.Body.Instructions.Any(i => i.Operand == target ||
                (i.Operand is Instruction[] targets && targets.Contains(target))) ||
                il.Labels.Any(label => label.Target == target) ||
                il.Body.ExceptionHandlers.Any(h => h.TryStart == target || h.TryEnd == target ||
                    h.HandlerStart == target || h.HandlerEnd == target || h.FilterStart == target))
                throw new InvalidOperationException("Unexpected insertion control-flow boundary");
        }

        private static void Snapshot(object closure)
        {
            // Close even with zero demand: registration after this boundary must never silently miss a target.
            EarlyPluginActivation.BeginSelection();
            CaptureEarlySelection(closure);
        }

        // BepInEx.PluginInfo.TypeName is internal in the verified actual core, not a publicized API.
        // Cache its exact getter metadata after readiness; no plugin construction or private loader mutation.
        private static readonly PropertyInfo selectedTypeName = typeof(BepInEx.PluginInfo).GetProperty("TypeName",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        internal static string ReadSelectedTypeName(BepInEx.PluginInfo info)
        {
            var getter = selectedTypeName?.GetGetMethod(true);
            if (info == null || selectedTypeName == null || selectedTypeName.PropertyType != typeof(string) || getter == null ||
                getter.IsStatic || getter.GetParameters().Length != 0 || getter.DeclaringType != typeof(BepInEx.PluginInfo))
                throw new InvalidOperationException("Selected plugin entry-type metadata contract changed.");
            string value = (string)selectedTypeName.GetValue(info, null);
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Selected entry type is missing.");
            return value;
        }

        private static void CaptureEarlySelection(object closure)
        {
            try
            {
                var field = closure.GetType().GetField("pluginsByGUID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var winners = (IDictionary)field.GetValue(closure);
                var identities = new List<EarlyPluginIdentity>();
                var providers = new List<EarlyProviderPlugin>();
                foreach (DictionaryEntry entry in winners)
                {
                    var info = (BepInEx.PluginInfo)entry.Value;
                    if ((string)entry.Key != info.Metadata.GUID) throw new InvalidOperationException("Selected GUID mismatch.");
                    var identity=new EarlyPluginIdentity(info.Metadata.GUID, info.Metadata.Version.ToString(), info.Location, ReadSelectedTypeName(info));
                    identities.Add(identity);
                    var dependencies=new List<EarlyProviderDependency>();
                    foreach(var dependency in info.Dependencies)
                        if((dependency.Flags & BepInEx.BepInDependency.DependencyFlags.HardDependency)!=0)
                            dependencies.Add(new EarlyProviderDependency(dependency.DependencyGUID,dependency.MinimumVersion));
                    providers.Add(new EarlyProviderPlugin(identity,dependencies.ToArray()));
                }
                if (activation == null || !activation.Bind(identities))
                    EarlyPluginActivation.Unavailable("Selected bootstrap/runtime pair was rejected.");
                else EarlyPluginActivation.BindSelected(identities,new EarlyProviderCatalog(providers,ProbeTrace.Error));
            }
            catch { EarlyPluginActivation.Unavailable("Selected plugin metadata unavailable."); }
        }

        private static void BeforePlugin(Type type, object failed)
        {
            if (!EarlyPluginActivation.HasRegistrations) return;
            try { EarlyPluginActivation.BeforePlugin(type, failed as ISet<string>, validateActivationPair); }
            catch { EarlyPluginActivation.Unavailable("Early activation boundary failed."); }
        }

        private static bool ValidateActivationPair() => activation != null && activation.IsAccepted();

        private static bool HashMatches(string path, string expected)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") == expected;
        }
    }
}
