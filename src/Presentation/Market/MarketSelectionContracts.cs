using System;
using APIShared.Economy;
using CrusaderDE;

namespace APIShared.Presentation
{
    /// <summary>The state of a lease for a virtual good in the native Market trade panel.</summary>
    public enum MarketSelectionStatus
    {
        /// <summary>The lease cannot become current again.</summary>
        Closed,
        /// <summary>The native panel has not yet acknowledged the requested anchor.</summary>
        Pending,
        /// <summary>The lease still owns the live panel and native anchor.</summary>
        Active
    }

    /// <summary>Point-in-time UI identity. It does not grant permission to mutate native simulation state.</summary>
    public readonly struct MarketSelectionContext
    {
        internal MarketSelectionContext(int playerId, int buildingId, uint buildingGlobalId, int nativeAnchor)
        {
            PlayerId = playerId;
            BuildingId = buildingId;
            BuildingGlobalId = buildingGlobalId;
            NativeAnchor = nativeAnchor;
        }

        /// <summary>The local controlled player at acknowledgement and at the latest validation.</summary>
        public int PlayerId { get; }
        /// <summary>One-based game ID of the building supplying the native trade panel context.</summary>
        public int BuildingId { get; }
        /// <summary>Global ID of that living building. A reused game ID cannot retain the selection.</summary>
        public uint BuildingGlobalId { get; }
        /// <summary>The observed Vanilla good used to open the screen. Never use it as this selection's trade good.</summary>
        public int NativeAnchor { get; }
    }

    /// <summary>A virtual-good trade request. The consumer owns quantity policy and its transaction.</summary>
    public readonly struct MarketSelectionTrade
    {
        internal MarketSelectionTrade(MarketSelectionContext context, MarketPriceDirection direction, int quantity)
        {
            Context = context;
            Direction = direction;
            Quantity = quantity;
        }

        /// <summary>The exact UI identity revalidated immediately before delivery.</summary>
        public MarketSelectionContext Context { get; }
        /// <summary>Buy or Sell.</summary>
        public MarketPriceDirection Direction { get; }
        /// <summary>Positive amount requested by this consumer's control.</summary>
        public int Quantity { get; }
    }

    /// <summary>A process-lifetime registration for one mod-owned selection in the native Market trade panel.</summary>
    public sealed class MarketSelectionRegistration
    {
        internal readonly MarketSelectionBroker Broker;
        internal readonly Func<MarketSelectionTrade, bool> Submit;
        internal readonly string Description;
        internal long Failures;

        internal MarketSelectionRegistration(MarketSelectionBroker broker, string owner, string id,
            Func<MarketSelectionTrade, bool> submit)
        {
            Broker = broker;
            Submit = submit;
            Description = owner + "/" + id + " market selection trade";
        }

        /// <summary>Starts a new exclusive selection on the initialized Unity thread, using the current view model.
        /// Call immediately after requesting the Vanilla anchor synchronously, or to select a virtual good over the
        /// already-open anchor. Requires a coherent game world and a visible building HUD with a living local building.
        /// The local player must control and view that building's owner. Use a positive native anchor ID.
        /// Success replaces the previous lease and may be pending on the same building slot and GlobalId.
        /// On false, the output is null and the previous lease is unaffected by this call.</summary>
        /// <remarks>The anchor is a screen context. Do not use it in a trade command for the virtual good.
        /// Call outside Presentation notification callbacks. A replacement action runs after Pre and may open a
        /// selection there after completing its native navigation.</remarks>
        public bool TryBegin(MainViewModel viewModel, int nativeAnchor, out MarketSelectionLease lease) =>
            Broker.TryBegin(this, viewModel, nativeAnchor, out lease);
    }

    /// <summary>A tag for one activation of a mod-owned market selection. A control can retain this tag after the
    /// panel changes. A stale tag cannot become current again and does not keep the old HUD alive.</summary>
    public sealed class MarketSelectionLease
    {
        private readonly MarketSelectionBroker broker;

        internal MarketSelectionLease(MarketSelectionBroker broker) { this.broker = broker; }

        /// <summary>On the initialized Unity thread, revalidates the selection before painting custom controls.
        /// Returns an initialized context only for Active. Off-thread calls return Closed without changing ownership.
        /// Pending becomes Active at a matching GUI check, or immediately if the anchor was already visible at entry.
        /// Active leases validate on demand when read or submitted, and ordinary navigation can close them.</summary>
        public MarketSelectionStatus GetStatus(out MarketSelectionContext context) => broker.GetStatus(this, out context);

        /// <summary>Submits the tagged custom control's request synchronously on the initialized Unity thread.
        /// Delivers to this activation's owner at most once, after a fresh identity check. Returns false for a
        /// rejected or reentrant request, a closed or pending lease, invalid input, or a consumer failure.
        /// The stock Buy/Sell action is never called by this method, including after rejection or exception.</summary>
        /// <remarks>Bind each custom command to the lease for the activation it displays. A stale command must call
        /// its captured lease. This entry point is for the custom command and does not invoke Presentation observers
        /// of Vanilla's ButtonBuySell. A successful result is the consumer's acknowledgement.</remarks>
        public bool TrySubmit(MarketPriceDirection direction, int quantity) => broker.TrySubmit(this, direction, quantity);

        /// <summary>On the initialized Unity thread, closes this lease and releases the panel if it is still current.
        /// Stale or off-thread calls have no effect.</summary>
        public void Close() => broker.Close(this);
    }
}
