using APIShared.Goods;

namespace APIShared.Economy
{
    /// <summary>Registration options of a whole-sector stockpile good.</summary>
    /// <remarks>Both values are fixed for the process. They are part of the simulation-relevant
    /// storage record.</remarks>
    public sealed class NativeStockpileGoodOptions
    {
        /// <summary>Units one claimed 2x2 goods-yard sector holds, 1 to 1000 (for comparison:
        /// native planks, stone and iron 48, wheat and flour 32, hops, pitch and ale 16).</summary>
        public int StackSize { get; set; }
        /// <summary>What a claimed sector shows. Default <see cref="NativeStockpileLook.EmptyPad"/>.</summary>
        public NativeStockpileLook Look { get; set; } = NativeStockpileLook.EmptyPad;
    }

    /// <summary>Fixed native art of a claimed goods-yard sector. The game draws it itself from
    /// the sector record (also after loading, view rotation and without APIShared); it does
    /// not change with the stored quantity.</summary>
    public readonly struct NativeStockpileLook
    {
        internal readonly int Code;
        private NativeStockpileLook(int code) { Code = code; }
        /// <summary>The sector looks like an empty goods-yard sector. This is the default.</summary>
        public static NativeStockpileLook EmptyPad => new NativeStockpileLook(StockpileMarker.PadVisualCode);
        /// <summary>A vanilla pile as placeholder: the full pile of a native good with its own
        /// goods-yard art (planks 2, hops 3, stone 4, iron 6, pitch 7, wheat 9, ale 14, flour 16).
        /// Another good returns <see cref="EmptyPad"/>; check <see cref="IsEmptyPad"/> to detect it.</summary>
        /// <param name="nativeGood">Native eGoods index.</param>
        public static NativeStockpileLook VanillaPile(int nativeGood) =>
            VanillaPile(nativeGood, StockpileMarker.PileLevels(nativeGood));
        /// <summary>A vanilla pile of a native good at fill level 1 to that good's native stack
        /// size. Unsupported goods or levels return <see cref="EmptyPad"/>.</summary>
        public static NativeStockpileLook VanillaPile(int nativeGood, int level) =>
            StockpileMarker.TryVanillaPileCode(nativeGood, level, out int code) ? new NativeStockpileLook(code) : EmptyPad;
        /// <summary>A vanilla pile of a native good that follows the claimed quantity: the level is
        /// quantity / stack size of the stockpile good, rounded up, mapped onto that good's native
        /// levels (planks 2, hops 3, stone 4, iron 6, pitch 7, wheat 9, ale 14, flour 16). The marker
        /// is rewritten whenever the level changes. Another good returns <see cref="EmptyPad"/>.</summary>
        /// <param name="nativeGood">Native eGoods index.</param>
        public static NativeStockpileLook VanillaFill(int nativeGood) =>
            StockpileMarker.PileLevels(nativeGood) > 0 ? new NativeStockpileLook(StockpileMarker.FillLookBase + nativeGood) : EmptyPad;
        /// <summary>Whether the look follows the claimed quantity (<see cref="VanillaFill"/>).</summary>
        public bool FollowsFill => StockpileMarker.IsFillLook(Code);
        /// <summary>Whether this look shows the empty pad (also true for <c>default</c>).</summary>
        public bool IsEmptyPad => Code == 0 || Code == StockpileMarker.PadVisualCode;
        internal int VisualCode => Code == 0 ? StockpileMarker.PadVisualCode : Code;
    }

    /// <summary>Classification of one goods-yard (stockpile) sector at observation time.</summary>
    public enum NativeStockpileSectorState
    {
        /// <summary>Not a live, owned goods-yard sector.</summary>
        Unavailable = 0,
        /// <summary>Empty and unclaimed; native goods and every stockpile good may fill it.</summary>
        NativeEmpty = 1,
        /// <summary>Holds a native good (<see cref="NativeStockpileSector.NativeGood"/>).</summary>
        NativeGoods = 2,
        /// <summary>Claimed by one registered or dormant stockpile good of one owner.</summary>
        Claimed = 3,
        /// <summary>Carries data APIShared did not publish (an orphan marker or another mod's data).</summary>
        Foreign = 4,
    }

    /// <summary>Immutable momentary observation of one exact goods-yard sector. It can be
    /// retained but authorizes nothing: every exchange revalidates slot, GlobalId and owner.</summary>
    public readonly struct NativeStockpileSector
    {
        internal readonly object World;
        internal readonly StockpileProbe Probe;
        internal readonly CustomGoodId ClaimGood;
        internal NativeStockpileSector(object world, StockpileProbe probe, NativeStockpileSectorState state,
            CustomGoodId claimGood, int claimedQuantity, int claimCapacity)
        {
            World = world; Probe = probe; State = state; ClaimGood = claimGood;
            ClaimedQuantity = claimedQuantity; ClaimCapacity = claimCapacity;
        }
        /// <summary>One-based native building slot of this sector.</summary>
        public int BuildingId => Probe.Slot;
        /// <summary>Unsigned native instance identity; the slot alone is insufficient.</summary>
        public uint GlobalId => Probe.GlobalId;
        /// <summary>Current owner 1 to 8.</summary>
        public int PlayerId => Probe.PlayerId;
        /// <summary>Native group shared by the four sectors of one placed stockpile.</summary>
        public int GroupId => Probe.GroupId;
        /// <summary>Native origin tile of the sector.</summary>
        public int TileX => Probe.TileX;
        /// <summary>Native origin tile of the sector.</summary>
        public int TileY => Probe.TileY;
        /// <summary>Classification at observation time.</summary>
        public NativeStockpileSectorState State { get; }
        /// <summary>Native eGoods index when <see cref="State"/> is NativeGoods, otherwise 0.</summary>
        public int NativeGood => Probe.NativeGood;
        /// <summary>Native quantity when <see cref="State"/> is NativeGoods, otherwise 0.</summary>
        public int NativeQuantity => (int)System.Math.Min(int.MaxValue, Probe.NativeQuantity);
        /// <summary>Quantity of the claiming good, 0 when unclaimed.</summary>
        public int ClaimedQuantity { get; }
        /// <summary>Stack size of the claiming good, 0 when unclaimed or dormant.</summary>
        public int ClaimCapacity { get; }
        /// <summary>Whether exactly this registered good (owner and ID) claims the sector.</summary>
        public bool IsClaimedBy(NativeStockpileGood good) =>
            good != null && State == NativeStockpileSectorState.Claimed && ClaimGood.Equals(good.Key);
    }

    /// <summary>Process-lived owner-local good that occupies whole goods-yard sectors. A sector
    /// holds one stockpile good of one owner and never native goods at the same time. The
    /// quantities live in the shared private ledger and storage record; the native sector keeps
    /// all counters at zero and carries a marker that every native intake path treats as full.</summary>
    /// <remarks>Single player and the map editor only: in a multiplayer world every method except
    /// <see cref="TryGetLastSequence"/> refuses with a reason, and no sector marker is written.
    /// All methods require the caller to hold the real engine monitor and a confirmed known
    /// world. Mutations additionally need new positive owner sequences (the owner sequence stream
    /// is shared with pooled goods). Retained identical retries return AlreadyApplied; changed
    /// intents Conflict. Cargo, typed import, retirement, protected saves, ally transfers, AI and
    /// HUD are not supported for stockpile goods. Goods in a demolished, destroyed or captured
    /// stockpile are lost as with native goods.</remarks>
    public sealed class NativeStockpileGood
    {
        internal readonly CustomGoodId Key;
        internal NativeStockpileGood(CustomGoodId key, int stackSize, int visualCode)
        { Key = key; StackSize = stackSize; VisualCode = visualCode; }
        internal int VisualCode { get; }
        /// <summary>Exact registering plugin GUID.</summary>
        public string OwnerGuid => Key.OwnerGuid;
        /// <summary>Stable owner-local good ID.</summary>
        public string GoodId => Key.LocalId;
        /// <summary>Units per claimed sector.</summary>
        public int StackSize { get; }
        /// <summary>Authoritative player balance (sum over the player's claimed sectors).</summary>
        public bool TryGetStock(int playerId, out GoodsBalance balance, out string reason) =>
            NativeStorageRuntime.Instance.TryGetStockpileStock(this, playerId, out balance, out reason);
        /// <summary>This good's committed quantity in the exact observed sector; true with zero for
        /// a sector it does not claim. False for another world, a destroyed, reused or captured sector.</summary>
        public bool TryGetQuantity(NativeStockpileSector sector, out int quantity, out string reason) =>
            NativeStorageRuntime.Instance.TryGetStockpileQuantity(this, sector, out quantity, out reason);
        /// <summary>This owner's last accepted sequence (shared with pooled goods).</summary>
        public bool TryGetLastSequence(out long sequence, out string reason) =>
            NativeStorageRuntime.Instance.TryGetSequence(OwnerGuid, out sequence, out reason);
        /// <summary>Atomically changes this good in one exact sector and the sector owner's native
        /// gold. Positive quantity deposits (claiming an unclaimed empty sector first), negative
        /// withdraws; reaching zero releases the sector. The whole lot or nothing.</summary>
        /// <remarks>Statuses: Applied, AlreadyApplied, CapacityExceeded (stack size, native goods),
        /// InsufficientStock, InvalidRequest (foreign marker, another good, stale observation),
        /// UnknownGood, Conflict, ExpiredOperation. The commit performs only raw stores (gold and
        /// the sector marker) and the prebuilt publication; the native tile refresh runs after it.</remarks>
        public bool TryExchange(NativeStockpileSector sector, long operationSequence, int quantityDelta, int goldDelta,
            out GoodsTransactionStatus status, out string reason) =>
            NativeStorageRuntime.Instance.TryExchangeStockpile(this, sector, operationSequence, quantityDelta, goldDelta, out status, out reason);
        /// <summary>Player-level exchange with native-like distribution: deposits fill this good's
        /// partial sectors, then unclaimed empty sectors, each in ascending slot; withdrawals drain
        /// the smallest piles first. All or none, at most 64 sectors (LimitReached). The receipt
        /// identifies the request (player, quantity, gold), not the resolved sectors.</summary>
        public bool TryExchangePlayer(int playerId, long operationSequence, int quantityDelta, int goldDelta,
            out GoodsTransactionStatus status, out string reason) =>
            NativeStorageRuntime.Instance.TryExchangeStockpilePlayer(this, playerId, operationSequence, quantityDelta, goldDelta, out status, out reason);
        /// <summary>Read-only finder: a sector of this good with room for the whole amount, else an
        /// unclaimed empty sector. With a reference tile nearer sectors win (Chebyshev distance of the
        /// sector origin), ties and no reference use ascending slot. No reachability, no reservation.</summary>
        public bool TryFindDepositSector(int playerId, int amount, int? fromTileX, int? fromTileY,
            out NativeStockpileSector sector, out string reason) =>
            NativeStorageRuntime.Instance.TryFindStockpileSector(this, true, playerId, amount, fromTileX, fromTileY, out sector, out reason);
        /// <summary>Read-only finder: a sector of this good holding at least the amount; same order.</summary>
        public bool TryFindWithdrawSector(int playerId, int amount, int? fromTileX, int? fromTileY,
            out NativeStockpileSector sector, out string reason) =>
            NativeStorageRuntime.Instance.TryFindStockpileSector(this, false, playerId, amount, fromTileX, fromTileY, out sector, out reason);
        /// <summary>Room for this good: free units in its partial sectors plus stack size times the
        /// unclaimed empty sectors; -1 when the player owns no live goods-yard sector (as native C5AD0).</summary>
        public bool TryGetFreeSpace(int playerId, out int space, out string reason) =>
            NativeStorageRuntime.Instance.TryGetStockpileFreeSpace(this, playerId, out space, out reason);
    }

    public sealed partial class NativeStorageClient
    {
        /// <summary>Registers an owner-local stockpile good (printable ASCII ID, 1 to 64 characters)
        /// during initialized Unity startup before loading a world. The first registration installs
        /// the separate stockpile hook cohort (Economy.NativeStorage.Stockpile, native 0xBD490) and
        /// requires the shared pooled-storage cohort with its AddGood adapter. Refused after
        /// protected-save enrollment, for a duplicate ID (pooled or stockpile) and for invalid options.</summary>
        /// <remarks>Stockpile goods always consume whole sectors; there is no capacity opt-out. A
        /// good that should not use stockpile space belongs in the plain goods ledger instead.
        /// Registration also succeeds for a later multiplayer session, but every sector path then
        /// refuses (single player and editor only). The stockpile data is an optional section of
        /// the one storage record schema; it adds no record version.</remarks>
        public bool TryRegisterStockpileGood(string goodId, NativeStockpileGoodOptions options,
            out NativeStockpileGood good, out string reason) =>
            NativeStorageRuntime.Instance.TryRegisterStockpile(owner, goodId, options, out good, out reason);
        /// <summary>Observes one exact live goods-yard sector while the caller holds the real engine
        /// monitor in a confirmed known single-player or editor world. Claims nothing and grants no
        /// mutation authority. Refused in a multiplayer world.</summary>
        public bool TryObserveStockpileSector(int buildingId, out NativeStockpileSector sector, out string reason) =>
            NativeStorageRuntime.Instance.TryObserveStockpileSector(buildingId, out sector, out reason);
    }
}
