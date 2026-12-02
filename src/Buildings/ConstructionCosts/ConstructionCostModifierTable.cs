using System;
using System.Collections.Generic;
using SHCDESE.Interop;

namespace APIShared.Buildings
{
    // All accesses are serialized by the owning service. A receipt belongs to one table lifetime.
    internal sealed class ConstructionCostModifierTable
    {
        internal readonly struct Cell : IEquatable<Cell>
        {
            internal readonly ConstructionCostTarget Target;
            internal readonly eGoods Good;
            internal Cell(ConstructionCostTarget target, eGoods good) { Target = target; Good = good; }
            public bool Equals(Cell other) => Target.Equals(other.Target) && Good == other.Good;
            public override bool Equals(object other) => other is Cell cell && Equals(cell);
            public override int GetHashCode() => unchecked(Target.GetHashCode() * 397 ^ (int)Good);
            public override string ToString() => Target.Key + "/" + Good;
        }

        private readonly Dictionary<Cell, (Receipt? Native, Receipt? Visual)> owned =
            new Dictionary<Cell, (Receipt? Native, Receipt? Visual)>();
        private readonly Func<Cell, (int Native, int Visual)> read;
        private readonly Action<Cell, int?, int?> write;
        private static readonly Dictionary<Cell, int> Empty = new Dictionary<Cell, int>();

        private readonly struct Receipt
        {
            internal readonly int Before, Written;
            internal Receipt(int before, int written) { Before = before; Written = written; }
        }

        internal ConstructionCostModifierTable(Func<Cell, (int Native, int Visual)> read, Action<Cell, int?, int?> write)
        { this.read = read; this.write = write; }

        internal bool HasOwnedCells => owned.Count != 0;

        internal void Reconcile(IReadOnlyDictionary<Cell, int> desired, Action<Exception> report)
        {
            foreach (Cell cell in new List<Cell>(owned.Keys))
            {
                if (desired.ContainsKey(cell)) continue;
                try
                {
                    var receipt = owned[cell];
                    var current = read(cell);
                    int? native = Restore(current.Native, receipt.Native);
                    int? visual = Restore(current.Visual, receipt.Visual);
                    if (native.HasValue || visual.HasValue) write(cell, native, visual);
                    owned.Remove(cell);
                }
                catch (Exception error) { Report(report, cell, error); }
            }

            foreach (var pair in desired)
            {
                Cell cell = pair.Key;
                try
                {
                    var current = read(cell);
                    owned.TryGetValue(cell, out var receipt);
                    int? native = current.Native == pair.Value ? (int?)null : pair.Value;
                    int? visual = current.Visual == pair.Value ? (int?)null : pair.Value;
                    if (native.HasValue || visual.HasValue) write(cell, native, visual);
                    var next = (Native: Capture(current.Native, pair.Value, receipt.Native),
                        Visual: Capture(current.Visual, pair.Value, receipt.Visual));
                    if (next.Native.HasValue || next.Visual.HasValue) owned[cell] = next;
                    else owned.Remove(cell);
                }
                catch (Exception error) { Report(report, cell, error); }
            }
        }

        internal void End(Action<Exception> report)
        {
            try { Reconcile(Empty, report); }
            finally { Forget(); }
        }

        internal void Forget() => owned.Clear();

        // A direct writer can change one destination without changing the other.
        // Preserve ownership and the restoration value independently for each.
        private static Receipt? Capture(int current, int desired, Receipt? previous)
        {
            if (previous.HasValue && current == previous.Value.Written)
                return new Receipt(previous.Value.Before, desired);
            return current == desired ? (Receipt?)null : new Receipt(current, desired);
        }

        private static int? Restore(int current, Receipt? receipt) =>
            receipt.HasValue && current == receipt.Value.Written ? (int?)receipt.Value.Before : null;

        private static void Report(Action<Exception> report, Cell cell, Exception error) =>
            report(new InvalidOperationException("Construction cost for " + cell + " could not be reconciled: " + error.Message, error));
    }
}
