using System;
using APIShared.Internal;
using SHCDESE.EventAPI.Tribes;

namespace APIShared.Units
{
    /// <summary>Shared lifetime of the Script Extender's group move and targeted command publishers.</summary>
    public static class TribeCommandEvents
    {
        /// <summary>Whether the publisher hooks are currently applied.</summary>
        public static bool IsAvailable => TribeCommandRuntime.IsApplied;

        /// <summary>Whether the current thread is inside one of the shared publisher scopes.</summary>
        public static bool IsDispatching => TribeCommandRuntime.IsDispatching;

        /// <summary>Whether a move for this group is in flight on the caller's thread, including nested dispatches.</summary>
        public static bool IsMovingTribe(int tribeId) => TribeCommandRuntime.IsMovingTribe(tribeId);

        /// <summary>Reads the value captured immediately after the native Original returned in the current scope.
        /// False means there is no verified native return, including veto, exception or unavailable native observation.
        /// Read synchronously during Returned or End. Legacy Post changes do not replace this value.</summary>
        public static bool TryGetNativeResult(out long result) => TribeCommandRuntime.TryGetNativeResult(out result);

        /// <summary>Registers a process-lifetime participant on the Unity thread during plugin startup.
        /// The owner and owner-local registration ID must be nonblank and unique as a pair.</summary>
        /// <remarks>
        /// Callbacks are synchronous on the publisher thread. Begin receives the original group ID and whether
        /// this is a move, before mutable Extender Pre events. Its result is private to the registration.
        /// AcceptedTarget runs after all ordinary Pre subscribers and may still veto with SkipOriginalFunction.
        /// Returned runs with the publisher's final result, including a veto's result. It may replace that result.
        /// End runs even when the publisher throws or omits Post. A failed Begin skips that participant's
        /// remaining callbacks for this invocation. Callback errors are isolated. Begin and AcceptedTarget use
        /// ascending order, owner and ID. Returned and End unwind scopes in reverse order. No replay.
        /// </remarks>
        public static bool TryRegister(string ownerGuid, string registrationId, Func<int, bool, object> begin,
            Func<object, long, long> returned, Action<object> end, Action<TribeIssueOrderWithTargetEventArgs> acceptedTarget,
            out string reason, int order = 0)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
            {
                reason = "Group command participants must register on the initialized Unity thread.";
                return false;
            }
            return TribeCommandRuntime.TryRegister(ownerGuid, registrationId, begin, returned, end, acceptedTarget,
                out reason, order);
        }
    }
}
