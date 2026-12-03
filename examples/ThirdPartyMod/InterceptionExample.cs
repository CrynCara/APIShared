using System;
using APIShared.Commands;
using APIShared.Economy;
using APIShared.Presentation;

namespace ThirdPartyMod
{
    internal static class InterceptionExample
    {
        // A consumer owns activation/settings. Zero keeps this illustrative policy inactive.
        internal static int MaximumConcreteRequest = 0;

        internal static PresentationRegistration RegisterBuildingPanelObserver(Action<CrusaderDE.MainViewModel> refresh,
            Action<string> log)
        {
            if (!PresentationEvents.TryRegisterToggleable(PresentationOperation.BuildingPanelSetup, ExamplePlugin.Guid,
                "BuildingPanelRefresh", null, args =>
                {
                    if (args.OriginalCompleted) refresh(args.ViewModel);
                }, false, out var registration, out string reason)) log(reason);
            // Enable the observer when the first owned panel needs it. Disable it when the last is disposed.
            return registration;
        }

        // Call once during Unity startup only when the consumer supplies an owned policy.
        // ownsRequest must filter both logical activation and the current panel/button context.
        internal static void RegisterMarketReplacement(Func<PresentationPreEventArgs, bool> ownsRequest,
            Action<object> replace, Action<string> log)
        {
            if (!PresentationEvents.TryRegister(PresentationOperation.MarketBuySell, ExamplePlugin.Guid,
                "OwnedMarketAction", args => {
                    if (args.SkipOriginalFunction || !ownsRequest(args)) return;
                    // Defer effects: another Pre can veto; replace receives the final Parameter.
                    // Do not retain args.ViewModel or put consumer IDs into native goods arrays.
                    args.Replacement = replace;
                }, null, out string reason)) log(reason);
        }

        // Run after APIShared readiness on the Unity thread.
        internal static MarketSelectionRegistration RegisterVirtualMarketGood(Func<MarketSelectionTrade, bool> trade,
            Action<string> log)
        {
            if (!MarketSelections.TryRegister(ExamplePlugin.Guid, "ExampleGood", trade, out var registration, out var reason))
                log(reason);
            return registration;
        }

        // Called after the stock panel-opening request. Bind the buy/sell command wrappers
        // before leaving the opening handler. Enable them only once the lease reports Active.
        internal static Func<MarketPriceDirection, int, bool> CaptureMarketButtons(MarketSelectionRegistration registration,
            CrusaderDE.MainViewModel viewModel, int nativeAnchor, out MarketSelectionLease lease)
        {
            if (!registration.TryBegin(viewModel, nativeAnchor, out lease)) return null;
            var captured = lease;
            return (direction, quantity) => captured.TrySubmit(direction, quantity);
        }

        internal static void Register(Action<string> log)
        {
            if (!GameActionEvents.TryRegisterWithFinalValidation(ExamplePlugin.Guid, "RecruitmentCeiling", args => {
                int maximum = MaximumConcreteRequest;
                if (maximum <= 0 || args.SkipOriginalFunction || args.Command != Enums.GameActionCommand.MakeTroop) return;
                // This demonstrates a ceiling on the sent request, not an affordability calculation.
                if (args.StructureId > maximum) args.StructureId = maximum;
                args.State = maximum;
            }, args => {
                // Only this registration receives its own Pre State. Post does not confirm unit creation.
                if (args.Command == Enums.GameActionCommand.MakeTroop && args.WasSkipped)
                    log("Recruitment request vetoed by a participant.");
            }, args => !(args.State is int maximum) || args.StructureId <= maximum, out string reason)) log(reason);

            if (!PresentationEvents.TryRegister(PresentationOperation.RecruitmentEnter, ExamplePlugin.Guid,
                "RecruitmentTooltip", null, args => {
                    if (!args.OriginalCompleted) return;
                    // Extend only an explicitly owned text/control here. Do not retain args.ViewModel.
                }, out reason)) log(reason);
        }
    }
}
