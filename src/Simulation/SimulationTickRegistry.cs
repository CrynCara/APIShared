using APIShared.Events;
using System;
using System.Threading;

namespace APIShared.Simulation
{
    internal delegate bool ReadSimulationTick(out long sessionId, out int mapTick);

    // External boundaries are injected; the same registry is exercised by offline two-peer fixtures.
    internal sealed class SimulationTickRegistry
    {
        private readonly object sync = new object();
        private readonly ReadSimulationTick read;
        private readonly Action<Action<int>> activate;
        private readonly Action<string, Exception> error;
        private readonly Action<long, int> afterPublication;
        private readonly OwnedCallbacks<Action<int>> registrations = new OwnedCallbacks<Action<int>>();
        private bool activated, hasTick;
        private long lastSession, failures;
        private int lastTick, publishing;

        internal SimulationTickRegistry(ReadSimulationTick read, Action<Action<int>> activate,
            Action<string, Exception> error = null, Action<long, int> afterPublication = null)
        {
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.activate = activate ?? throw new ArgumentNullException(nameof(activate));
            this.error = error;
            this.afterPublication = afterPublication;
        }

        internal long CallbackFailures => Interlocked.Read(ref failures);

        internal bool TryRegister(string owner, string id, Action<int> callback, int order, out string reason)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(id) || callback == null)
            { reason = "Owner GUID, registration ID and a callback are required."; return false; }
            lock (sync)
            {
                if (!EnsureActive(out reason)) return false;
                return registrations.TryAdd(owner, id, callback, out reason, order);
            }
        }

        internal bool TryActivateAfterPublication(out string reason)
        {
            lock (sync) return EnsureActive(out reason);
        }

        private bool EnsureActive(out string reason)
        {
            reason = string.Empty;
            if (activated) return true;
            try { activate(OnSourceTick); activated = true; return true; }
            catch (Exception ex) { reason = "Simulation tick source unavailable: " + ex.Message; return false; }
        }

        internal bool TryGetCurrentTick(out int mapTick)
        {
            mapTick = 0;
            try { if (read(out _, out int value)) { mapTick = value; return true; } }
            catch (Exception ex) { Report("read", ex); }
            return false;
        }

        // The incoming SE tick is deliberately ignored: it counts local engine runs, not map steps.
        internal void OnSourceTick(int ignoredLocalTick)
        {
            var snapshot = registrations.Snapshot;
            if ((snapshot.Length == 0 && afterPublication == null) ||
                Interlocked.CompareExchange(ref publishing, 1, 0) != 0) return;
            try
            {
                if (!read(out long session, out int tick)) return;
                if (hasTick && session == lastSession && unchecked(tick - lastTick) <= 0) return;
                lastSession = session;
                lastTick = tick;
                hasTick = true;
                foreach (var registration in snapshot)
                    try { using (SimulationMutationScope.EnterTick()) registration.Callback(tick); }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failures);
                        Report(registration.Owner + "/" + registration.Id, ex);
                    }
                afterPublication?.Invoke(session, tick);
            }
            catch (Exception ex) { Report("source", ex); }
            finally { Volatile.Write(ref publishing, 0); }
        }

        private void Report(string operation, Exception ex)
        {
            try { error?.Invoke(operation, ex); }
            catch { /* Diagnostics never interrupt another callback or the native simulation. */ }
        }
    }
}
