using System;
using System.Collections.Generic;
using APIShared.Internal;
using SHCDESE.Interop;
using Cell = APIShared.Buildings.ConstructionCostModifierTable.Cell;

namespace APIShared.Buildings
{
    /// <summary>An owner-bound, process-lifetime contribution to construction base costs.</summary>
    public sealed class ConstructionCostModifierHandle
    {
        internal readonly string OwnerGuid, RegistrationId;
        internal readonly int Order;
        internal Dictionary<Cell, int> Costs = new Dictionary<Cell, int>();
        internal bool Enabled;

        internal ConstructionCostModifierHandle(string ownerGuid, string registrationId, int order)
        { OwnerGuid = ownerGuid; RegistrationId = registrationId; Order = order; }

        /// <summary>Replaces this handle's complete fixed-cost selection. Null or empty clears it.
        /// Missing materials contribute nothing. Costs are copied; zero is a valid fixed cost.</summary>
        /// <remarks>Call on the Unity thread. Validation failure leaves the previous selection intact.
        /// A write failure reports a diagnostic; the accepted selection is retried on the next reconciliation.</remarks>
        public bool TrySetCosts(IReadOnlyDictionary<ConstructionCostTarget, IReadOnlyDictionary<eGoods, int>> costs,
            out string reason) => ConstructionCostModifiers.TrySetCosts(this, costs, out reason);

        /// <summary>Controls this contribution without discarding the selected costs. Call on the Unity thread.</summary>
        public bool TrySetEnabled(bool enabled, out string reason) => ConstructionCostModifiers.TrySetEnabled(this, enabled, out reason);
    }

    /// <summary>Central owner for cooperating fixed changes to the current construction base costs.</summary>
    /// <remarks>Configure on the Unity thread after native readiness at synchronized settings or mission boundaries.
    /// Every peer must supply the same policies. The service re-evaluates on mission start and releases owned cells
    /// at mission end. It writes both validated current cost tables and leaves defaults and payment history intact.</remarks>
    public static class ConstructionCostModifiers
    {
        private static readonly List<ConstructionCostModifierHandle> Registrations = new List<ConstructionCostModifierHandle>();
        private static readonly ConstructionCostModifierTable Table = new ConstructionCostModifierTable(Read, Write);
        private static object engine;
        private static long sessionId;
        private static long failureCount;

        /// <summary>Registers a unique owner and local ID. The handle starts disabled. The last applicable fixed
        /// value wins by ascending order, ordinal owner GUID and ordinal registration ID.</summary>
        public static bool TryRegister(string ownerGuid, string registrationId, out ConstructionCostModifierHandle handle,
            out string reason, int order = 0)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(registrationId))
            { reason = "A nonempty owner GUID and registration ID are required."; return false; }
            if (!CheckThread(out reason)) return false;
            if (!ConstructionCosts.IsAvailable) { reason = ConstructionCosts.UnavailableReason; return false; }
            if (engine == null)
            {
                object monitor = EngineMonitor.Current;
                if (monitor == null) { reason = "The validated engine monitor is unavailable."; return false; }
                if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic))
                { reason = diagnostic.Reason; return false; }
                engine = monitor; // A ready mission may replay synchronously during registration.
                if (!lifecycle.TryRegisterObserver("construction-cost-modifiers", OnStart, OnEnd, null, out diagnostic))
                { engine = null; reason = diagnostic.Reason; return false; }
            }
            if (Registrations.Exists(item => StringComparer.Ordinal.Equals(item.OwnerGuid, ownerGuid) &&
                StringComparer.Ordinal.Equals(item.RegistrationId, registrationId)))
            { reason = "This owner and registration ID are already registered."; return false; }

            handle = new ConstructionCostModifierHandle(ownerGuid, registrationId, order);
            Registrations.Add(handle);
            Registrations.Sort(Compare);
            return true;
        }

        internal static bool TrySetCosts(ConstructionCostModifierHandle handle,
            IReadOnlyDictionary<ConstructionCostTarget, IReadOnlyDictionary<eGoods, int>> costs, out string reason)
        {
            if (!CheckThread(out reason)) return false;
            if (!TryBuildSelection(costs, ConstructionCosts.CanSetCurrent, out var selection, out reason)) return false;
            handle.Costs = selection;
            return !handle.Enabled || Reconcile(selection.Count != 0, out reason);
        }

        internal static bool TryBuildSelection(IReadOnlyDictionary<ConstructionCostTarget, IReadOnlyDictionary<eGoods, int>> costs,
            Func<ConstructionCostTarget, bool> isWritable, out Dictionary<Cell, int> selection, out string reason)
        {
            selection = new Dictionary<Cell, int>();
            if (costs != null)
            {
                foreach (var target in costs)
                {
                    if (target.Value == null || !isWritable(target.Key))
                    { reason = "The target does not have a writable native and visual construction-cost row."; return false; }
                    foreach (var material in target.Value)
                    {
                        if (ConstructionCostValues.MaterialIndex(material.Key) < 0 || material.Value < 0)
                        { reason = "A native construction material and nonnegative amount are required."; return false; }
                        var cell = new Cell(target.Key, material.Key);
                        if (selection.TryGetValue(cell, out int existing) && existing != material.Value)
                        { reason = "Aliases of the same construction cost specify conflicting values."; return false; }
                        selection[cell] = material.Value;
                    }
                }
            }

            reason = string.Empty;
            return true;
        }

        internal static bool TrySetEnabled(ConstructionCostModifierHandle handle, bool enabled, out string reason)
        {
            if (!CheckThread(out reason)) return false;
            handle.Enabled = enabled;
            return Reconcile(enabled && handle.Costs.Count != 0, out reason);
        }

        private static bool CheckThread(out string reason)
        {
            reason = UnityMainThreadDispatch.IsMainThread ? string.Empty : "Construction-cost modifiers require the Unity thread.";
            return reason.Length == 0;
        }

        internal static int Compare(ConstructionCostModifierHandle left, ConstructionCostModifierHandle right)
        {
            int result = left.Order.CompareTo(right.Order);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.OwnerGuid, right.OwnerGuid);
            return result != 0 ? result : StringComparer.Ordinal.Compare(left.RegistrationId, right.RegistrationId);
        }

        internal static Dictionary<Cell, int> Compose(IEnumerable<ConstructionCostModifierHandle> ordered)
        {
            var desired = new Dictionary<Cell, int>();
            foreach (var handle in ordered)
                if (handle.Enabled)
                    foreach (var pair in handle.Costs) desired[pair.Key] = pair.Value;
            return desired;
        }

        private static bool Reconcile(bool requested, out string reason)
        {
            string failure = null;
            lock (engine)
            {
                var context = MissionLifecycleService.ActiveContext;
                // A consumer may update its selection from End before this service receives it.
                // Leave the previous world's table untouched until that retirement is processed.
                if ((sessionId == 0 || context?.SessionId == sessionId) &&
                    (requested || sessionId != 0 || Table.HasOwnedCells))
                {
                    if (sessionId == 0 && context != null) sessionId = context.SessionId;
                    Table.Reconcile(Compose(Registrations), error => { failure = failure ?? error.Message; Report(error); });
                }
            }
            reason = failure ?? string.Empty;
            return failure == null;
        }

        private static void OnStart(MissionLifecycleNotification note) => OnUnity(() =>
        {
            long id = note.Context.SessionId;
            lock (engine)
            {
                if (MissionLifecycleService.ActiveContext?.SessionId != id) return;
                if (sessionId != 0 && sessionId != id) Table.Forget();
                sessionId = id;
                Reconcile(false, out _);
            }
        });

        private static void OnEnd(MissionLifecycleNotification note) => OnUnity(() =>
        {
            lock (engine)
            {
                if (sessionId != note.Context.SessionId) return;
                sessionId = 0;
                RetireTable(Table, note, MissionLifecycleService.ActiveContext,
                    MissionLifecycleService.NativeClock, MissionLifecycleService.LastAttemptId,
                    MissionLifecycleService.IdleNativeLoadBoundary, Report);
            }
        });

        internal static void RetireTable(ConstructionCostModifierTable table, MissionLifecycleNotification note,
            MissionContext current, MissionLifecycleState.NativeClockState clock, long lastAttemptId,
            long? idleNativeLoadBoundary,
            Action<Exception> report)
        {
            // Reentrant observers or deferred delivery can reach this after a replacement loaded.
            // The issued attempt ID also distinguishes two different empty-world boundaries.
            var replacement = note.ReplacementContext;
            if (clock == null && idleNativeLoadBoundary.HasValue &&
                idleNativeLoadBoundary == note.IdleNativeLoadBoundary && ReferenceEquals(current, replacement) &&
                lastAttemptId == (replacement ?? note.Context).SessionId)
                table.End(report);
            else
                table.Forget();
        }

        private static void OnUnity(Action action)
        {
            if (!UnityMainThreadDispatch.TryRunInlineOrEnqueue(action))
                Report(new InvalidOperationException("Could not dispatch construction-cost lifecycle work to the Unity thread."));
        }

        private static (int Native, int Visual) Read(Cell cell)
        {
            if (!ConstructionCosts.TryReadCurrentCell(cell.Target, cell.Good, out var values, out string reason))
                throw new InvalidOperationException(reason);
            return values;
        }

        private static void Write(Cell cell, int? native, int? visual)
        {
            if (!ConstructionCosts.TryWriteCurrentCell(cell.Target, cell.Good, native, visual, out string reason))
                throw new InvalidOperationException(reason);
        }

        private static void Report(Exception error)
        {
            if (FailureThrottle.ShouldReport(ref failureCount))
                Events.InterceptionDiagnostics.Report("construction-cost modifiers", error);
        }
    }
}
