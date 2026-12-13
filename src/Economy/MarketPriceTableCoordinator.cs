using System;
using System.Buffers.Binary;
using System.IO;
using APIShared.Modifiers;

namespace APIShared.Economy
{
    internal readonly struct MarketPriceResolution
    {
        internal readonly int Price;
        internal readonly bool Own;
        internal MarketPriceResolution(int price, bool own) { Price = price; Own = own; }
    }

    internal readonly struct MarketPriceSavedCell
    {
        internal readonly int Baseline, Foreign, Applied;
        internal readonly bool HasForeign, Owned;
        internal MarketPriceSavedCell(int baseline, int foreign, int applied, bool hasForeign, bool owned)
        { Baseline = baseline; Foreign = foreign; Applied = applied; HasForeign = hasForeign; Owned = owned; }
    }

    // Independent from the game bridge so ownership, resaving and failed setters use the
    // same production algorithm in deterministic tests. No periodic observation occurs.
    internal sealed class MarketPriceTableCoordinator
    {
        private const int RepairCellBytes = 21;

        private sealed class Cell
        {
            internal int Baseline, Foreign, Applied, AI;
            internal bool HasForeign, Owned, StatusReady;
            internal MarketPriceCompositionTrace TableTrace, AITrace;
        }
        private readonly int goods;
        private readonly Func<int, bool, int> read, defaults;
        private readonly Action<int, bool, int> write;
        private readonly Cell[] cells;
        internal bool HasContextualPrices { get; private set; }
        internal MarketPriceTableCoordinator(int goods, Func<int, bool, int> read,
            Action<int, bool, int> write, Func<int, bool, int> defaults)
        {
            this.goods = goods; this.read = read; this.write = write; this.defaults = defaults;
            cells = new Cell[goods * 2];
        }
        private static int Index(int good, bool buying) => good * 2 + (buying ? 0 : 1);
        internal void Begin(MarketPriceSavedCell[] saved)
        {
            HasContextualPrices = false;
            for (int good = 0; good < goods; good++) for (int side = 0; side < 2; side++)
            {
                bool buying = side == 0; int index = Index(good, buying);
                int current = read(good, buying), baseline = defaults(good, buying);
                var cell = new Cell { Baseline = baseline, Applied = current, AI = current };
                if (saved != null)
                {
                    var old = saved[index];
                    // A known saved output or the native default/reset is not a new foreign write.
                    if (current == old.Applied || current == baseline)
                    {
                        cell.Baseline = old.Baseline; cell.HasForeign = old.HasForeign; cell.Foreign = old.Foreign;
                        cell.Owned = old.Owned && current == old.Applied;
                    }
                    else { cell.HasForeign = true; cell.Foreign = current; }
                }
                else if (current != baseline) { cell.HasForeign = true; cell.Foreign = current; }
                cells[index] = cell;
            }
        }

        internal void Refresh(Func<int, bool, bool, int, int?, MarketPriceResolution> resolve, Action<string> error) =>
            Refresh((good, buying, ai, baseline, foreign, trace) => resolve(good, buying, ai, baseline, foreign), error);

        internal void Refresh(Func<int, bool, bool, int, int?, MarketPriceCompositionTrace, MarketPriceResolution> resolve,
            Action<string> error)
        {
            HasContextualPrices = false;
            for (int good = 0; good < goods; good++) for (int side = 0; side < 2; side++)
            {
                bool buying = side == 0; var cell = cells[Index(good, buying)];
                if (cell == null) continue;
                // A failed latest reconciliation cannot lend an older explanation to current prices.
                // This metadata does not change existing setter, ownership or recovery behavior.
                cell.StatusReady = false;
                if (cell.TableTrace == null) cell.TableTrace = new MarketPriceCompositionTrace();
                if (cell.AITrace == null) cell.AITrace = new MarketPriceCompositionTrace();
                try
                {
                    int current = Observe(good, buying, cell);
                    int? foreign = cell.HasForeign ? cell.Foreign : (int?)null;
                    MarketPriceResolution result = resolve(good, buying, false, cell.Baseline, foreign, cell.TableTrace);
                    MarketPriceResolution ai = resolve(good, buying, true, cell.Baseline, foreign, cell.AITrace);
                    cell.AI = ai.Price;
                    if (result.Price != current)
                    {
                        // Record before invoking a setter that could mutate and then throw.
                        cell.Applied = result.Price; cell.Owned = true;
                        write(good, buying, result.Price);
                    }
                    else if (!result.Own) cell.Owned = false;
                    cell.Applied = result.Price;
                    HasContextualPrices |= cell.AI != result.Price;
                    cell.StatusReady = cell.TableTrace.Complete && cell.AITrace.Complete;
                }
                catch (Exception ex) { error?.Invoke("Market-price cell " + good + "/" + side + " failed: " + ex.Message); }
            }
        }

        private int Observe(int good, bool buying, Cell cell)
        {
            int current = read(good, buying);
            if (current != cell.Applied)
            { cell.HasForeign = true; cell.Foreign = current; cell.Owned = false; cell.Applied = current; }
            return current;
        }
        // Called under the same engine monitor as Refresh/Save/End. Read directly rather than
        // Observe: a UI query must not classify foreign writes or mutate persistence/ownership.
        internal bool TryGetStatus(int good, bool buying, bool ai,
            out ValueModifierStatus status, out string reason)
        {
            status = null;
            if (good < 0 || good >= goods)
            { reason = "The native good is outside this price table."; return false; }
            var cell = cells[Index(good, buying)];
            if (cell == null || !cell.StatusReady)
            { reason = "No completed current cell reconciliation is available."; return false; }
            int current;
            try { current = read(good, buying); }
            catch (Exception ex)
            { reason = "The current market table could not be read: " + ex.Message; return false; }
            status = (ai ? cell.AITrace : cell.TableTrace).Snapshot(current, cell.TableTrace.Price);
            reason = string.Empty; return true;
        }

        internal int AppliedPrice(int good, bool buying) => cells[Index(good, buying)].Applied;
        internal int AIPrice(int good, bool buying) => cells[Index(good, buying)].AI;

        internal static int RepairSize(int goods) => checked(1 + 2 * goods * RepairCellBytes);

        internal byte[] CaptureRepair()
        {
            var bytes = new byte[RepairSize(goods)];
            bytes[0] = HasContextualPrices ? (byte)1 : (byte)0;
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = cells[i] ?? throw new InvalidOperationException("Market-price session is not initialized.");
                var row = bytes.AsSpan(1 + i * RepairCellBytes, RepairCellBytes);
                BinaryPrimitives.WriteInt32LittleEndian(row, cell.Baseline);
                BinaryPrimitives.WriteInt32LittleEndian(row.Slice(4), cell.HasForeign ? cell.Foreign : 0);
                BinaryPrimitives.WriteInt32LittleEndian(row.Slice(8), cell.Applied);
                BinaryPrimitives.WriteInt32LittleEndian(row.Slice(12), cell.AI);
                BinaryPrimitives.WriteInt32LittleEndian(row.Slice(16), read(i / 2, i % 2 == 0));
                row[20] = (byte)((cell.HasForeign ? 1 : 0) | (cell.Owned ? 2 : 0));
            }
            return bytes;
        }

        internal MarketPriceTableCoordinator PrepareRepair(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != RepairSize(goods) || bytes[0] > 1)
                throw new InvalidDataException("Invalid market-price repair header.");
            var candidate = new MarketPriceTableCoordinator(goods, read, write, defaults) { HasContextualPrices = bytes[0] == 1 };
            for (int i = 0; i < cells.Length; i++)
            {
                var row = bytes.Slice(1 + i * RepairCellBytes, RepairCellBytes);
                var cell = new Cell
                {
                    Baseline = BinaryPrimitives.ReadInt32LittleEndian(row),
                    Foreign = BinaryPrimitives.ReadInt32LittleEndian(row.Slice(4)),
                    Applied = BinaryPrimitives.ReadInt32LittleEndian(row.Slice(8)),
                    AI = BinaryPrimitives.ReadInt32LittleEndian(row.Slice(12)),
                    HasForeign = (row[20] & 1) != 0,
                    Owned = (row[20] & 2) != 0
                };
                int current = read(i / 2, i % 2 == 0);
                if (row[20] > 3 || (!cell.HasForeign && cell.Foreign != 0) ||
                    current != BinaryPrimitives.ReadInt32LittleEndian(row.Slice(16)))
                    throw new InvalidDataException("Market-price ownership differs from the native repair table.");
                var previous = cells[i];
                // Diagnostic traces describe local providers. Keep them only for the same unchanged cell.
                if (previous != null && previous.StatusReady && previous.Baseline == cell.Baseline &&
                    previous.HasForeign == cell.HasForeign && (!cell.HasForeign || previous.Foreign == cell.Foreign) &&
                    previous.Owned == cell.Owned && previous.Applied == cell.Applied && previous.AI == cell.AI)
                {
                    cell.StatusReady = true;
                    cell.TableTrace = previous.TableTrace.Copy();
                    cell.AITrace = previous.AITrace.Copy();
                }
                candidate.cells[i] = cell;
            }
            return candidate;
        }

        internal void End(Action<string> error)
        {
            for (int good = 0; good < goods; good++) for (int side = 0; side < 2; side++)
            {
                bool buying = side == 0; int index = Index(good, buying); var cell = cells[index];
                if (cell == null) continue;
                try { if (cell.Owned && read(good, buying) == cell.Applied) write(good, buying, cell.HasForeign ? cell.Foreign : cell.Baseline); }
                catch (Exception ex) { error?.Invoke("Market-price restoration failed: " + ex.Message); }
                finally { cells[index] = null; }
            }
            HasContextualPrices = false;
        }

        internal byte[] Save()
        {
            using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream))
            {
                writer.Write(1); writer.Write(cells.Length);
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i] ?? throw new InvalidOperationException("Market-price session is not initialized.");
                    Observe(i / 2, i % 2 == 0, cell);
                    writer.Write(cell.Baseline); writer.Write(cell.Foreign); writer.Write(cell.Applied);
                    writer.Write(cell.HasForeign); writer.Write(cell.Owned);
                }
                return stream.ToArray();
            }
        }

        internal static MarketPriceSavedCell[] Decode(byte[] bytes, int goods)
        {
            int expected = checked(8 + goods * 2 * 14);
            if (bytes == null || bytes.Length != expected) throw new InvalidOperationException("Invalid market-price payload length.");
            using (var stream = new MemoryStream(bytes, false)) using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadInt32() != 1 || reader.ReadInt32() != goods * 2)
                    throw new InvalidOperationException("Unsupported market-price payload.");
                var result = new MarketPriceSavedCell[goods * 2];
                for (int i = 0; i < result.Length; i++)
                {
                    int baseline = reader.ReadInt32(), foreign = reader.ReadInt32(), applied = reader.ReadInt32();
                    byte hasForeign = reader.ReadByte(), owned = reader.ReadByte();
                    if (baseline < 0 || hasForeign > 1 || owned > 1) throw new InvalidOperationException("Invalid market-price cell.");
                    result[i] = new MarketPriceSavedCell(baseline, foreign, applied, hasForeign != 0, owned != 0);
                }
                return result;
            }
        }
    }
}
