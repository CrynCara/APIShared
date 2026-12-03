using System;
using System.Collections.Generic;
using System.Threading;

namespace APIShared.Events
{
    // Registration is rare and serialized. The native and managed hot paths read only the
    // demand byte and the immutable enabled snapshot, respectively.
    internal sealed class OrderedActivationSet<T> where T : class
    {
        private readonly object sync = new object();
        private readonly List<T> registered = new List<T>();
        private readonly Func<T, RegistrationKey> keyOf;
        private readonly Action ensureInstalled;
        private readonly Action<bool> setDemand;
        private T[] active = Array.Empty<T>();

        internal OrderedActivationSet(Func<T, RegistrationKey> keyOf, Action ensureInstalled, Action<bool> setDemand)
        {
            this.keyOf = keyOf;
            this.ensureInstalled = ensureInstalled;
            this.setDemand = setDemand;
        }

        internal T[] Active => Volatile.Read(ref active);

        internal bool TryAdd(T candidate, out string reason)
        {
            var key = keyOf(candidate);
            lock (sync)
            {
                foreach (T existing in registered)
                {
                    if (!keyOf(existing).Matches(key.Owner, key.Id)) continue;
                    reason = "This owner already registered that ID.";
                    return false;
                }
                try { ensureInstalled(); }
                catch (InvalidOperationException error)
                {
                    reason = error.Message;
                    return false;
                }
                registered.Add(candidate);
            }
            reason = string.Empty;
            return true;
        }

        internal void SetEnabled(T registration, bool enabled)
        {
            lock (sync)
            {
                if (!registered.Contains(registration)) return;
                int index = Array.IndexOf(active, registration);
                if (enabled == (index >= 0)) return;
                if (enabled)
                {
                    T[] next = OrderedRegistrations.WithAdded(active, registration, keyOf);
                    // Early entry can see the old empty snapshot. Publishing in the inverse order
                    // could miss a registration already visible to the managed dispatcher.
                    if (active.Length == 0) setDemand(true);
                    Volatile.Write(ref active, next);
                }
                else RemoveActive(index);
            }
        }

        internal void Remove(T registration)
        {
            lock (sync)
            {
                int index = Array.IndexOf(active, registration);
                if (index >= 0) RemoveActive(index);
                registered.Remove(registration);
            }
        }

        private void RemoveActive(int index)
        {
            var next = new T[active.Length - 1];
            Array.Copy(active, 0, next, 0, index);
            Array.Copy(active, index + 1, next, index, next.Length - index);
            Volatile.Write(ref active, next);
            if (next.Length == 0) setDemand(false);
        }
    }
}
