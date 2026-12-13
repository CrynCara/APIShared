using System;
using System.Collections.Generic;
using System.Threading;

namespace APIShared.Buildings.Variants
{
    // Delivers changes to the observers in the order in which they happened. A change which an observer causes while it
    // handles another one waits until every observer has received the first; then it goes to all of them in turn.
    internal sealed class BuildingVariantNotifier
    {
        internal sealed class Observer
        {
            internal Observer(string owner, string id, Action<BuildingVariantChange> callback) { Owner = owner; Id = id; Callback = callback; }
            internal readonly string Owner, Id;
            internal readonly Action<BuildingVariantChange> Callback;
        }

        private readonly object sync = new object();
        private readonly Action<string, Exception> report;
        private readonly ThreadLocal<Queue<BuildingVariantChange>> waiting = new ThreadLocal<Queue<BuildingVariantChange>>(() => new Queue<BuildingVariantChange>());
        private Observer[] observers = Array.Empty<Observer>();

        internal BuildingVariantNotifier(Action<string, Exception> report) { this.report = report; }

        // False for a duplicate owner and ID. Observers are called in ordinal owner and ID order.
        internal bool TryAdd(Observer observer)
        {
            lock (sync)
            {
                foreach (Observer existing in observers)
                    if (existing.Owner == observer.Owner && existing.Id == observer.Id) return false;
                var next = new Observer[observers.Length + 1];
                Array.Copy(observers, next, observers.Length);
                next[observers.Length] = observer;
                Array.Sort(next, (a, b) => new BuildingVariantKey(a.Owner, a.Id).CompareTo(new BuildingVariantKey(b.Owner, b.Id)));
                Volatile.Write(ref observers, next);
            }
            return true;
        }

        // Call without any lock held. Changes run on the calling thread; a nested call only queues its change.
        internal void Notify(BuildingVariantChange change)
        {
            Queue<BuildingVariantChange> queue = waiting.Value;
            queue.Enqueue(change);
            if (queue.Count > 1) return;   // an outer call on this thread is delivering
            try
            {
                while (queue.Count != 0)
                {
                    BuildingVariantChange next = queue.Peek();
                    foreach (Observer observer in Volatile.Read(ref observers))
                    {
                        try { observer.Callback(next); }
                        catch (Exception error) { report("observer " + observer.Owner + "/" + observer.Id + " failed", error); }
                    }
                    queue.Dequeue();
                }
            }
            finally { queue.Clear(); }
        }
    }

    // A mark of the registry: ledger work under the gate, the consumer's predicates without it.
    internal static class BuildingVariantMarking
    {
        // ended receives up to two marks which this attempt ended: a stale one found before the predicates and one found
        // when the result was committed.
        internal static BuildingVariantMarkResult Mark(object gate, Func<BuildingVariantLedger> ledger, Action published, BuildingVariant variant,
            int id, uint globalId, BuildingVariantOrigin origin, List<BuildingVariantMark> ended)
        {
            BuildingVariantMarkResult result;
            BuildingVariantCandidate candidate;
            BuildingVariantMark? first, second = null;
            bool admit;
            lock (gate)
            {
                admit = ledger().BeginMark(variant, id, globalId, origin, out result, out candidate, out first);
                if (first.HasValue) published();
            }
            if (first.HasValue) ended.Add(first.Value);
            if (!admit) return result;
            result = BuildingVariantLedger.Admit(variant, candidate);
            if (result.Status != BuildingVariantMarkStatus.Marked) return result;
            lock (gate)
            {
                result = ledger().CompleteMark(variant, candidate, out second);
                if (second.HasValue || result.Status == BuildingVariantMarkStatus.Marked) published();
            }
            if (second.HasValue) ended.Add(second.Value);
            return result;
        }
    }
}
