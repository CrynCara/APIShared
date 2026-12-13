using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using RedBird.Core.Memory;

namespace APIShared
{
    // Safety net against a RedBird deadlock (RedBird 1.6.0; the net48 build of 1.7.0 is unchanged):
    // NativeDetour.Enable() with SuspendThreadsDuringPatch (the NativeX64 default) suspends every other
    // thread in ThreadPatchScope.ApplyCritical and only then calls its Windows P/Invokes for the first
    // time. The runtime creates those marshalling stubs lazily (process heap, JIT/loader locks), so a
    // suspended thread holding such a lock hangs the first suspending patch of the process forever.
    // APIShared's own startup detours avoid suspension (NativeStartupPatchWindow); this binds the imports
    // once per process, early in Awake, for every later suspending patch of any mod. Additive: no patch,
    // option or hook changes. Never throws.
    // - Marshal.Prelink per method (PrelinkAll visits only public methods; these imports are internal):
    //   proven to remove the hang on CoreCLR and .NET Framework.
    // - One harmless call of each import used while peers are suspended (null thread handle, null address
    //   of size 0, null pointer arguments): Mono compiles the managed-to-native wrapper on the first call,
    //   and its Prelink only resolves the export. Pointer arguments are null because Mono's reflection
    //   rejects System.Reflection.Pointer boxes. The effect under the game's Unity Mono is not yet
    //   verified in game.
    // The AppDomain slot is shared with the mods' own workspace copy of this helper, so the
    // work and its log line happen once per process.
    internal static class RedBirdThreadPatchPrelink
    {
        private const string ImportType = "RedBird.Core.Memory.ThreadPatchScope+WindowsThreadMethods";
        internal const string ProcessSlot = "Serp.RedBirdThreadPatchPrelink.v1";
        private const uint PageReadOnly = 0x02;
        private static readonly object Gate = new object();

        // True when every import was prelinked and warmed; false (with a Warning) otherwise.
        internal static bool EnsureBound(ManualLogSource log)
        {
            lock (Gate)
            {
                try
                {
                    if (AppDomain.CurrentDomain.GetData(ProcessSlot) is bool done)
                        return done;
                }
                catch { }
                bool bound = Bind(out string problem, out int methods);
                try { AppDomain.CurrentDomain.SetData(ProcessSlot, bound); } catch { }
                if (bound)
                    NativeApiLog.Info(log, "RedBird thread-patch imports bound before the first suspending patch: " +
                        methods + " P/Invokes prelinked, 7 warmed (Mono effect unverified in game).");
                else
                    NativeApiLog.Warning(log, "RedBird thread-patch imports could not be bound in advance; a suspending " +
                        "detour of any mod may still hang the first time: " + problem);
                return bound;
            }
        }

        private static bool Bind(out string problem, out int methods)
        {
            methods = 0;
            var failures = new List<string>();
            Type imports;
            try { imports = typeof(CodePatch).Assembly.GetType(ImportType, false); }
            catch (Exception error) { problem = ImportType + " lookup failed: " + error.Message; return false; }
            if (imports == null)
            {
                problem = ImportType + " is missing in the installed RedBird.Core (internals changed).";
                return false;
            }
            foreach (MethodInfo method in imports.GetMethods(BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                try { Marshal.Prelink(method); methods++; }
                catch (Exception error) { failures.Add(method.Name + " prelink: " + error.GetType().Name + " " + error.Message); }
            }

            // Calls ThreadPatchScope.ApplyCritical makes while peers are suspended. Each one fails without
            // effect on its null thread handle (never valid; the current-thread pseudo handle is -2) or its
            // null address of size 0, before anything is read or written through a pointer argument.
            // Pointer arguments are passed as null, not as buffers: Mono's reflection rejects
            // System.Reflection.Pointer boxes (in-game 12.12.2026).
            Warm(imports, "SuspendThread", failures, IntPtr.Zero);
            Warm(imports, "ResumeThread", failures, IntPtr.Zero);
            Warm(imports, "GetExitCodeThread", failures, IntPtr.Zero, null);
            Warm(imports, "GetThreadContext", failures, IntPtr.Zero, null);
            Warm(imports, "SetThreadContext", failures, IntPtr.Zero, null);
            Warm(imports, "VirtualProtect", failures, IntPtr.Zero, UIntPtr.Zero, PageReadOnly, null);
            Warm(imports, "GetLastError", failures);
            problem = string.Join("; ", failures.ToArray());
            return failures.Count == 0;
        }

        private static void Warm(Type imports, string name, List<string> failures, params object[] arguments)
        {
            try
            {
                MethodInfo method = imports.GetMethod(name, BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (method == null || method.GetParameters().Length != arguments.Length)
                {
                    failures.Add(name + " is missing or has another signature");
                    return;
                }
                method.Invoke(null, arguments);
            }
            catch (TargetInvocationException error)
            {
                failures.Add(name + " warm-up: " + error.InnerException?.GetType().Name + " " + error.InnerException?.Message);
            }
            catch (Exception error) { failures.Add(name + " warm-up: " + error.GetType().Name + " " + error.Message); }
        }
    }
}
