using System;
using System.Collections.Generic;
using APIShared.Goods;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Economy
{
    // Storage access for a NativeStorage Granary good registered as ration food. Runs inside the
    // ration tick callback (simulation thread, engine monitor held, native-tick mutation authority)
    // and, read-only, at the raw native restore boundary.
    internal sealed unsafe class FoodRationsStoredGood
    {
        private struct Lot { public int BuildingId, Quantity; public NativeStorageSnapshot Storage; }
        private static readonly Comparison<Lot> SmallestFirst = (x, y) =>
            x.Quantity != y.Quantity ? x.Quantity.CompareTo(y.Quantity) : x.BuildingId.CompareTo(y.BuildingId);

        private readonly NativeStoredGood good;
        private readonly List<Lot> lots = new List<Lot>();

        private FoodRationsStoredGood(NativeStoredGood good) { this.good = good; }

        internal static bool TryRegister(NativeStoredGood good, Func<bool> isEnabled, out RegisteredFood food, out string reason)
        {
            food = null;
            if (good == null || good.Pool != NativeStoragePool.Granary)
            { reason = "A good registered in the Granary pool is required."; return false; }
            var adapter = new FoodRationsStoredGood(good);
            var source = new FoodRationSource(adapter.ReadStock, adapter.Withdraw)
            { IsEnabled = isEnabled, ReadRestoredStock = adapter.ReadRestoredStock };
            return FoodRationsRuntime.TryRegister(good.OwnerGuid, good.GoodId, source, out food, out reason);
        }

        private bool ReadStock(int playerId, out int quantity)
        {
            if (good.TryGetStock(playerId, out GoodsBalance balance, out _)) { quantity = balance.Quantity; return true; }
            quantity = 0;
            return false;
        }

        // Raw restore boundary: the storage of the loaded save is prepared but not bound to its world yet.
        private bool ReadRestoredStock(int playerId, out int quantity) =>
            NativeStorageRuntime.Instance.TryPeekRestoredStock(good.Key, playerId, out quantity);

        // Smallest quantity first, then lowest building ID, as the native removal 0xB7D80 empties Granaries.
        private int Withdraw(int playerId, int amount)
        {
            lots.Clear();
            Span<GameBuilding> buildings = GameBuildingManagerAPI.Instance.GetBuildingsAsSpan();
            fixed (GameBuilding* first = buildings)
            {
                for (int index = 0; index < buildings.Length; index++)
                {
                    GameBuilding* building = first + index;
                    if (building->r_GlobalId == 0 || building->r_AliveState != AliveState.IsAlive ||
                        building->r_BuildingType != eStructs.STRUCT_GRANARY || building->r_PlayerIdOwner != playerId)
                        continue;
                    if (!NativeStorageRuntime.Instance.TryObserve(index + 1, out NativeStorageSnapshot storage, out _) ||
                        storage.Pool != NativeStoragePool.Granary || storage.PlayerId != playerId ||
                        !good.TryGetQuantity(storage, out int quantity, out _) || quantity <= 0)
                        continue;
                    lots.Add(new Lot { BuildingId = index + 1, Quantity = quantity, Storage = storage });
                }
            }
            lots.Sort(SmallestFirst);
            int remaining = amount;
            foreach (Lot lot in lots)
            {
                int take = Math.Min(remaining, lot.Quantity);
                // The owner's sequence is read immediately before each exchange; storage-loss
                // reconciliation consumes sequences of the same stream.
                if (!good.TryGetLastSequence(out long last, out _) || last == long.MaxValue) break;
                if (good.TryExchange(lot.Storage, last + 1, -take, 0, out GoodsTransactionStatus status, out _) &&
                    status == GoodsTransactionStatus.Applied)
                {
                    remaining -= take;
                    if (remaining == 0) break;
                }
            }
            lots.Clear();
            return amount - remaining;
        }
    }
}
