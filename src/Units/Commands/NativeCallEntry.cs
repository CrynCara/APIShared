using System;
using System.Threading;
using APIShared.Events;
using APIShared.Internal;

namespace APIShared
{
    /// <summary>A startup registration on one shared native call. Enable it when its consumer is ready.</summary>
    public sealed class NativeCallRegistration<TRequest, TResult>
    {
        internal readonly RegistrationKey Key;
        internal readonly NativeCallEntry<TRequest, TResult> Entry;
        internal readonly Func<TRequest, NativeCallRegistration<TRequest, TResult>, TResult> Handler;
        internal bool Enabled;

        internal NativeCallRegistration(RegistrationKey key, NativeCallEntry<TRequest, TResult> entry,
            Func<TRequest, NativeCallRegistration<TRequest, TResult>, TResult> handler)
        { Key = key; Entry = entry; Handler = handler; }

        /// <summary>Changes logical activation on the Unity thread. The published machine code stays installed.</summary>
        public void SetEnabled(bool enabled) => Entry.SetEnabled(this, enabled);

        /// <summary>Continues the active invocation synchronously on its current thread. Calls the next
        /// participant at most once and returns the cached result on repeated calls. Returning without calling
        /// Continue replaces the remainder of this invocation. Native arguments are borrowed for this call.</summary>
        public TResult Continue(TRequest request) => Entry.Continue(this, request);

        /// <summary>Whether this registration is handling the current invocation on this thread.</summary>
        public bool IsInvoking => Entry.IsInvoking(this);

        /// <summary>Checks that the published entry and jump slot still match their installed contract.</summary>
        public bool IsIntact => Entry.IsIntact();

        /// <summary>Runs the original for a separately issued operation without consuming the current
        /// continuation. The caller must supply valid live arguments and hold the engine's normal simulation
        /// lock during play. Use Continue from a callback. This call bypasses this entry's participants.</summary>
        public TResult ReplayOriginal(TRequest request) => Entry.ReplayOriginal(request);
    }

    /// <summary>A shared point at which mods can synchronously continue or replace a native operation.</summary>
    public sealed class NativeCallEntry<TRequest, TResult>
    {
        private struct Frame
        {
            internal NativeCallRegistration<TRequest, TResult> Registration;
            internal NativeCallRegistration<TRequest, TResult>[] Entries;
            internal int Next;
            internal bool Continued;
            internal TResult Result;
        }

        [ThreadStatic] private static Frame current;
        private readonly object gate = new object();
        private readonly Action install;
        private readonly Action<bool> demand;
        private readonly Func<TRequest, TResult> original;
        private readonly string name;
        internal readonly Func<bool> IsIntact;
        private NativeCallRegistration<TRequest, TResult>[] registrations =
            Array.Empty<NativeCallRegistration<TRequest, TResult>>();
        private NativeCallRegistration<TRequest, TResult>[] active =
            Array.Empty<NativeCallRegistration<TRequest, TResult>>();

        internal NativeCallEntry(string name, Action install, Action<bool> demand, Func<TRequest, TResult> original,
            Func<bool> isIntact)
        { this.name = name; this.install = install; this.demand = demand; this.original = original; IsIntact = isIntact; }

        /// <summary>Registers a disabled participant on Unity during native LibraryLoaded. Owner and ID are unique
        /// per entry. Enabled participants run on the native caller's thread in ascending order, owner and ID.
        /// Nested native calls have independent scopes. A failed callback continues once with the incoming request
        /// if it had not continued, or keeps the downstream result otherwise. There is no replay of prior calls.</summary>
        public bool TryRegister(string ownerGuid, string registrationId,
            Func<TRequest, NativeCallRegistration<TRequest, TResult>, TResult> handler,
            out NativeCallRegistration<TRequest, TResult> registration, out string reason, int order = 0)
        {
            registration = null;
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(registrationId) || handler == null)
            { reason = "An owner, registration ID and callback are required."; return false; }
            if (!UnityMainThreadDispatch.IsMainThread || !NativeStartupPatchWindow.IsOpen)
            { reason = "Register on Unity during the native LibraryLoaded startup window."; return false; }
            lock (gate)
            {
                if (OrderedRegistrations.Contains(registrations, item => item.Key, ownerGuid, registrationId))
                { reason = "This owner and registration ID are already registered."; return false; }
                try { install(); }
                catch (Exception error) { reason = error.Message; return false; }
                var entry = new NativeCallRegistration<TRequest, TResult>(
                    new RegistrationKey(ownerGuid, registrationId, order), this, handler);
                registrations = OrderedRegistrations.WithAdded(registrations, entry, item => item.Key);
                registration = entry;
                reason = null;
                return true;
            }
        }

        internal void SetEnabled(NativeCallRegistration<TRequest, TResult> registration, bool enabled)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Change native call registration activation on Unity.");
            lock (gate)
            {
                if (registration.Enabled == enabled) return;
                registration.Enabled = enabled;
                var next = Array.FindAll(registrations, item => item.Enabled);
                Volatile.Write(ref active, next);
                demand(next.Length != 0);
            }
        }

        internal TResult Dispatch(TRequest request)
        {
            try { return Invoke(Volatile.Read(ref active), 0, request); }
            catch (Exception error) { Report(null, error); return default; }
        }

        private TResult Invoke(NativeCallRegistration<TRequest, TResult>[] entries, int index, TRequest request)
        {
            if (index == entries.Length) return original(request);
            Frame parent = current;
            var registration = entries[index];
            current = new Frame { Registration = registration, Entries = entries, Next = index + 1 };
            try { return registration.Handler(request, registration); }
            catch (Exception error) { Report(registration, error); return Continue(registration, request); }
            finally { current = parent; }
        }

        internal bool IsDispatching => ReferenceEquals(current.Registration?.Entry, this);

        internal bool IsInvoking(NativeCallRegistration<TRequest, TResult> registration) =>
            ReferenceEquals(current.Registration, registration);

        internal TResult Continue(NativeCallRegistration<TRequest, TResult> registration, TRequest request)
        {
            if (!IsInvoking(registration)) throw new InvalidOperationException("There is no current invocation for this registration.");
            if (!current.Continued)
            {
                current.Continued = true;
                current.Result = Invoke(current.Entries, current.Next, request);
            }
            return current.Result;
        }

        internal TResult ReplayOriginal(TRequest request)
        {
            // Pathfinding's established probes can explicitly invoke another native request while
            // handling this one. Scope it separately so it cannot consume a continuation above it.
            Frame parent = current;
            current = default;
            try { return original(request); }
            finally { current = parent; }
        }

        private void Report(NativeCallRegistration<TRequest, TResult> registration, Exception error)
        {
            try { RuntimeHealth.Failure(null, name, false, "Native call " + name +
                (registration == null ? "" : " callback " + registration.Key.Owner + "/" + registration.Key.Id) +
                " failed: " + error.Message); }
            catch { }
        }
    }
}
