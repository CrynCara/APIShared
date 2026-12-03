using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Economy;
using APIShared.Events;
using APIShared.Internal;
using CrusaderDE;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Presentation
{
    /// <summary>One opt-in owner for a mod's virtual selection in the native Market trade panel.
    /// Virtual selections share the screen but have no Vanilla resource ID.</summary>
    public static class MarketSelections
    {
        // Nothing initializes a Market interception site until the first opted-in registration.
        private const string ObserverId = "market-selection";
        private static readonly PresentationOperation[] Navigation =
        {
            PresentationOperation.MarketSelectGoods,
            PresentationOperation.MarketCycleGoods,
            PresentationOperation.MarketChangeTradeType,
            PresentationOperation.ExtendedFeaturesAction
        };

        private static MarketSelectionBroker broker;
        private static string initializationFailure;

        /// <summary>Registers a unique owner GUID and case-sensitive owner-local selection ID on the initialized Unity
        /// thread after APIShared readiness. The callback is process-lived and observes only its own accepted tagged
        /// clicks. It runs synchronously without the service holding the engine monitor or a registry lock.
        /// Its boolean result acknowledges the consumer's own transaction. Exceptions are isolated and close that lease.
        /// Every call can revalidate or reject the transaction using the consumer's normal authority and policy.
        /// False returns a reason when shared interception or protected world reads are unavailable, inputs are invalid
        /// or the identity is already registered. The current Market context is validated at selection and submission.</summary>
        /// <remarks>Registration attaches only to existing managed Presentation sites. No UI, price, resource slot,
        /// save data or simulation hook is added. There is no callback replay. An ordinary Vanilla request retains
        /// its existing Pre/Post and forwarding behavior, including while a virtual selection is active.</remarks>
        public static bool TryRegister(string ownerGuid, string selectionId, Func<MarketSelectionTrade, bool> submit,
            out MarketSelectionRegistration registration, out string reason)
        {
            registration = null;
            if (!UnityMainThreadDispatch.IsMainThread)
            { reason = "Market selection registration requires the initialized Unity thread."; return false; }
            if (!MarketSelectionBroker.ValidRegistration(ownerGuid, selectionId, submit))
            { reason = "An owner GUID, selection ID and trade callback are required."; return false; }
            if (broker == null && !TryInitialize(out reason)) return false;
            return broker.TryRegister(ownerGuid, selectionId, submit, out registration, out reason);
        }

        private static bool TryInitialize(out string reason)
        {
            if (initializationFailure != null) { reason = initializationFailure; return false; }
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetNativeWorldReads(out var worldReads, out var diagnostic))
            { reason = diagnostic.Reason; return false; }

            var source = new NativeMarketSelectionReader(worldReads);
            var candidate = new MarketSelectionBroker(() => UnityMainThreadDispatch.IsMainThread, source.TryRead);
            // Hooks are process-lived. If a site refuses attachment, any earlier installed entries remain dormant.
            foreach (PresentationOperation operation in Navigation)
                if (!PresentationEvents.TryRegisterWhenActive(operation, APISharedPlugin.PluginGuid, ObserverId,
                    candidate.BeforeNavigation, candidate.AfterNavigation, out reason, int.MinValue, candidate.HasDemand))
                { initializationFailure = reason; return false; }

            if (!PresentationEvents.TryRegisterWhenActive(PresentationOperation.GuiChecks,
                APISharedPlugin.PluginGuid, ObserverId, null, candidate.AfterGuiChecks,
                out reason, int.MinValue, candidate.HasPendingDemand))
            { initializationFailure = reason; return false; }
            broker = candidate;
            return true;
        }
    }

    // One current lease. Stale tags do not retain the ViewModel, HUD, or world: those belong to current alone.
    // All mutation is Unity-thread confined. Only the demand predicate reads the published reference elsewhere.
    internal sealed class MarketSelectionBroker
    {
        internal delegate bool ReadFrame(MainViewModel expectedReceiver, out MarketSelectionFrame frame);
        private readonly Func<bool> isMainThread;
        private readonly ReadFrame read;
        private readonly HashSet<(string Owner, string Id)> identities = new HashSet<(string, string)>();
        private const int AcknowledgementChecks = 120;
        private Selection current;
        private bool submitting;
        private long readFailures;

        internal MarketSelectionBroker(Func<bool> isMainThread, ReadFrame read)
        {
            this.isMainThread = isMainThread;
            this.read = read;
        }

        internal bool HasDemand() => Volatile.Read(ref current) != null;

        internal bool HasPendingDemand()
        {
            Selection selected = Volatile.Read(ref current);
            return selected != null && !selected.Active;
        }

        internal static bool ValidRegistration(string owner, string id, Func<MarketSelectionTrade, bool> submit) =>
            !string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(id) && submit != null;

        internal bool TryRegister(string owner, string id, Func<MarketSelectionTrade, bool> submit,
            out MarketSelectionRegistration registration, out string reason)
        {
            registration = null;
            if (!identities.Add((owner, id)))
            { reason = "This owner already registered that market selection ID."; return false; }
            registration = new MarketSelectionRegistration(this, owner, id, submit);
            reason = string.Empty;
            return true;
        }

        internal bool TryBegin(MarketSelectionRegistration owner, MainViewModel receiver, int anchor,
            out MarketSelectionLease lease)
        {
            lease = null;
            if (!isMainThread() || receiver == null || anchor <= 0 || !TryRead(receiver, out var frame) ||
                !frame.HasBuilding) return false;
            lease = new MarketSelectionLease(this);
            var next = new Selection(owner, lease, receiver, frame, anchor);
            if (frame.Acknowledges(anchor)) next.Acknowledge(frame);
            Volatile.Write(ref current, next);
            return true;
        }

        internal MarketSelectionStatus GetStatus(MarketSelectionLease lease, out MarketSelectionContext context)
        {
            context = default;
            Selection selected = GetOwned(lease);
            if (selected == null || !TryValidate(selected, out _)) return MarketSelectionStatus.Closed;
            if (!selected.Active) return MarketSelectionStatus.Pending;
            context = selected.Context;
            return MarketSelectionStatus.Active;
        }

        internal bool TrySubmit(MarketSelectionLease lease, MarketPriceDirection direction, int quantity)
        {
            if (quantity <= 0 || (direction != MarketPriceDirection.Buy && direction != MarketPriceDirection.Sell))
                return false;
            Selection selected = GetOwned(lease);
            if (selected == null || submitting || !selected.Active || !TryValidate(selected, out _)) return false;

            submitting = true;
            try { return selected.Owner.Submit(new MarketSelectionTrade(selected.Context, direction, quantity)); }
            catch (Exception error)
            {
                Release(selected);
                Report(ref selected.Owner.Failures, selected.Owner.Description, error);
                return false;
            }
            finally { submitting = false; }
        }

        internal void Close(MarketSelectionLease lease)
        {
            Selection selected = GetOwned(lease);
            if (selected != null) Release(selected);
        }

        internal void BeforeNavigation(PresentationPreEventArgs args)
        {
            if (!isMainThread()) return;
            Selection selected = current;
            if (selected != null && selected.OwnsReceiver(args.ViewModel)) args.State = selected;
        }

        internal void AfterNavigation(PresentationPostEventArgs args)
        {
            if (!isMainThread() || args.WasSkipped || !(args.State is Selection selected)) return;
            // The shared extended-features button also opens report pages or handles other non-good commands.
            // Their changes to the visible context are checked by pending or on-demand validation.
            if (args.Operation == PresentationOperation.ExtendedFeaturesAction &&
                !int.TryParse(args.Parameter as string, out _)) return;
            // Use this invocation's own Pre snapshot. A replacement can already have acquired a newer lease.
            Release(selected);
        }

        internal void AfterGuiChecks(PresentationPostEventArgs args)
        {
            if (!args.OriginalCompleted || !isMainThread()) return;
            Selection selected = current;
            if (selected == null || selected.Active || !TryValidate(selected, out var frame)) return;
            if (frame.Acknowledges(selected.Anchor)) selected.Acknowledge(frame);
            else if (--selected.ChecksRemaining == 0) Release(selected);
        }

        private Selection GetOwned(MarketSelectionLease lease)
        {
            if (!isMainThread()) return null;
            Selection selected = current;
            return selected != null && ReferenceEquals(selected.Lease, lease) ? selected : null;
        }

        private bool TryValidate(Selection selected, out MarketSelectionFrame frame)
        {
            frame = default;
            if (selected.Receiver.TryGetTarget(out var receiver) && TryRead(receiver, out frame) && selected.Matches(frame))
                return true;
            Release(selected);
            return false;
        }

        private bool TryRead(MainViewModel expectedReceiver, out MarketSelectionFrame frame)
        {
            try { return read(expectedReceiver, out frame); }
            catch (Exception error)
            {
                Report(ref readFailures, "Market selection context read", error);
                frame = default;
                return false;
            }
        }

        private void Release(Selection selected)
        {
            if (ReferenceEquals(current, selected)) Volatile.Write(ref current, null);
        }

        private static void Report(ref long failures, string description, Exception error)
        {
            if (!FailureThrottle.ShouldReport(ref failures)) return;
            try { InterceptionDiagnostics.Report(description, error); }
            catch { }
        }

        private sealed class Selection
        {
            internal readonly MarketSelectionRegistration Owner;
            internal readonly MarketSelectionLease Lease;
            internal readonly WeakReference<MainViewModel> Receiver;
            internal readonly int Anchor;
            private readonly object world;
            private readonly WeakReference<object> hud;
            private readonly int player, buildingId;
            private readonly uint buildingGlobalId;
            private bool active;
            internal int ChecksRemaining = AcknowledgementChecks;
            internal MarketSelectionContext Context;
            internal bool Active => Volatile.Read(ref active);

            internal Selection(MarketSelectionRegistration owner, MarketSelectionLease lease, MainViewModel receiver,
                MarketSelectionFrame frame, int anchor)
            {
                Owner = owner;
                Lease = lease;
                Receiver = new WeakReference<MainViewModel>(receiver);
                Anchor = anchor;
                world = frame.World;
                hud = new WeakReference<object>(frame.Hud);
                player = frame.Player;
                buildingId = frame.BuildingId;
                buildingGlobalId = frame.BuildingGlobalId;
            }

            internal bool OwnsReceiver(MainViewModel receiver) =>
                Receiver.TryGetTarget(out var live) && ReferenceEquals(live, receiver);

            internal bool Matches(MarketSelectionFrame frame) =>
                ReferenceEquals(frame.World, world) && frame.Player == player &&
                hud.TryGetTarget(out var live) && ReferenceEquals(frame.Hud, live) &&
                frame.BuildingId == buildingId && frame.BuildingGlobalId == buildingGlobalId &&
                (!Active || frame.Acknowledges(Anchor));

            internal void Acknowledge(MarketSelectionFrame frame)
            {
                Context = new MarketSelectionContext(player, frame.BuildingId, frame.BuildingGlobalId, Anchor);
                Volatile.Write(ref active, true);
            }
        }
    }

    internal readonly struct MarketSelectionFrame
    {
        internal readonly object World, Hud;
        internal readonly int Player, NativeGood, BuildingId;
        internal readonly uint BuildingGlobalId;

        internal MarketSelectionFrame(object world, object hud, int player, int nativeGood, int buildingId, uint buildingGlobalId)
        {
            World = world;
            Hud = hud;
            Player = player;
            NativeGood = nativeGood;
            BuildingId = buildingId;
            BuildingGlobalId = buildingGlobalId;
        }

        internal bool HasBuilding => BuildingId > 0 && BuildingGlobalId != 0;
        internal bool Acknowledges(int anchor) => NativeGood == anchor && HasBuilding;
    }

    internal sealed class NativeMarketSelectionReader
    {
        // The native building panel reports these on both GameData and its most recent PlayState.
        private const int InGame = 16, MarketTrade = 57;
        private readonly NativeWorldReadClient worlds;

        internal NativeMarketSelectionReader(NativeWorldReadClient worlds) { this.worlds = worlds; }

        internal unsafe bool TryRead(MainViewModel expectedReceiver, out MarketSelectionFrame frame)
        {
            frame = default;
            if (!MainViewModel.viewModelLoaded || !ReferenceEquals(MainViewModel.Instance, expectedReceiver) ||
                expectedReceiver.IsMapEditorMode || !expectedReceiver.Show_HUD_Building) return false;
            HUD_Buildings hud = expectedReceiver.HUDBuildingPanel;
            if (hud == null) return false;

            lock (worlds.SyncRoot)
            {
                if (!worlds.TryReadCurrent(out var world, out _)) return false;
                var data = GameData.Instance;
                var state = data?.lastGameState;
                var players = GamePlayerManagerAPI.Instance;
                if (data == null || data.app_mode != InGame || state == null || players == null ||
                    (state.gotMarket & 1) == 0) return false;
                int player = players.GetLocalPlayerId();
                if (player < 1 || player > 8 || player != PlayerPerspectiveAPI.GetControlledPlayerId() ||
                    player != PlayerPerspectiveAPI.GetViewedPlayerId()) return false;
                int buildingId = state.in_structure;
                if (!BuildingAccess.TryGetById(buildingId, out var building, out _) ||
                    building->r_AliveState != AliveState.IsAlive || building->r_PlayerIdOwner != player)
                    return false;
                uint globalId = building->r_GlobalId;
                int nativeGood = data.app_sub_mode == MarketTrade && state.app_sub_mode == MarketTrade
                    ? state.trading_current_goods : 0;
                if (!worlds.TryReadCurrent(world, out _, out _)) return false;
                frame = new MarketSelectionFrame(world.World, hud, player, nativeGood, buildingId, globalId);
                return true;
            }
        }
    }
}
