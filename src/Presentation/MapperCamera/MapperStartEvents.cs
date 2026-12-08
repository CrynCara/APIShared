using System;
using System.Reflection;
using System.Threading;
using APIShared.Events;
using MonoMod.RuntimeDetour;

namespace APIShared.Presentation
{
    /// <summary>Observes the game's managed mapper-start call, including editor and missionless calls.</summary>
    public static class MapperStartEvents
    {
        private delegate int MapperCall(int mapper);
        private static readonly object installGate = new object();
        private static readonly MapperCall dispatch = Dispatch;
        private static readonly MapperStartBroker broker = new MapperStartBroker(Install);
        private static Hook hook;
        private static Func<int, int> original;

        /// <summary>Registers on the initialized Unity thread with a unique owner and registration ID.
        /// Callbacks receive the exact mapper and successful result on the original caller's thread.
        /// Starting callbacks run before camera observation. Completion runs after the native original and
        /// all camera cleanup. It is skipped if the original throws. The observer cannot replace, cancel or
        /// change the result. Registrations last for the process with logical activation through the returned
        /// handle. Order is ascending order, ordinal owner and registration ID. There is no replay.
        /// A start initiated by a lifecycle callback runs the original and the normal camera path without
        /// recursive lifecycle notification. A callback failure is isolated from the original and other observers.</summary>
        public static bool TryRegister(string ownerGuid, string registrationId, Action<int> starting,
            Action<int, int> completed, bool initiallyEnabled, out PresentationRegistration registration,
            out string reason, int order = 0)
        {
            if (!Internal.UnityMainThreadDispatch.IsMainThread)
            {
                registration = null;
                reason = "Register mapper start observers on the initialized Unity thread.";
                return false;
            }
            return broker.TryRegister(ownerGuid, registrationId, starting, completed,
                initiallyEnabled, out registration, out reason, order);
        }

        internal static void AttachCamera(MapperCameraBroker camera)
        {
            Install();
            broker.AttachCamera(camera);
        }

        private static void Install()
        {
            lock (installGate)
            {
                if (hook != null) return;
                var target = typeof(EngineInterface).GetMethod("StartMapperItem", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(int) }, null);
                if (target == null || target.ReturnType != typeof(int))
                    throw new MissingMethodException("Public EngineInterface.StartMapperItem(int) : int");

                // Preserve the existing detour identity when camera-only consumers use this same target.
                Hook candidate = null;
                try
                {
                    candidate = new Hook(target, dispatch,
                        new HookConfig { ManualApply = true, ID = "APIShared.MapperSelectionCamera" });
                    original = candidate.GenerateTrampoline<MapperCall>().Invoke;
                    candidate.Apply();
                    if (!candidate.IsApplied) throw new InvalidOperationException("Mapper start publication incomplete.");
                    hook = candidate;
                }
                catch
                {
                    candidate?.Dispose();
                    original = null;
                    throw;
                }
            }
        }

        private static int Dispatch(int mapper) => broker.Invoke(mapper, original);
    }

    // Shares the production invocation and snapshot logic with managed camera/lifecycle tests.
    internal sealed class MapperStartBroker
    {
        private sealed class StartArgs : InterceptionPreEventArgs
        {
            internal readonly int Mapper;
            internal StartArgs(int mapper) { Mapper = mapper; }
            internal override object Capture() => null;
            internal override void Restore(object snapshot) { }
        }

        private readonly struct StartResult
        {
            internal readonly int Mapper, Result;
            internal StartResult(int mapper, int result) { Mapper = mapper; Result = result; }
        }

        private static readonly Func<StartResult, object, StartResult> ResultFactory = (result, _) => result;
        private readonly InterceptionEvent<StartArgs, StartResult> lifecycle;
        private MapperCameraBroker camera;

        internal MapperStartBroker(Action install) { lifecycle = new InterceptionEvent<StartArgs, StartResult>(install); }

        internal bool TryRegister(string owner, string id, Action<int> starting, Action<int, int> completed,
            bool initiallyEnabled, out PresentationRegistration registration, out string reason, int order = 0)
        {
            var gate = new PresentationRegistration(initiallyEnabled);
            Action<StartArgs> pre = starting == null ? null : args => starting(args.Mapper);
            Action<StartResult> post = completed == null ? null : args => completed(args.Mapper, args.Result);
            if (!lifecycle.TryRegister(owner, id, pre, post, out reason, order, isActive: gate.ReadEnabled))
            {
                registration = null;
                return false;
            }
            registration = gate;
            return true;
        }

        internal void AttachCamera(MapperCameraBroker policy)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            var previous = Interlocked.CompareExchange(ref camera, policy, null);
            if (previous != null && !ReferenceEquals(previous, policy))
                throw new InvalidOperationException("A mapper camera policy is already attached.");
        }

        internal int Invoke(int mapper, Func<int, int> original)
        {
            var activeCamera = Volatile.Read(ref camera);
            if (!lifecycle.CanNotify)
                return activeCamera == null ? original(mapper) : activeCamera.Invoke(mapper, original);

            var invocation = lifecycle.Begin(new StartArgs(mapper));
            int result = activeCamera == null ? original(mapper) : activeCamera.Invoke(mapper, original);
            if (invocation.HasPostObservers) invocation.Complete(new StartResult(mapper, result), ResultFactory);
            return result;
        }
    }
}
