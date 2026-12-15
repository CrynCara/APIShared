using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;

namespace APIShared.DependencyBootstrap
{
    internal static class Launcher
    {
        // Only this isolated desktop test process installs a resolver. Runtime code never does.
        private static string game;
        public static int Main(string[] args)
        {
            game = args[0];
            AppDomain.CurrentDomain.AssemblyResolve += ResolveTestDependency;
            try { Run(args); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        private static Assembly ResolveTestDependency(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string directory in new[] { "BepInEx/core", "Stronghold Crusader Definitive Edition_Data/Managed", "BepInEx/plugins/000shcdese" })
            {
                string path = Path.Combine(game, directory, name);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(string[] args)
        {
            if (args.Length == 3 && args[1] == "pair") { PairContract.Read(args[2]); Console.WriteLine("PASS: built pair validated by runtime contract"); return; }
            if (args.Length == 2 && args[1] == "projectiles") { ProjectileEventCorrectionTests.Run(); return; }
            PairTests.Run(game); ContractTests.Run(game); ProjectileEventCorrectionTests.Run();
        }
    }

    internal static class ContractTests
    {
        private static MethodInfo Start => typeof(BepInEx.Bootstrap.Chainloader).GetMethod("Start");
        private static void Require(bool value, string message) { if (!value) throw new Exception(message); }

        internal static void Run(string game)
        {
            TestLogging();
            TestEarlyEntry();
            TestRemovedPlugin();
            EarlyPluginActivationTests.Run();
            EarlyProviderTests.Run();
            var pluginInfo=(BepInEx.PluginInfo)Activator.CreateInstance(typeof(BepInEx.PluginInfo),true);
            var entryName=typeof(BepInEx.PluginInfo).GetProperty("TypeName",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            entryName.SetValue(pluginInfo,"Actual.Loader.Entry",null);
            Require(HookRuntime.ReadSelectedTypeName(pluginInfo)=="Actual.Loader.Entry","Actual private BepInEx entry metadata reader failed");
            entryName.SetValue(pluginInfo,null,null);bool missingEntry=false;
            try{HookRuntime.ReadSelectedTypeName(pluginInfo);}catch(InvalidOperationException){missingEntry=true;}
            Require(missingEntry,"Missing actual entry metadata accepted");
            using (var copy = new DynamicMethodDefinition(Start))
            using (var context = new ILContext(copy.Definition))
            {
                var before = new BodySnapshot(context);
                HookRuntime.ModifyChainloader(context);
                before.AssertPreserved(context, true);
                var add = context.Body.Instructions.Single(i => IsCall(i,"UnityEngine.GameObject","AddComponent"));
                var callback = context.Body.Instructions.Single(i => IsCall(i,"APIShared.DependencyBootstrap.HookRuntime","BeforePlugin"));
                Require(context.Body.Instructions.IndexOf(callback)<context.Body.Instructions.IndexOf(add),
                    "Early callback moved after original AddComponent");
                // Compilation is tested again in Unity Mono; never execute this method or install a hook here.
                var compiled = copy.Generate().CreateDelegate(typeof(Action));
                // Desktop CLR cannot JIT Unity ECalls; full PrepareDelegate remains mandatory in the game.
                GC.KeepAlive(compiled);
                Console.WriteLine("PASS: actual DMD Chainloader transform, stack neutrality, original flow and desktop delegate generation (never invoked; Unity JIT checked in game).");
            }
            Reject("missing field", il => {
                foreach (var field in WinnerFields(il)) field.Name = "missingWinner";
            });
            Reject("wrong field type", il => {
                foreach (var field in WinnerFields(il)) field.FieldType = il.Module.TypeSystem.Int32;
            });
            Reject("ambiguous local", il => {
                string name = WinnerFields(il)[0].DeclaringType.FullName;
                il.Body.Variables.Add(new VariableDefinition(il.Body.Variables.Single(v => v.VariableType.FullName == name).VariableType));
            });
            Reject("missing failure set", il => {
                var local = il.Body.Variables.Single(v => v.VariableType.FullName == "System.Collections.Generic.HashSet`1<System.String>");
                local.VariableType = il.Module.TypeSystem.Object;
            });
            Reject("changed AddComponent", il => {
                ((MethodReference)il.Body.Instructions.Single(i => IsCall(i, "UnityEngine.GameObject", "AddComponent")).Operand).Name = "ChangedAdd";
            });
            Reject("changed ToList", il => {
                var sort = il.Body.Instructions.Single(i => IsCall(i, "BepInEx.Utility", "TopologicalSort"));
                ((GenericInstanceMethod)sort.Next.Operand).ElementMethod.Name = "ChangedList";
            });
            Reject("branch into injection site", il => {
                var target = il.Body.Instructions.Single(i => IsCall(i, "UnityEngine.GameObject", "AddComponent"));
                il.Body.Instructions.Insert(0, Instruction.Create(OpCodes.Br, target));
            });
            Reject("exception boundary at injection site", il => {
                il.Body.ExceptionHandlers[0].TryStart = il.Body.Instructions.Single(i => IsCall(i, "UnityEngine.GameObject", "AddComponent"));
            });
        }

        private static void TestRemovedPlugin()
        {
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
            var rootProperty = typeof(BepInEx.Paths).GetProperty("GameRootPath");
            var setter = rootProperty.GetSetMethod(true);
            object previousRoot = rootProperty.GetValue(null, null);
            var mode = typeof(DependencyBootstrapPatcher).GetField("mode", BindingFlags.Static | BindingFlags.NonPublic);
            object previousMode = mode.GetValue(null);
            var log = (BepInEx.Logging.ManualLogSource)typeof(ProbeTrace).GetField("log", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            int messages = 0;
            EventHandler<BepInEx.Logging.LogEventArgs> capture = (_, __) => messages++;
            log.LogEvent += capture;
            try
            {
                Directory.CreateDirectory(root);
                setter.Invoke(null, new object[] { root });
                mode.SetValue(null, "Active");
                var onReady = typeof(DependencyBootstrapPatcher).GetMethod("OnReady", BindingFlags.Static | BindingFlags.NonPublic);
                // The real entry runs with no pair files. Reaching pair validation
                // would throw; reaching hook installation would change these fields.
                onReady.Invoke(null, null);
                Require(messages == 0, "Removed plugin must be silent");
                foreach (string name in new[] { "activation", "chainHook" })
                    Require(typeof(HookRuntime).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == null,
                        "Removed plugin prepared runtime/hook: " + name);
                string directory = Path.GetDirectoryName(PairContract.SafePath(root, PairContract.RuntimePath));
                Directory.CreateDirectory(directory);
                Require(PairContract.HasRuntimeDirectory(root), "Existing incomplete directory mistaken for removal");
                bool rejected = false;
                try { onReady.Invoke(null, null); } catch (TargetInvocationException) { rejected = true; }
                Require(rejected, "Present but incomplete package must still be rejected");
                Directory.Delete(directory);
                File.WriteAllText(directory, "not a plugin directory");
                rejected = false;
                try { PairContract.HasRuntimeDirectory(root); } catch (InvalidDataException) { rejected = true; }
                Require(rejected, "File occupying plugin directory must not masquerade as removal");
                Console.WriteLine("PASS: removed plugin is silent before runtime/hook preparation; present incomplete package and wrong path type rejected.");
            }
            finally
            {
                log.LogEvent -= capture;
                setter.Invoke(null, new[] { previousRoot });
                mode.SetValue(null, previousMode);
                Directory.Delete(root, true);
            }
        }

        private static void TestLogging()
        {
            ProbeTrace.Initialize();
            var log = (BepInEx.Logging.ManualLogSource)typeof(ProbeTrace)
                .GetField("log", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var levels = new System.Collections.Generic.List<BepInEx.Logging.LogLevel>();
            EventHandler<BepInEx.Logging.LogEventArgs> capture = (sender, args) => levels.Add(args.Level);
            log.LogEvent += capture;
            try
            {
                ProbeTrace.Initialize();
                ProbeTrace.Warning("warning fixture");
                ProbeTrace.Error("error fixture");
                Require(levels.SequenceEqual(new[] { BepInEx.Logging.LogLevel.Warning, BepInEx.Logging.LogLevel.Error }),
                    "Bootstrap logging must be silent on initialization and preserve warning/error severity");
            }
            finally { log.LogEvent -= capture; }
            EventHandler<BepInEx.Logging.LogEventArgs> broken = (sender, args) => { throw new Exception("logging fixture"); };
            log.LogEvent += broken;
            try { ProbeTrace.Error("must not escape"); }
            finally { log.LogEvent -= broken; }
            using (var module = ModuleDefinition.ReadModule(typeof(ContractTests).Assembly.Location))
                Require(!module.Types.Single(t => t.Name == "ProbeTrace").Methods.Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions).Any(i => i.Operand is MemberReference member && member.FullName.Contains("System.IO.")),
                    "Bootstrap logger must not access diagnostic files");
            Console.WriteLine("PASS: silent initialization, normal warning/error logging, contained logger failure, no diagnostic file access.");
        }

        private static void TestEarlyEntry()
        {
            int ready = 0, complete = 0, errors = 0;
            var gate = new ReadyGate(() => ready++, () => complete++, (m, d) => errors++);
            gate.Process("Other", "Chainloader ready");
            gate.Process("BepInEx", "Chainloader started");
            gate.Process(null, null);
            Require(ready == 0 && complete == 0 && errors == 0, "Foreign/missing messages triggered callbacks");
            gate.Process("BepInEx", "Chainloader ready");
            gate.Process("BepInEx", "Chainloader ready");
            gate.Process("BepInEx", "Chainloader startup complete");
            gate.Process("BepInEx", "Chainloader startup complete");
            Require(ready == 1 && complete == 1 && errors == 0, "Repeated callbacks");
            new ReadyGate(() => ready++, () => complete++, (m, d) => errors++)
                .Process("BepInEx", "Chainloader startup complete");
            Require(errors == 1 && complete == 1, "Missing ready accepted");
            var failing = new ReadyGate(() => { throw new Exception("fixture"); }, () => { }, (m, d) => { errors++; throw new Exception("logger"); });
            failing.Process("BepInEx", "Chainloader ready");
            failing.Process("BepInEx", "Chainloader ready");
            Require(errors == 2, "Callback failure was not contained exactly once");
            using (var module = ModuleDefinition.ReadModule(typeof(ContractTests).Assembly.Location))
            {
                var names = new[] { "DependencyBootstrapPatcher", "ReadyGate", "ProbeTrace", "ProbeIdentity",
                    "EarlyPluginActivation", "EarlyPluginActivationBroker", "EarlyPluginActivationRegistration", "EarlyPluginActivationContext", "EarlyPluginIdentity", "EarlyPluginActivationState",
                    "EarlyPluginActivationProviderAttribute", "EarlyProviderCatalog", "EarlyProviderModule",
                    "EarlyProviderDeclaration", "EarlyProviderPlugin", "EarlyProviderDependency", "EarlyProviderRejectedException" };
                var types = module.Types.Where(t => names.Contains(t.Name)).ToArray();
                Require(types.Length == names.Length, "Early types missing");
                foreach (var type in types.Concat(types.SelectMany(t => t.NestedTypes)))
                {
                    foreach (var field in type.Fields) RejectEarlyType(field.FieldType.FullName);
                    foreach (var method in type.Methods)
                    {
                        RejectEarlyType(method.ReturnType.FullName);
                        foreach (var parameter in method.Parameters) RejectEarlyType(parameter.ParameterType.FullName);
                        if (!method.HasBody) continue;
                        foreach (var variable in method.Body.Variables) RejectEarlyType(variable.VariableType.FullName);
                        foreach (var instruction in method.Body.Instructions)
                            if (instruction.Operand is MemberReference member) RejectEarlyType(member.FullName);
                    }
                }
                var finish = types.Single(t => t.Name == "DependencyBootstrapPatcher").Methods.Single(m => m.Name == "Finish");
                Require(!finish.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "InvokeHookRuntime"), "Finish dispatches hooks");
                var hook = module.Types.Single(t => t.Name == "HookRuntime");
                var instructions = hook.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions);
                Require(!instructions.Any(i => i.Operand is string text &&
                    (text == "PrepareAllAndCheckCompatibility" || text == "RegisterAssetModCore")),
                    "Bootstrap must leave the Extender's compatibility and asset registration methods alone.");
            }
            Console.WriteLine("PASS: early entry has no Unity/MonoMod/Chainloader/HookRuntime type tokens; missing/foreign/duplicate/error listener tests.");
        }
        private static void RejectEarlyType(string name)
        {
            Require(!new[] { "UnityEngine", "MonoMod", "BepInEx.Bootstrap.Chainloader", "APIShared.DependencyBootstrap.HookRuntime" }.Any(name.Contains), "Early runtime dependency: " + name);
        }
        private static FieldReference[] WinnerFields(ILContext il) => il.Body.Instructions.Select(i => i.Operand as FieldReference)
            .Where(f => f != null && f.Name == "pluginsByGUID").Distinct().ToArray();
        private static bool IsCall(Instruction i, string type, string name) => i.Operand is MethodReference m && m.DeclaringType.FullName == type && m.Name == name;
        private static void Reject(string name, Action<ILContext> mutate)
        {
            using (var copy = new DynamicMethodDefinition(Start))
            using (var context = new ILContext(copy.Definition))
            {
                mutate(context);
                var before = new BodySnapshot(context);
                bool rejected = false;
                try { HookRuntime.ModifyChainloader(context); }
                catch (InvalidOperationException) { rejected = true; }
                Require(rejected, "Accepted malformed contract: " + name);
                before.AssertUnchanged(context);
                Console.WriteLine("PASS: rejected before mutation: " + name);
            }
        }

        private sealed class BodySnapshot
        {
            private readonly Instruction[] instructions;
            private readonly OpCode[] codes;
            private readonly object[] operands;
            private readonly ILLabel[] labels;
            private readonly Instruction[] targets;
            private readonly ExceptionHandler[] handlers;
            private readonly Instruction[][] boundaries;
            private readonly VariableDefinition[] locals;
            internal BodySnapshot(ILContext il)
            {
                instructions = il.Body.Instructions.ToArray();
                codes = instructions.Select(i => i.OpCode).ToArray();
                operands = instructions.Select(i => i.Operand).ToArray();
                labels = il.Labels.ToArray(); targets = labels.Select(l => l.Target).ToArray();
                handlers = il.Body.ExceptionHandlers.ToArray(); boundaries = handlers.Select(Boundaries).ToArray();
                locals = il.Body.Variables.ToArray();
            }
            private static Instruction[] Boundaries(ExceptionHandler h) => new[] { h.TryStart, h.TryEnd, h.HandlerStart, h.HandlerEnd, h.FilterStart };
            internal void AssertUnchanged(ILContext il)
            {
                Require(instructions.SequenceEqual(il.Body.Instructions), "Instructions mutated on rejection");
                AssertOriginals(il);
            }
            private void AssertOriginals(ILContext il)
            {
                Require(locals.SequenceEqual(il.Body.Variables), "Original locals changed");
                Require(handlers.SequenceEqual(il.Body.ExceptionHandlers), "Exception handlers changed");
                for (int n = 0; n < instructions.Length; n++)
                    Require(instructions[n].OpCode == codes[n] && Equals(instructions[n].Operand, operands[n]), "Original opcode/operand changed");
                for (int n = 0; n < labels.Length; n++) Require(labels[n].Target == targets[n], "Original branch target changed");
                for (int n = 0; n < handlers.Length; n++) Require(boundaries[n].SequenceEqual(Boundaries(handlers[n])), "Exception boundary changed");
            }
            internal void AssertPreserved(ILContext il, bool chain)
            {
                AssertOriginals(il);
                Require(instructions.SequenceEqual(il.Body.Instructions.Where(i => instructions.Contains(i))), "Original order changed");
                int groups = 0;
                for (int pos = 0; pos < il.Body.Instructions.Count;)
                {
                    if (instructions.Contains(il.Body.Instructions[pos])) { pos++; continue; }
                    int start = pos;
                    while (pos < il.Body.Instructions.Count && !instructions.Contains(il.Body.Instructions[pos])) pos++;
                    var next = pos < il.Body.Instructions.Count ? il.Body.Instructions[pos] : null;
                    bool duplicateType = next != null && (IsCall(next, "UnityEngine.GameObject", "AddComponent") || next.OpCode == OpCodes.Ret);
                    int initial = duplicateType ? 1 : 0, depth = initial;
                    for (int n = start; n < pos; n++)
                    {
                        var instruction = il.Body.Instructions[n];
                        int pop = Pops(instruction), push = Pushes(instruction);
                        Require(depth >= pop, "Inserted block consumes original stack below its Type operand");
                        depth = depth - pop + push;
                    }
                    Require(depth == initial, "Inserted block changes original stack height");
                    groups++;
                }
                Require(groups == 2, "Unexpected insertion blocks (winner/index callbacks, no diagnostic entry callback)");
            }
            private static int Pops(Instruction i)
            {
                if (i.Operand is MethodReference m && (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt))
                    return m.Parameters.Count + (m.HasThis ? 1 : 0);
                switch (i.OpCode.StackBehaviourPop)
                {
                    case StackBehaviour.Pop0: return 0;
                    case StackBehaviour.Pop1: case StackBehaviour.Popi: case StackBehaviour.Popref: return 1;
                    default: throw new Exception("Unexpected inserted pop: " + i);
                }
            }
            private static int Pushes(Instruction i)
            {
                if (i.Operand is MethodReference m && (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt))
                    return m.ReturnType.FullName == "System.Void" ? 0 : 1;
                switch (i.OpCode.StackBehaviourPush)
                {
                    case StackBehaviour.Push0: return 0;
                    case StackBehaviour.Push1: case StackBehaviour.Pushi: case StackBehaviour.Pushref: return 1;
                    case StackBehaviour.Push1_push1: return 2;
                    default: throw new Exception("Unexpected inserted push: " + i);
                }
            }
        }
    }
}
