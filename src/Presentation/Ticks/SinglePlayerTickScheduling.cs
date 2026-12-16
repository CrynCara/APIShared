using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using APIShared.Internal;
using APIShared.Patching;
using HarmonyLib;

namespace APIShared.Presentation
{
    /// <summary>Exclusive, process-lifetime settings for accelerated singleplayer tick scheduling.</summary>
    public sealed class SinglePlayerTickRegistration
    {
        internal volatile SinglePlayerTickSettings Settings;

        internal SinglePlayerTickRegistration() { }

        /// <summary>Changes the policy atomically. Vanilla remains responsible for the actual game-speed setting.
        /// A buffer maximum of zero uses the size of the picture-buffer pool.
        /// The yield interval limits voluntary worker pauses while Unity is waiting for engine time.</summary>
        public void Configure(bool enabled, int backlogMilliseconds, bool drainAllBuffers, int maximumBuffersPerUpdate = 0,
            bool clockCredit = true, bool waitForFreeBuffer = true, int yieldEveryMilliseconds = 15)
        {
            if (backlogMilliseconds < 10 || backlogMilliseconds > 2000) throw new ArgumentOutOfRangeException(nameof(backlogMilliseconds));
            if (maximumBuffersPerUpdate < 0 || maximumBuffersPerUpdate > 64) throw new ArgumentOutOfRangeException(nameof(maximumBuffersPerUpdate));
            if (yieldEveryMilliseconds < 0 || yieldEveryMilliseconds > 1000)
                throw new ArgumentOutOfRangeException(nameof(yieldEveryMilliseconds));
            Settings = new SinglePlayerTickSettings(enabled, backlogMilliseconds, drainAllBuffers, maximumBuffersPerUpdate,
                clockCredit, waitForFreeBuffer, yieldEveryMilliseconds);
        }
    }

    internal sealed class SinglePlayerTickSettings
    {
        internal readonly bool Enabled, DrainAll, ClockCredit, WaitForFreeBuffer;
        internal readonly int BacklogMilliseconds, MaximumBuffers, YieldEveryMilliseconds;

        internal SinglePlayerTickSettings(bool enabled, int backlogMilliseconds, bool drainAll, int maximumBuffers,
            bool clockCredit, bool waitForFreeBuffer, int yieldEveryMilliseconds)
        {
            Enabled = enabled; BacklogMilliseconds = backlogMilliseconds; DrainAll = drainAll; MaximumBuffers = maximumBuffers;
            ClockCredit = clockCredit; WaitForFreeBuffer = waitForFreeBuffer; YieldEveryMilliseconds = yieldEveryMilliseconds;
        }
    }

    /// <summary>Owns the optional high-rate singleplayer clock and picture-buffer backpressure.
    /// The original engine run, state publication, rendering and network processing remain the callers.</summary>
    public static class SinglePlayerTickScheduling
    {
        private const string PatchId = "singleplayer-clock";
        private const int ClockPatchCount = 6;
        private static readonly object Gate = new object();
        private static readonly Dictionary<MethodBase, int> ClockPatches = new Dictionary<MethodBase, int>();
        private static SinglePlayerTickRegistration owner;
        private static string ownerGuid;
        private static Exception failure;
        private static volatile bool installed, renderLimitReady;
        private static int clockMask;
        private static FieldInfo queueField, inEngineField;
        private static AccessTools.FieldRef<Director, int> queue;
        private static AccessTools.FieldRef<Director, bool> running, inEngine;
        private static AccessTools.FieldRef<Director, double> frameTime;
        private static AccessTools.FieldRef<MemoryBuffers, List<MemoryBuffers.MemBuffer>> pool;
        private static Director clockDirector, saveDirector;
        private static int saveDepth;
        private static long lastUnityUpdate;
        private static readonly TickCredit Credit = new TickCredit();
        [ThreadStatic] private static Director acceleratedClaim;
        [ThreadStatic] private static bool missingWriteBuffer;
        [ThreadStatic] private static long lastYield;
        [ThreadStatic] private static RenderLease readLease;

        /// <summary>Reserves scheduling for one BepInEx owner. Register in Awake, before the Director's worker starts.
        /// Failure leaves Vanilla timing and reports its cause. Repeating the same owner's request returns its handle.</summary>
        public static bool TryRegister(string pluginGuid, out SinglePlayerTickRegistration registration, out string reason)
        {
            registration = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(pluginGuid)) { reason = "An owner GUID is required."; return false; }
            lock (Gate)
            {
                if (owner != null && !string.Equals(ownerGuid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                { reason = "Tick scheduling is already registered by " + ownerGuid; return false; }
                try
                {
                    if (failure != null) throw failure;
                    if (!installed) Install();
                    if (owner == null)
                    {
                        ownerGuid = pluginGuid;
                        Volatile.Write(ref owner, new SinglePlayerTickRegistration());
                    }
                    registration = owner;
                    return true;
                }
                catch (Exception error)
                {
                    failure = error;
                    reason = error.GetBaseException().Message;
                    RuntimeHealth.Failure(RuntimeHealth.ProcessLogger, "Presentation/" + PatchId, true, reason);
                    return false;
                }
            }
        }

        internal static bool IsAccelerated(Director director) => ActiveSettings(director) != null;

        private static SinglePlayerTickSettings ActiveSettings(Director director)
        {
            var settings = Volatile.Read(ref owner)?.Settings;
            if (!installed || Volatile.Read(ref clockMask) != (1 << ClockPatchCount) - 1 || settings?.Enabled != true ||
                ReferenceEquals(director, null) || director.MultiplayerGame || !running(director)) return null;
            double seconds = frameTime(director);
            return seconds >= 1.0 / ushort.MaxValue && seconds < 1.0 / 90.5 ? settings : null;
        }

        private static void Install()
        {
            var thread = Field(typeof(Director), "simThread", typeof(Thread));
            var director = Director.instance;
            if (!ReferenceEquals(director, null) && thread.GetValue(director) is Thread worker && worker.IsAlive)
                throw new InvalidOperationException("The Director simulation worker has already started.");
            queueField = Field(typeof(Director), "FramesToProcess", typeof(int));
            inEngineField = Field(typeof(Director), "InEngine", typeof(bool));
            queue = AccessTools.FieldRefAccess<Director, int>(queueField);
            inEngine = AccessTools.FieldRefAccess<Director, bool>(inEngineField);
            running = AccessTools.FieldRefAccess<Director, bool>(Field(typeof(Director), "engineRunning", typeof(bool)));
            frameTime = AccessTools.FieldRefAccess<Director, double>(Field(typeof(Director), "engineFrameTime", typeof(double)));
            pool = AccessTools.FieldRefAccess<MemoryBuffers, List<MemoryBuffers.MemBuffer>>(
                Field(typeof(MemoryBuffers), "bufferPool", typeof(List<MemoryBuffers.MemBuffer>)));

            var timer = Method(typeof(Director), "MyFixedUpdate", typeof(object));
            var early = Method(typeof(Director), nameof(Director.forceEarlyEngine));
            var start = Method(typeof(Director), nameof(Director.startSimThread));
            var stop = Method(typeof(Director), nameof(Director.stopSimThread));
            var loop = Method(typeof(Director), "runSimTickTest");
            var update = Method(typeof(Director), "Update");
            foreach (var target in new[] { timer, early, start, stop, loop, update })
            {
                EditClock(PatchProcessor.GetOriginalInstructions(target), target).ToList();
                ClockPatches.Add(target, 1 << ClockPatches.Count);
            }
            var harmony = new Harmony(APISharedPlugin.PluginGuid + "." + PatchId);
            foreach (var target in ClockPatches.Keys)
                harmony.Patch(target, transpiler: Hook(nameof(EditSafely)));
            if (Volatile.Read(ref clockMask) != (1 << ClockPatchCount) - 1)
                throw new InvalidOperationException("The live Director clock IL differs from the original audit.");
            harmony.Patch(timer, prefix: Hook(nameof(ResetClockWhenPaused)));
            harmony.Patch(loop, finalizer: Hook(nameof(EndWorker)));
            harmony.Patch(Method(typeof(Director), nameof(Director.SafeToSave), typeof(bool)),
                prefix: Hook(nameof(BeginSave)), finalizer: Hook(nameof(EndSave)));
            harmony.Patch(Method(typeof(EngineInterface), nameof(EngineInterface.run), typeof(bool)),
                finalizer: Hook(nameof(AfterRun)));
            harmony.Patch(Method(typeof(MemoryBuffers), nameof(MemoryBuffers.getFreeBuffer), typeof(bool)),
                postfix: Hook(nameof(AfterFreeBuffer)));
            harmony.Patch(Method(typeof(MemoryBuffers), nameof(MemoryBuffers.getNextBufferToRender)), postfix: Hook(nameof(AfterClaimRead)));
            harmony.Patch(Method(typeof(MemoryBuffers), nameof(MemoryBuffers.returnBuffer), typeof(MemoryBuffers.MemBuffer)),
                postfix: Hook(nameof(AfterReturn)));
            harmony.Patch(update, prefix: Hook(nameof(BeginUpdate)), finalizer: Hook(nameof(EndUpdate)));
            installed = true;
        }

        private static FieldInfo Field(Type ownerType, string name, Type fieldType)
        {
            var field = AccessTools.DeclaredField(ownerType, name);
            if (field == null || field.IsStatic || field.FieldType != fieldType) throw new MissingFieldException(ownerType.Name, name);
            return field;
        }

        private static MethodInfo Method(Type type, string name, params Type[] parameters) =>
            AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.Name, name);

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(SinglePlayerTickScheduling), name);

        private static IEnumerable<CodeInstruction> EditSafely(IEnumerable<CodeInstruction> code, MethodBase __originalMethod) =>
            SafeTranspiler.Run(APISharedPlugin.PluginGuid, PatchId + "-" + __originalMethod.Name, code,
                original => EditClock(original, __originalMethod), RuntimeHealth.ProcessLogger, applied =>
                {
                    lock (Gate)
                    {
                        int bit = ClockPatches[__originalMethod];
                        Volatile.Write(ref clockMask, applied ? clockMask | bit : clockMask & ~bit);
                        if (__originalMethod.Name == "Update") renderLimitReady = applied;
                    }
                });

        private static IEnumerable<CodeInstruction> EditClock(IEnumerable<CodeInstruction> source, MethodBase target)
        {
            var code = source.ToList();
            if (target.Name == "Update")
            {
                int release = Unique(code, instruction => Calls(instruction, typeof(MemoryBuffers), nameof(MemoryBuffers.returnBuffer)));
                int limit = Unique(code, instruction => instruction.opcode == OpCodes.Ldc_I4_3);
                if (limit <= release || limit == 0 || !code[limit - 1].IsLdloc() ||
                    !Is(code, limit + 1, OpCodes.Bge, OpCodes.Bge_S))
                    throw new InvalidOperationException("Director.Update drain-loop comparison differs.");
                code[limit].opcode = OpCodes.Call;
                code[limit].operand = Method(typeof(SinglePlayerTickScheduling), nameof(RenderLimit));
                return code;
            }
            int write = Unique(code, instruction => instruction.opcode == OpCodes.Stfld && Equals(instruction.operand, queueField));
            if (target.Name == "runSimTickTest")
            {
                int start = write - 8;
                if (!Is(code, start - 1, OpCodes.Ble, OpCodes.Ble_S) || !Is(code, start, OpCodes.Ldarg_0) ||
                    !Is(code, start + 1, OpCodes.Ldc_I4_1) ||
                    !FieldAt(code, start + 2, OpCodes.Stfld, inEngineField) ||
                    !CheckedCounter(code, write, OpCodes.Sub))
                    throw new InvalidOperationException("Director worker admission body differs.");
                object idle = code[start - 1].operand;
                Replace(code, start + 1, 8, Call(nameof(ClaimTick), typeof(Director)), new CodeInstruction(OpCodes.Brfalse, idle));
                return code;
            }
            if (target.Name == nameof(Director.startSimThread) || target.Name == nameof(Director.stopSimThread))
            {
                if (!Is(code, write - 2, OpCodes.Ldarg_0) || !Is(code, write - 1, OpCodes.Ldc_I4_0))
                    throw new InvalidOperationException("Director queue reset differs.");
                Replace(code, write - 1, 2, Call(nameof(ResetQueue), typeof(Director)));
                return code;
            }
            if (!CheckedCounter(code, write, OpCodes.Add)) throw new InvalidOperationException("Director queue increment differs.");
            Replace(code, write - 4, 5, Call(target.Name == "MyFixedUpdate" ? nameof(CreditTick) : nameof(ForceTick), typeof(Director)));
            return code;
        }

        private static bool CheckedCounter(List<CodeInstruction> code, int write, OpCode arithmetic) =>
            Is(code, write - 5, OpCodes.Ldarg_0) && Is(code, write - 4, OpCodes.Ldarg_0) &&
            FieldAt(code, write - 3, OpCodes.Ldfld, queueField) &&
            Is(code, write - 2, OpCodes.Ldc_I4_1) && Is(code, write - 1, arithmetic);

        private static bool FieldAt(List<CodeInstruction> code, int index, OpCode opcode, FieldInfo field) =>
            Is(code, index, opcode) && Equals(code[index].operand, field);

        private static bool Is(List<CodeInstruction> code, int index, OpCode opcode, OpCode? alternative = null) =>
            index >= 0 && index < code.Count && (code[index].opcode == opcode || code[index].opcode == alternative);

        private static bool Calls(CodeInstruction instruction, Type type, string method) =>
            (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
            instruction.operand is MethodInfo target && target.DeclaringType == type && target.Name == method;

        private static int Unique(List<CodeInstruction> code, Predicate<CodeInstruction> predicate)
        {
            int result = code.FindIndex(predicate);
            if (result < 0 || code.FindIndex(result + 1, predicate) >= 0)
                throw new InvalidOperationException("Expected a unique Director IL anchor.");
            return result;
        }

        private static CodeInstruction Call(string name, params Type[] parameters) =>
            new CodeInstruction(OpCodes.Call, Method(typeof(SinglePlayerTickScheduling), name, parameters));

        private static void Replace(List<CodeInstruction> code, int start, int count, params CodeInstruction[] replacement)
        {
            for (int i = start; i < start + count; i++)
                if (code[i].blocks.Count != 0 || code[i].labels.Count != 0)
                    throw new InvalidOperationException("Director edit crosses an incoming branch or exception boundary.");
            code.RemoveRange(start, count);
            code.InsertRange(start, replacement);
        }

        private static void ResetClockWhenPaused(Director __instance)
        {
            if (!installed || !__instance.Paused) return;
            lock (Gate)
                if (ReferenceEquals(clockDirector, __instance)) Credit.Reset();
        }

        private static void CreditTick(Director director)
        {
            lock (Gate)
            {
                if (!running(director) || director.Paused || ReferenceEquals(saveDirector, director)) return;
                var settings = ActiveSettings(director);
                if (settings?.ClockCredit != true)
                {
                    if (ReferenceEquals(clockDirector, director)) Credit.Reset();
                    Interlocked.Increment(ref queue(director));
                    return;
                }
                if (!ReferenceEquals(clockDirector, director)) { clockDirector = director; Credit.Reset(); }
                int due = Credit.Take(Stopwatch.GetTimestamp(), Stopwatch.Frequency, 1.0 / frameTime(director),
                    settings.BacklogMilliseconds, Volatile.Read(ref queue(director)));
                if (due > 0) Interlocked.Add(ref queue(director), due);
            }
        }

        private static void ForceTick(Director director)
        {
            lock (Gate)
                if (running(director) && !ReferenceEquals(saveDirector, director))
                    Interlocked.CompareExchange(ref queue(director), 1, 0);
        }

        private static void ResetQueue(Director director)
        {
            lock (Gate)
            {
                Interlocked.Exchange(ref queue(director), 0);
                if (ReferenceEquals(clockDirector, director)) Credit.Reset();
            }
        }

        private static bool ClaimTick(Director director)
        {
            lock (Gate)
            {
                if (queue(director) <= 0 || ReferenceEquals(saveDirector, director)) return false;
                var settings = ActiveSettings(director);
                if (settings?.WaitForFreeBuffer == true && !HasFreeBuffer()) return false;
                Volatile.Write(ref inEngine(director), true);
                Interlocked.Decrement(ref queue(director));
                acceleratedClaim = settings != null ? director : null;
                missingWriteBuffer = false;
                return true;
            }
        }

        private static bool HasFreeBuffer()
        {
            var buffers = MemoryBuffers.instance;
            if (buffers == null) return false;
            var slots = pool(buffers);
            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                if (!Volatile.Read(ref slot.locked) && !Volatile.Read(ref slot.gotData)) return true;
            }
            return false;
        }

        private static void AfterFreeBuffer(bool __0, MemoryBuffers.MemBuffer __result)
        {
            if (!ReferenceEquals(acceleratedClaim, null) && __0 && __result == null) missingWriteBuffer = true;
        }

        private static Exception AfterRun(Exception __exception)
        {
            var claimed = acceleratedClaim;
            acceleratedClaim = null;
            if (ReferenceEquals(claimed, null) || __exception != null) return __exception;
            var settings = ActiveSettings(claimed);
            if (missingWriteBuffer && settings?.WaitForFreeBuffer == true)
            {
                lock (Gate)
                    if (!ReferenceEquals(saveDirector, claimed) && ActiveSettings(claimed) != null && !claimed.Paused)
                        Interlocked.Increment(ref queue(claimed));
                YieldWorker();
            }
            else if (settings?.YieldEveryMilliseconds > 0 &&
                ShouldYield(Stopwatch.GetTimestamp(), Stopwatch.Frequency, Volatile.Read(ref lastUnityUpdate),
                    lastYield, settings.YieldEveryMilliseconds))
                YieldWorker();
            return __exception;
        }

        // The worker is outside EngineInterface.threadLock here. Let Unity catch up after a
        // 50 ms frame gap, while leaving a steady render loop and a CPU-bound map alone.
        internal static bool ShouldYield(long now, long frequency, long lastUpdate, long previousYield, int interval) =>
            interval > 0 && lastUpdate > 0 && now - lastUpdate >= frequency / 20 &&
            now - previousYield >= interval * frequency / 1000;

        private static void YieldWorker()
        {
            Thread.Sleep(1);
            lastYield = Stopwatch.GetTimestamp();
        }

        private static Exception EndWorker(Director __instance, Exception __exception)
        {
            acceleratedClaim = null;
            Volatile.Write(ref inEngine(__instance), false);
            return __exception;
        }

        private static void BeginSave(Director __instance, out bool __state)
        {
            __state = false;
            if (ActiveSettings(__instance) == null) return;
            lock (Gate)
            {
                if (saveDirector != null && !ReferenceEquals(saveDirector, __instance)) return;
                saveDirector = __instance;
                ++saveDepth;
                __state = true;
                Interlocked.Exchange(ref queue(__instance), 0);
                Credit.Reset();
            }
        }

        private static Exception EndSave(bool __state, Exception __exception)
        {
            if (__state)
                lock (Gate)
                    if (--saveDepth == 0) saveDirector = null;
            return __exception;
        }

        private static int RenderLimit()
        {
            var settings = ActiveSettings(Director.instance);
            return !renderLimitReady || settings?.DrainAll != true ? 3 :
                settings.MaximumBuffers > 0 ? settings.MaximumBuffers :
                MemoryBuffers.instance == null ? 3 : pool(MemoryBuffers.instance).Count;
        }

        private struct RenderLease
        {
            internal bool InUpdate;
            internal MemoryBuffers Pool;
            internal MemoryBuffers.MemBuffer Buffer;
        }

        private static void BeginUpdate(out RenderLease __state)
        {
            __state = readLease;
            readLease = new RenderLease { InUpdate = installed };
        }

        private static void AfterClaimRead(MemoryBuffers __instance, MemoryBuffers.MemBuffer __result)
        {
            if (!readLease.InUpdate || __result == null) return;
            readLease.Pool = __instance;
            readLease.Buffer = __result;
        }

        private static void AfterReturn(MemoryBuffers __instance, MemoryBuffers.MemBuffer __0, bool __runOriginal)
        {
            if (__runOriginal && ReferenceEquals(readLease.Pool, __instance) && ReferenceEquals(readLease.Buffer, __0))
                readLease.Buffer = null;
        }

        private static Exception EndUpdate(RenderLease __state, Exception __exception)
        {
            Volatile.Write(ref lastUnityUpdate, Stopwatch.GetTimestamp());
            var lease = readLease;
            readLease = __state;
            if (lease.Buffer != null && lease.Buffer.locked && !lease.Buffer.beingFilled)
            {
                try { lease.Pool.returnBuffer(lease.Buffer); }
                catch (Exception error)
                {
                    RuntimeHealth.Failure(RuntimeHealth.ProcessLogger, "Presentation/" + PatchId + "/read-buffer", false,
                        "Could not return a claimed render buffer: " + error.Message);
                    return __exception ?? error;
                }
            }
            return __exception;
        }
    }

    // Called with the Director queue lock held. Credit that exceeds the cap expires.
    internal sealed class TickCredit
    {
        private double rate;
        private long anchor, accounted;

        internal void Reset() => rate = 0;

        internal int Take(long now, long frequency, double ticksPerSecond, int backlogMilliseconds, int pending)
        {
            if (rate != ticksPerSecond)
            {
                rate = ticksPerSecond;
                anchor = now;
                accounted = 0;
            }
            long due = (long)((now - anchor) * rate / frequency) + 1;
            long newlyDue = Math.Max(0, due - accounted);
            accounted = due;
            int room = Math.Max(0, Math.Max(4, (int)(rate * backlogMilliseconds / 1000.0)) - pending);
            return (int)Math.Min(newlyDue, room);
        }
    }
}
