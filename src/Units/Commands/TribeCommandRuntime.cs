using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using APIShared.Patching;
using APIShared.Events;
using APIShared.Internal;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using RedBird.Core.Memory;
using SHCDESE.Detours;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Tribes;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Units
{
    // Keep the scope outside SE's Pre/Original/Post decision, including paths where SE omits Post.
    // The existing effective-order IL edit still observes the actual native call inside this scope.
    internal static class TribeCommandRuntime
    {
        private sealed class Registration
        {
            internal RegistrationKey Key;
            internal Func<int, bool, object> Begin;
            internal Func<object, long, long> Returned;
            internal Action<object> End;
            internal Action<TribeIssueOrderWithTargetEventArgs> AcceptedTarget;
        }

        private sealed class Frame
        {
            internal Frame Parent;
            internal Registration[] Entries;
            internal object[] States;
            internal object FirstState;
            internal int MoveTribe;
            internal bool IsMove;
            internal long? NativeResult;
            internal UnitOrders.Dispatch Programmatic;
        }

        private static readonly object Gate = new object();
        private static readonly object Failed = new object();
        private static Registration[] registrations = Array.Empty<Registration>();
        private static Hook moveHook, targetHook;
        private static SafeIlHook acceptedHook;
        private static BulkTribeDetours.c_game_tribe_issueorder_movehere_delegate moveOriginal;
        private static BulkTribeDetours.c_game_tribe_issueorder_withtarget_delegate targetOriginal;
        private static int ready, failed;
        [ThreadStatic] private static Frame current;

        internal static bool IsApplied => Volatile.Read(ref ready) != 0 &&
            Volatile.Read(ref failed) == 0 && acceptedHook?.IsApplied == true &&
            moveHook?.IsApplied == true && targetHook?.IsApplied == true;

        internal static bool IsDispatching => current != null && IsApplied;

        internal static bool TryGetNativeResult(out long result)
        {
            long? value = current?.NativeResult;
            result = value.GetValueOrDefault();
            return value.HasValue;
        }

        // Called by the existing IL bridge after the actual Original returns, before legacy Post.
        internal static void RecordNativeResult(bool isMove, long result, int tribe, TribeAICommand command = default)
        {
            Frame frame = current;
            if (frame == null || frame.IsMove != isMove) return;
            frame.NativeResult = result;
            if (frame.Programmatic?.GroupId == tribe) frame.Programmatic.ObserveNative(result, command);
        }

        internal static bool IsMovingTribe(int tribeId)
        {
            if (tribeId <= 0) return false;
            for (Frame frame = current; frame != null; frame = frame.Parent)
                if (frame.MoveTribe == tribeId) return true;
            return false;
        }

        internal static bool TryRegister(string owner, string id, Func<int, bool, object> begin,
            Func<object, long, long> returned, Action<object> end, Action<TribeIssueOrderWithTargetEventArgs> acceptedTarget,
            out string reason, int order)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) ||
                (begin == null && returned == null && end == null && acceptedTarget == null))
            {
                reason = "An owner, registration ID and at least one callback are required.";
                return false;
            }
            lock (Gate)
            {
                if (OrderedRegistrations.Contains(registrations, entry => entry.Key, owner, id))
                {
                    reason = "A group command participant already uses this owner and registration ID.";
                    return false;
                }
                try { Initialize(); }
                catch (Exception error)
                {
                    reason = error.Message;
                    return false;
                }
                var entry = new Registration
                {
                    Key = new RegistrationKey(owner, id, order), Begin = begin, Returned = returned,
                    End = end, AcceptedTarget = acceptedTarget
                };
                Volatile.Write(ref registrations, OrderedRegistrations.WithAdded(registrations, entry, item => item.Key));
            }
            reason = null;
            return true;
        }

        internal static void EnsureInitialized()
        {
            lock (Gate) Initialize();
        }

        private static void Initialize()
        {
            if (IsApplied) return;
            if (moveHook != null || targetHook != null || acceptedHook != null)
                throw new InvalidOperationException("The published command boundary is unavailable; restart is required.");
            Type type = typeof(BulkTribeDetours);
            var move = type.GetMethod(nameof(BulkTribeDetours.c_game_tribe_issueorder_movehere_hook_impl),
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(NativePointer<GameTribeManager>), typeof(int),
                    typeof(int), typeof(int), typeof(short), typeof(int), typeof(TribeMoveType) }, null);
            var target = type.GetMethod(nameof(BulkTribeDetours.c_game_tribe_issueorder_withtarget_hook_impl),
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(NativePointer<GameTribeManager>), typeof(int),
                    typeof(TribeAICommand), typeof(int), typeof(int), typeof(int) }, null);
            if (move == null || target == null || move.ReturnType != typeof(long) || target.ReturnType != typeof(long))
                throw new MissingMethodException("The installed SE command publisher signature changed.");
            // SafeIlHook validates and compiles the actual transform before publication.
            if (!SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.Command.AcceptedTarget", target,
                    TransformAcceptedTarget, null, out acceptedHook, out string reason))
                throw new InvalidOperationException(reason);
            acceptedHook.Rebuilt += OnRebuilt;
            // Assign each root before Apply. A successfully published member is retained
            // permanently if a later member fails; ready remains false for that cohort.
            moveHook = new Hook(move, (BulkTribeDetours.c_game_tribe_issueorder_movehere_delegate)Move,
                new HookConfig { ManualApply = true, ID = "APIShared.Command.MoveLifetime" });
            moveOriginal = moveHook.GenerateTrampoline<BulkTribeDetours.c_game_tribe_issueorder_movehere_delegate>();
            moveHook.Apply();
            targetHook = new Hook(target, (BulkTribeDetours.c_game_tribe_issueorder_withtarget_delegate)Target,
                new HookConfig { ManualApply = true, ID = "APIShared.Command.TargetLifetime" });
            targetOriginal = targetHook.GenerateTrampoline<BulkTribeDetours.c_game_tribe_issueorder_withtarget_delegate>();
            targetHook.Apply();
            if (!acceptedHook.IsApplied) throw new InvalidOperationException(acceptedHook.Diagnostic);
            Volatile.Write(ref ready, 1);
        }

        private static void OnRebuilt(SafeIlHook hook)
        {
            // MonoMod holds its patch lock on an arbitrary thread. No simulation or
            // Unity work here; the simulation consumer observes the permanent latch.
            if (!hook.IsApplied) Interlocked.Exchange(ref failed, 1);
        }

        internal static void TransformAcceptedTarget(ILContext il)
        {
            var instructions = il.Body.Instructions;
            string args = typeof(TribeIssueOrderWithTargetEventArgs).FullName;
            var raises = instructions.Where(i => i.Operand is MethodReference method && method.Name == "Raise" &&
                method.DeclaringType is GenericInstanceType generic && generic.GenericArguments.Count == 1 &&
                generic.GenericArguments[0].FullName == args).ToArray();
            if (raises.Length != 2) throw new InvalidOperationException("SE target publisher must have exactly Pre and Post Raise calls.");
            int index = instructions.IndexOf(raises[0]);
            if (index < 2 || !instructions[index - 1].MatchLdloc(out int local) ||
                index + 3 >= instructions.Count || !instructions[index + 1].MatchLdloc(local) ||
                !(instructions[index + 2].Operand is MethodReference skip) ||
                skip.DeclaringType.FullName != typeof(EventHookBase).FullName || skip.Name != "get_SkipOriginalFunction" ||
                (instructions[index + 3].OpCode != OpCodes.Brtrue && instructions[index + 3].OpCode != OpCodes.Brtrue_S))
                throw new InvalidOperationException("SE target Pre Raise/argument/Skip decision changed.");
            // The same typed local must originate in the Pre constructor; neither a
            // second event nor an unrelated local may masquerade as the acceptance point.
            var stores = instructions.Take(index).Where(i => i.MatchStloc(local)).ToArray();
            if (stores.Length != 1 || !(stores[0].Previous?.Operand is MethodReference ctor) ||
                ctor.Name != ".ctor" || ctor.DeclaringType.FullName != args || ctor.Parameters.Count != 6)
                throw new InvalidOperationException("SE target Pre argument provenance changed.");
            int constructor = instructions.IndexOf(stores[0].Previous);
            if (constructor < 6 || !instructions[constructor - 6].MatchLdcI4((int)EventHookPhase.Pre) ||
                !Enumerable.Range(1, 5).All(argument => instructions[constructor - 6 + argument].MatchLdarg(argument)))
                throw new InvalidOperationException("SE target event is no longer constructed as Pre from the five dispatch arguments.");
            object destination = instructions[index + 3].Operand;
            var branch = destination is ILLabel label ? label.Target : destination as Instruction;
            if (branch == null || instructions.IndexOf(branch) <= instructions.IndexOf(raises[1]))
                throw new InvalidOperationException("SE target veto no longer skips Original and Post.");
            var cursor = new ILCursor(il);
            cursor.Goto(raises[0], MoveType.After);
            cursor.Emit(OpCodes.Ldloc, il.Body.Variables[local]);
            cursor.EmitDelegate<Action<TribeIssueOrderWithTargetEventArgs>>(AcceptedTarget);
        }

        private static void AcceptedTarget(TribeIssueOrderWithTargetEventArgs args)
        {
            if (current == null || !IsApplied || args.Phase != EventHookPhase.Pre || args.SkipOriginalFunction) return;
            Frame frame = current;
            for (int i = 0; i < frame.Entries.Length && !args.SkipOriginalFunction; i++)
            {
                if (ReferenceEquals(State(frame, i), Failed)) continue;
                var callback = frame.Entries[i].AcceptedTarget;
                if (callback == null) continue;
                var previous = (args.TribeId, args.AICommand, args.TargetValue1, args.TargetValue2, args.a6,
                    args.SkipOriginalFunction, args.ReturnValue);
                try { callback(args); }
                catch (Exception error)
                {
                    (args.TribeId, args.AICommand, args.TargetValue1, args.TargetValue2, args.a6,
                        args.SkipOriginalFunction, args.ReturnValue) = previous;
                    Report(frame.Entries[i], "accepted target", error);
                }
            }
        }

        private static Frame Begin(int tribe, bool move, Registration[] entries, UnitOrders.Dispatch programmatic)
        {
            var frame = new Frame
            {
                Parent = current, MoveTribe = move ? tribe : 0, IsMove = move, Entries = entries, Programmatic = programmatic,
                States = entries.Length > 1 ? new object[entries.Length] : null
            };
            current = frame;
            for (int i = 0; i < entries.Length; i++)
            {
                object state;
                try { state = entries[i].Begin?.Invoke(tribe, move); }
                catch (Exception error)
                {
                    state = Failed;
                    Report(entries[i], "begin", error);
                }
                if (i == 0) frame.FirstState = state;
                else frame.States[i] = state;
            }
            return frame;
        }

        private static object State(Frame frame, int index) => index == 0 ? frame.FirstState : frame.States[index];

        private static long Returned(Frame frame, long result)
        {
            for (int i = frame.Entries.Length - 1; i >= 0; i--)
            {
                object state = State(frame, i);
                if (ReferenceEquals(state, Failed)) continue;
                try
                {
                    var callback = frame.Entries[i].Returned;
                    if (callback != null) result = callback(state, result);
                }
                catch (Exception error) { Report(frame.Entries[i], "return", error); }
            }
            return result;
        }

        private static void End(Frame frame)
        {
            try
            {
                for (int i = frame.Entries.Length - 1; i >= 0; i--)
                {
                    object state = State(frame, i);
                    if (ReferenceEquals(state, Failed)) continue;
                    try { frame.Entries[i].End?.Invoke(state); }
                    catch (Exception error) { Report(frame.Entries[i], "end", error); }
                }
            }
            finally { current = frame.Parent; }
        }

        private static long Move(NativePointer<GameTribeManager> manager, int tribe, int x, int y, short patrol, int newOrder, TribeMoveType mode)
        {
            var entries = Volatile.Read(ref registrations);
            // A failed Accepted rebuild disables that phase. Published lifetime wrappers still
            // finish Pathfinding and other consumers' scopes around ordinary Extender events.
            var programmatic = UnitOrders.ClaimPublisher(tribe, true);
            if (entries.Length == 0 && programmatic == null) return moveOriginal(manager, tribe, x, y, patrol, newOrder, mode);
            Frame frame = Begin(tribe, true, entries, programmatic);
            try
            {
                long result = moveOriginal(manager, tribe, x, y, patrol, newOrder, mode);
                result = Returned(frame, result);
                if (programmatic != null) programmatic.PublisherResult = result;
                return result;
            }
            finally { End(frame); }
        }

        private static long Target(NativePointer<GameTribeManager> manager, int tribe, TribeAICommand command, int first, int second, int extra)
        {
            var entries = Volatile.Read(ref registrations);
            var programmatic = UnitOrders.ClaimPublisher(tribe, false);
            if (entries.Length == 0 && programmatic == null) return targetOriginal(manager, tribe, command, first, second, extra);
            Frame frame = Begin(tribe, false, entries, programmatic);
            try
            {
                long result = targetOriginal(manager, tribe, command, first, second, extra);
                result = Returned(frame, result);
                if (programmatic != null) programmatic.PublisherResult = result;
                return result;
            }
            finally { End(frame); }
        }

        private static void Report(Registration entry, string phase, Exception error)
        {
            try { RuntimeHealth.Failure(null, "group-command/" + entry.Key.Owner + "/" + entry.Key.Id,
                false, "Group command " + phase + " callback failed: " + error.Message); }
            catch { }
        }
    }
}
