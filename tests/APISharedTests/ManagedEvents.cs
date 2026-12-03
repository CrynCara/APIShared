using System;
using System.Reflection;
using APIShared.Commands;
using APIShared.Economy;
using APIShared.Events;
using APIShared.Presentation;
using APIShared.Recruitment;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TestAssert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace APISharedTests
{
    public partial class RuntimeTests
    {
        [TestMethod]
        public void BuildingPanelSetupObservesTheCompletedTwoArgumentOriginalWithoutChangingIt()
        {
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var receiver = (CrusaderDE.MainViewModel)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(CrusaderDE.MainViewModel));
            var target = typeof(CrusaderDE.MainViewModel).GetMethod(nameof(CrusaderDE.MainViewModel.setUpInbuilding),
                BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int) }, null);
            TestAssert.AreEqual(typeof(void), target?.ReturnType);
            TestAssert.IsFalse(PresentationEvents.TryRegister(PresentationOperation.BuildingPanelSetup,
                "test", "would-veto", _ => { }, _ => { }, out var reason));
            StringAssert.Contains(reason, "Post observers only");
            TestAssert.IsFalse(PresentationEvents.TryRegisterViewInputGuard(PresentationOperation.BuildingPanelSetup,
                "test", "would-guard", (_, _) => false, out _));
            TestAssert.IsFalse(PresentationEvents.TryRegisterToggleable(PresentationOperation.BuildingPanelSetup,
                "test", "would-veto", _ => { }, _ => { }, false, out var refused, out _));
            TestAssert.IsNull(refused);

            int observations = 0, originalCalls = 0;
            PresentationPostEventArgs observed = null;
            Action<CrusaderDE.MainViewModel, int, int> original = (self, panel, type) =>
            {
                TestAssert.AreSame(receiver, self);
                TestAssert.AreEqual(originalCalls == 0 ? -4 : 7, panel);
                TestAssert.AreEqual(originalCalls == 0 ? 12 : 33, type);
                originalCalls++;
            };
            TestAssert.IsTrue(events.TryRegister("a", "faulty-post", null, _ => throw new InvalidOperationException(), out _));
            TestAssert.IsTrue(events.TryRegister("b", "observe", null, args =>
            {
                observed = args;
                observations++;
                if (observations == 1)
                    PresentationEvents.ExecuteBuildingPanelSetup(events, receiver, 7, 33, original);
            }, out _));

            PresentationEvents.ExecuteBuildingPanelSetup(events, receiver, -4, 12, original);

            TestAssert.AreEqual(2, originalCalls);
            TestAssert.AreEqual(1, observations);
            TestAssert.AreEqual(1L, events.CallbackFailures);
            TestAssert.AreSame(receiver, observed.ViewModel);
            TestAssert.AreEqual(PresentationOperation.BuildingPanelSetup, observed.Operation);
            TestAssert.IsTrue(observed.OriginalCompleted);
            TestAssert.IsNull(observed.Parameter);
            TestAssert.IsNull(observed.State);
        }

        [TestMethod]
        public void BuildingPanelSetupRetainsTheOriginalExceptionAndAllocatesNothingWhenDormant()
        {
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var registration = new PresentationRegistration(false);
            PresentationPostEventArgs observed = null;
            TestAssert.IsTrue(events.TryRegister("test", "observe", null, args => observed = args, out _,
                isActive: registration.ReadEnabled));
            int calls = 0;
            Action<CrusaderDE.MainViewModel, int, int> original = (_, panel, type) => calls += panel + type;
            for (int i = 0; i < 128; i++) PresentationEvents.ExecuteBuildingPanelSetup(events, null, 1, 1, original);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++) PresentationEvents.ExecuteBuildingPanelSetup(events, null, 1, 1, original);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            TestAssert.AreEqual(0L, bytes);
            TestAssert.AreEqual(2 * (128 + 1_000), calls);
            TestAssert.IsNull(observed);

            var failure = new ArgumentException("Original failed.");
            registration.SetEnabled(true);
            var thrown = TestAssert.ThrowsExactly<ArgumentException>(() =>
                PresentationEvents.ExecuteBuildingPanelSetup(events, null, 0, 0, (_, _, _) =>
                {
                    registration.SetEnabled(false);
                    throw failure;
                }));
            TestAssert.AreSame(failure, thrown);
            TestAssert.AreSame(failure, observed.OriginalException);
            TestAssert.IsFalse(observed.OriginalCompleted);
            observed = null;
            PresentationEvents.ExecuteBuildingPanelSetup(events, null, 0, 0, original);
            TestAssert.IsNull(observed);
        }

        [TestMethod]
        public void GameActionValidatorChecksFinalInputsAndOwnStateAfterEqualPriorityPre()
        {
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            var ticket = new object();
            GameActionFinalValidationEventArgs inputs = null;
            GameActionPostEventArgs completion = null;
            int accepted = 0, originals = 0;
            TestAssert.IsTrue(GameActionEvents.TryRegisterValidator(events, "a", "guard", a => a.State = ticket,
                a => completion = a, a => { inputs = a; return a.Value2 == a.OriginalValue2; },
                out _, order: int.MaxValue, accepted: _ => accepted++));
            TestAssert.IsFalse(events.TryRegister("a", "guard", _ => { }, null, out _));
            TestAssert.IsTrue(events.TryRegister("b", "edit", a =>
            {
                a.StructureId = 4;
                a.ActionState = 5;
                a.Value2 = 6;
                a.State = new object();
            }, null, out _, order: int.MaxValue));

            int result = GameActionEvents.DispatchThrough(events, Enums.GameActionCommand.Ally_Orders, 1, 2, 3,
                (_, _, _, _) => ++originals);
            TestAssert.AreEqual(0, result);
            TestAssert.AreEqual(0, originals);
            TestAssert.AreEqual(0, accepted);
            TestAssert.AreEqual(Enums.GameActionCommand.Ally_Orders, inputs.Command);
            TestAssert.AreEqual((1, 2, 3), (inputs.OriginalStructureId, inputs.OriginalActionState, inputs.OriginalValue2));
            TestAssert.AreEqual((4, 5, 6), (inputs.StructureId, inputs.ActionState, inputs.Value2));
            TestAssert.AreSame(ticket, inputs.State);
            TestAssert.AreSame(ticket, completion.State);
            TestAssert.IsTrue(completion.WasSkipped);
        }

        [TestMethod]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(false, false)]
        public void GameActionValidatorHandlesPreVetoFailureAndAcceptance(bool preVeto, bool validatorFails)
        {
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            GameActionPostEventArgs completion = null;
            int validations = 0, accepted = 0, originals = 0;
            TestAssert.IsTrue(events.TryRegister("a", "optional-veto", a => a.SkipOriginalFunction = preVeto, null, out _));
            TestAssert.IsTrue(GameActionEvents.TryRegisterValidator(events, "b", "guard", null,
                a => completion = a, _ =>
                {
                    validations++;
                    if (validatorFails) throw new InvalidOperationException("validator failed");
                    return true;
                }, out _, accepted: _ => accepted++));
            int result = GameActionEvents.DispatchThrough(events, Enums.GameActionCommand.Ally_RequestGoods, 1, 2, 3,
                (_, _, _, _) => ++originals);

            bool skipped = preVeto || validatorFails;
            TestAssert.AreEqual(preVeto ? 0 : 1, validations);
            TestAssert.AreEqual(validatorFails ? 1L : 0L, events.CallbackFailures);
            TestAssert.AreEqual(skipped ? 0 : 1, accepted);
            TestAssert.AreEqual(skipped ? 0 : 1, originals);
            TestAssert.AreEqual(skipped ? 0 : 1, result);
            TestAssert.AreEqual(skipped, completion.WasSkipped);
        }

        [TestMethod]
        [DataRow("Pre")]
        [DataRow("FinalValidation")]
        [DataRow("Accepted")]
        [DataRow("Post")]
        public void GameActionBlocksOnlyConfiguredNestedCommandsForTheActiveInvocation(string phase)
        {
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            var guarded = Enums.GameActionCommand.Ally_Orders;
            var ordinary = Enums.GameActionCommand.MakeTroop;
            var commandList = new[] { guarded };
            bool active = true;
            int nestedGuarded = -1, nestedOrdinary = -1, originals = 0, notifications = 0;
            GameActionEvents.Call original = (_, _, _, _) => { originals++; return 99; };
            void InvokeNested()
            {
                notifications++;
                // The protection and activation remain paired with the invoking callback.
                active = false;
                nestedGuarded = GameActionEvents.DispatchThrough(events, guarded, 1, 2, 3, original);
                nestedOrdinary = GameActionEvents.DispatchThrough(events, ordinary, 1, 2, 3, original);
            }

            TestAssert.IsTrue(GameActionEvents.TryRegisterValidator(events, "a", "guard", null, null,
                _ => true, out _, strictNestedKinds: commandList, isActive: () => active));
            TestAssert.IsTrue(GameActionEvents.TryRegisterValidator(events, "b", "nested",
                phase == "Pre" ? _ => InvokeNested() : null,
                phase == "Post" ? _ => InvokeNested() : null,
                _ =>
                {
                    if (phase == "FinalValidation") InvokeNested();
                    return true;
                },
                out _, accepted: phase == "Accepted" ? _ => InvokeNested() : null));
            commandList[0] = ordinary;

            TestAssert.AreEqual(99, GameActionEvents.DispatchThrough(events, ordinary, 1, 2, 3, original));
            TestAssert.AreEqual(2, originals);
            TestAssert.AreEqual(0, nestedGuarded);
            TestAssert.AreEqual(99, nestedOrdinary);
            TestAssert.AreEqual(99, GameActionEvents.DispatchThrough(events, ordinary, 1, 2, 3, original));
            TestAssert.AreEqual(5, originals);
            TestAssert.AreEqual(99, nestedGuarded);
            TestAssert.AreEqual(99, nestedOrdinary);
            TestAssert.AreEqual(2, notifications);
        }

        [TestMethod]
        public void RecruitmentCtrlCeilingBecomesConcreteEvenWhenAssignedTheSameAmount()
        {
            var args = new GameActionPreEventArgs(Enums.GameActionCommand.MakeTroop, 1000, 22, 0);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(args.InterpretCtrlSentinel);
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            events.TryRegister("a", "costs", a => a.StructureId = 1000, null, out _);
            events.TryRegister("b", "limits", a => {
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsFalse(a.InterpretCtrlSentinel);
                var decision = RecruitmentRequestPolicy.ApplyMaximum(a.StructureId, 7, 20, a.InterpretCtrlSentinel);
                a.StructureId = decision.AmountToForward;
            }, null, out _);
            var invocation = events.Begin(args);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(20, invocation.Pre.StructureId);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(invocation.Pre.HasConcreteRecruitmentAmount);
        }

        [TestMethod]
        public void FailingRecruitmentObserverRestoresTheSentinelAndAllArguments()
        {
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            events.TryRegister("a", "bad", a => {
                a.StructureId = 1000; a.ActionState = 55; a.Value2 = 5; a.SkipOriginalFunction = true; throw new Exception();
            }, null, out _);
            var invocation = events.Begin(new GameActionPreEventArgs(Enums.GameActionCommand.MakeTroop, 1000, 22, 0));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(invocation.Pre.InterpretCtrlSentinel);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsFalse(invocation.Pre.HasConcreteRecruitmentAmount);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsFalse(invocation.Pre.SkipOriginalFunction);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(22, invocation.Pre.ActionState);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(0, invocation.Pre.Value2);
        }

        [TestMethod]
        public void ReservationUsesFinalAmountAndVetoIsNotARecruitmentAcknowledgement()
        {
            var events = new InterceptionEvent<GameActionPreEventArgs, GameActionPostEventArgs>();
            int reservation = -1;
            events.TryRegister("a", "limit", a => a.State = 8, a => reservation = a.WasSkipped ? 0 :
                RecruitmentRequestPolicy.ReconcilePendingAmount((int)a.State, a.StructureId, a.HasConcreteRecruitmentAmount), out _);
            events.TryRegister("b", "cost", a => a.StructureId = 3, null, out _);
            var invocation = events.Begin(new GameActionPreEventArgs(Enums.GameActionCommand.MakeTroop, 1000, 22, 0));
            invocation.Complete(s => new GameActionPostEventArgs(invocation.Pre, 0, s));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(3, reservation);
            events.TryRegister("c", "veto", a => a.SkipOriginalFunction = true, null, out _);
            invocation = events.Begin(new GameActionPreEventArgs(Enums.GameActionCommand.MakeTroop, 1000, 22, 0));
            invocation.Complete(s => new GameActionPostEventArgs(invocation.Pre, 0, s));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(0, reservation);
        }

        [TestMethod]
        public void PresentationGuardChecksOriginalAndFinalInputBeforeAnyReplacement()
        {
            const PresentationOperation operation = PresentationOperation.MarketBuySell;
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var guards = new PresentationEvents.ViewInputGuards();
            int preCalls = 0, originals = 0, replacements = 0;
            PresentationPostEventArgs completion = null;
            TestAssert.IsTrue(guards.TryRegister("policy", "trade", (_, value) => (int)value != 100, out _));
            TestAssert.IsTrue(events.TryRegister("mod", "rewrite", args =>
            {
                preCalls++;
                if ((int)args.Parameter == 2)
                {
                    args.Parameter = 100;
                    args.Replacement = _ => replacements++;
                }
            }, args => completion = args, out _));

            PresentationEvents.ExecuteView(events, guards, operation, null, 100, (_, value) => originals++);
            TestAssert.AreEqual(0, preCalls);
            TestAssert.IsNull(completion);
            PresentationEvents.ExecuteView(events, guards, operation, null, 2, (_, value) => originals++);
            TestAssert.AreEqual(1, preCalls);
            TestAssert.AreEqual(100, completion.Parameter);
            TestAssert.IsTrue(completion.WasSkipped);
            TestAssert.IsFalse(completion.WasReplaced);
            TestAssert.AreEqual(0, originals);
            TestAssert.AreEqual(0, replacements);
            PresentationEvents.ExecuteView(events, guards, operation, null, 1, (_, value) => originals++);
            TestAssert.AreEqual(1, originals);
            TestAssert.IsTrue(completion.OriginalCompleted);
        }

        [TestMethod]
        public void PresentationGuardChecksNestedCallsAcrossSitesAndIsolatesErrors()
        {
            const PresentationOperation operation = PresentationOperation.MarketBuySell;
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var outer = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var guards = new PresentationEvents.ViewInputGuards();
            int originals = 0, nestedPreCalls = 0;
            TestAssert.IsTrue(guards.TryRegister("policy", "trade", (_, value) =>
            {
                if ((int)value == 101) throw new InvalidOperationException("Test guard failure");
                return (int)value != 100;
            }, out _));
            TestAssert.IsTrue(events.TryRegister("mod", "observe", _ => nestedPreCalls++, null, out _));
            TestAssert.IsTrue(outer.TryRegister("mod", "nested", _ =>
            {
                foreach (int input in new[] { 100, 101, 1 })
                    PresentationEvents.ExecuteView(events, guards, operation, null, input, (_, value) => originals++);
            }, null, out _));

            PresentationEvents.Execute(outer,
                new PresentationPreEventArgs(PresentationOperation.MarketSelectGoods, null, null), _ => { });
            TestAssert.AreEqual(1, originals);
            TestAssert.AreEqual(0, nestedPreCalls);
            TestAssert.AreEqual(1L, guards.Failures);
        }

        [TestMethod]
        public void PresentationPreservesFinalParameterAndReportsOriginalErrorsForCleanup()
        {
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            var state = new object();
            var error = new Exception("original failed");
            bool cleaned = false;
            events.TryRegister("a", "scope", a => { a.Parameter = "GuardStanceButton"; a.State = state; }, a => {
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreSame(state, a.State); Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreSame(error, a.OriginalException);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsFalse(a.OriginalCompleted); Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual("GuardStanceButton", a.Parameter); cleaned = true;
            }, out _);
            var invocation = events.Begin(new PresentationPreEventArgs(PresentationOperation.TroopPanelEnter, null, "StanceButton"));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual("StanceButton", invocation.Pre.OriginalParameter);
            invocation.Complete(s => new PresentationPostEventArgs(invocation.Pre, s, error));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(cleaned);
        }

        [TestMethod]
        [DataRow(PresentationOperation.RechargeSiegeAmmo)]
        [DataRow(PresentationOperation.MarketSelectGoods)]
        [DataRow(PresentationOperation.MarketCycleGoods)]
        [DataRow(PresentationOperation.MarketBuySell)]
        [DataRow(PresentationOperation.MarketChangeTradeType)]
        [DataRow(PresentationOperation.ExtendedFeaturesAction)]
        public void ReplacementRunsAfterAllPreWithFinalParameterAndLaterVetoSuppressesEveryEffect(PresentationOperation operation)
        {
            foreach (bool veto in new[] { false, true })
            {
                int replacements = 0, originals = 0;
                PresentationPostEventArgs completed = null;
                var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
                events.TryRegister("a", "replacement", a => a.Replacement = p => {
                    Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual("final", p); replacements++;
                }, a => completed = a, out _);
                events.TryRegister("b", "broken", a => { a.Replacement = p => throw new Exception(); throw new Exception(); }, null, out _);
                events.TryRegister("c", "last", a => { a.Parameter = "final"; a.SkipOriginalFunction = veto; }, null, out _);
                events.TryRegister("d", "cannot-clear-veto", a => a.SkipOriginalFunction = false, null, out _);
                PresentationEvents.Execute(events, new PresentationPreEventArgs(operation, null, "initial"), p => originals++);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(veto ? 0 : 1, replacements);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(0, originals);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(veto, completed.WasSkipped);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(!veto, completed.WasReplaced);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsFalse(completed.OriginalCompleted);
            }
        }

        [TestMethod]
        [DataRow(PresentationOperation.RechargeSiegeAmmo)]
        [DataRow(PresentationOperation.MarketSelectGoods)]
        [DataRow(PresentationOperation.MarketCycleGoods)]
        [DataRow(PresentationOperation.MarketBuySell)]
        [DataRow(PresentationOperation.MarketChangeTradeType)]
        [DataRow(PresentationOperation.ExtendedFeaturesAction)]
        public void ReplacementFailureStillCleansUpPostAndCannotRetryVanilla(PresentationOperation operation)
        {
            int originals = 0;
            var error = new InvalidOperationException("replacement");
            PresentationPostEventArgs completed = null;
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            events.TryRegister("a", "replacement", a => a.Replacement = p => throw error, a => completed = a, out _);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.ThrowsExactly<InvalidOperationException>(() => PresentationEvents.Execute(events,
                new PresentationPreEventArgs(operation, null, null), p => originals++));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(0, originals);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreSame(error, completed.CompletionException);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsNull(completed.OriginalException);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(completed.WasReplaced);
        }

        [TestMethod]
        [DataRow(PresentationOperation.MarketSelectGoods)]
        [DataRow(PresentationOperation.MarketCycleGoods)]
        [DataRow(PresentationOperation.MarketBuySell)]
        [DataRow(PresentationOperation.MarketChangeTradeType)]
        [DataRow(PresentationOperation.ExtendedFeaturesAction)]
        public void MarketPresentationPreservesReceiverFinalParameterAndOwnerPrivateState(PresentationOperation operation)
        {
            // No game constructors or global hooks: execute the same shared dispatch with an inert receiver.
            var receiver = (CrusaderDE.MainViewModel)System.Runtime.Serialization.FormatterServices
                .GetUninitializedObject(typeof(CrusaderDE.MainViewModel));
            var initial = new object();
            var final = new object();
            var firstState = new object();
            var secondState = new object();
            object stateSeenBySecondPre = firstState;
            CrusaderDE.MainViewModel originalReceiver = null;
            object originalParameter = null;
            PresentationPostEventArgs firstPost = null, secondPost = null;
            var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            TestAssert.IsTrue(events.TryRegister("a", "owned-state", a => {
                a.Parameter = final; a.State = firstState;
            }, a => firstPost = a, out _));
            TestAssert.IsTrue(events.TryRegister("b", "owned-state", a => {
                stateSeenBySecondPre = a.State; a.State = secondState;
            }, a => secondPost = a, out _));
            var pre = new PresentationPreEventArgs(operation, receiver, initial);
            PresentationEvents.Execute(events, pre, receiver, (self, parameter) => {
                originalReceiver = self; originalParameter = parameter;
            });

            TestAssert.AreSame(initial, pre.OriginalParameter);
            TestAssert.AreSame(receiver, pre.Instance);
            TestAssert.AreSame(receiver, pre.ViewModel);
            TestAssert.AreSame(receiver, originalReceiver);
            TestAssert.AreSame(final, originalParameter);
            TestAssert.IsNull(stateSeenBySecondPre);
            TestAssert.AreSame(firstState, firstPost.State);
            TestAssert.AreSame(secondState, secondPost.State);
            TestAssert.AreEqual(operation, firstPost.Operation);
            TestAssert.AreSame(receiver, firstPost.Instance);
            TestAssert.AreSame(receiver, firstPost.ViewModel);
            TestAssert.AreSame(final, firstPost.Parameter);
            TestAssert.IsTrue(firstPost.OriginalCompleted);
            TestAssert.IsFalse(firstPost.WasSkipped);
            TestAssert.IsFalse(firstPost.WasReplaced);
            TestAssert.IsNull(firstPost.CompletionException);
            TestAssert.AreEqual(0L, events.CallbackFailures);
        }

        [TestMethod]
        public void MarketSelectionAcknowledgesTheAnchorThenDeliversOnlyTheCurrentOwnersTaggedClicks()
        {
            var fixture = new MarketSelectionFixture();
            int fishTrades = 0;
            MarketSelectionTrade trade = default;
            var medium = fixture.Register("medium", value => { trade = value; return true; });
            var fish = fixture.Register("fish", _ => { fishTrades++; return true; });
            TestAssert.IsFalse(fixture.Broker.TryRegister("fish", "good", _ => true, out _, out _));

            TestAssert.IsTrue(medium.TryBegin(fixture.Receiver, 24, out var mediumLease));
            TestAssert.AreEqual(MarketSelectionStatus.Pending, mediumLease.GetStatus(out _));
            TestAssert.IsFalse(mediumLease.TrySubmit(MarketPriceDirection.Buy, 5));

            fixture.Observe(23, 6, 90);
            TestAssert.AreEqual(MarketSelectionStatus.Pending, mediumLease.GetStatus(out _));
            fixture.Frame = fixture.CreateFrame(24, 6, 90);
            TestAssert.AreEqual(MarketSelectionStatus.Pending, mediumLease.GetStatus(out _));
            fixture.GuiCheck();
            TestAssert.AreEqual(MarketSelectionStatus.Active, mediumLease.GetStatus(out var context));
            TestAssert.AreEqual(1, context.PlayerId);
            TestAssert.AreEqual(6, context.BuildingId);
            TestAssert.AreEqual(90u, context.BuildingGlobalId);
            TestAssert.AreEqual(24, context.NativeAnchor);
            int reads = fixture.Reads;
            fixture.GuiCheck();
            TestAssert.AreEqual(reads, fixture.Reads);
            TestAssert.IsTrue(mediumLease.TrySubmit(MarketPriceDirection.Sell, 25));
            TestAssert.AreEqual(MarketPriceDirection.Sell, trade.Direction);
            TestAssert.AreEqual(25, trade.Quantity);
            TestAssert.AreEqual(90u, trade.Context.BuildingGlobalId);

            // Fish and Medium both open their resource over a stock anchor. Clicking an old control
            // still references the old selection, even if both were opened over the very same good.
            TestAssert.IsTrue(fish.TryBegin(fixture.Receiver, 24, out var fishLease));
            mediumLease.Close();
            TestAssert.AreEqual(MarketSelectionStatus.Closed, mediumLease.GetStatus(out context));
            TestAssert.AreEqual(0u, context.BuildingGlobalId);
            TestAssert.IsFalse(mediumLease.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.IsTrue(fishLease.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.AreEqual(1, fishTrades);
        }

        [TestMethod]
        public void PendingMarketSelectionCannotAcknowledgeTheAnchorOnAReplacementBuilding()
        {
            var fixture = new MarketSelectionFixture();
            var owner = fixture.Register("medium", _ => true);
            TestAssert.IsTrue(owner.TryBegin(fixture.Receiver, 24, out var lease));
            fixture.Observe(24, 6, 91);
            TestAssert.AreEqual(MarketSelectionStatus.Closed, lease.GetStatus(out _));
            TestAssert.IsFalse(lease.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.IsFalse(fixture.Broker.HasPendingDemand());
        }

        [TestMethod]
        [DataRow("world")]
        [DataRow("view-model")]
        [DataRow("hud")]
        [DataRow("player")]
        [DataRow("slot")]
        [DataRow("global-id")]
        [DataRow("anchor")]
        [DataRow("panel-closed")]
        public void MarketSelectionRevalidatesEveryIdentityBeforeDeliveringAnActiveClick(string change)
        {
            var fixture = new MarketSelectionFixture();
            int trades = 0;
            var owner = fixture.Register("medium", _ => { trades++; return true; });
            fixture.Observe(24, 6, 90);
            TestAssert.IsTrue(owner.TryBegin(fixture.Receiver, 24, out var lease));
            TestAssert.IsTrue(lease.TrySubmit(MarketPriceDirection.Buy, 5));
            switch (change)
            {
                case "world": fixture.World = new object(); break;
                case "view-model": fixture.Receiver = NewMarketReceiver(); break;
                case "hud": fixture.Hud = new object(); break;
                case "player": fixture.Player = 2; break;
            }
            fixture.Frame = fixture.CreateFrame(
                change == "panel-closed" ? 0 : change == "anchor" ? 22 : 24,
                change == "slot" ? 7 : 6, change == "global-id" ? 91u : 90u);

            TestAssert.IsFalse(lease.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.AreEqual(1, trades);
            TestAssert.AreEqual(MarketSelectionStatus.Closed, lease.GetStatus(out _));
            TestAssert.IsFalse(fixture.Broker.HasDemand());
        }

        [TestMethod]
        public void MarketSelectionKeepsVetoesAndNativeForwardingWhileClearingRealNavigation()
        {
            var fixture = new MarketSelectionFixture();
            var medium = fixture.Register("medium", _ => false);
            var fish = fixture.Register("fish", _ => false);
            fixture.Observe(24, 6, 90);
            TestAssert.IsTrue(medium.TryBegin(fixture.Receiver, 24, out var lease));

            // The same dispatcher is used for native calls. A real stock click remains an
            // ordinary input even if a custom control happens to hold a live lease.
            var buySell = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
            PresentationPostEventArgs buyPost = null;
            TestAssert.IsTrue(buySell.TryRegister("legacy", "post", null, args => buyPost = args, out _));
            var guards = new PresentationEvents.ViewInputGuards();
            object parameter = new object();
            int nativeCalls = 0;
            Action<CrusaderDE.MainViewModel, object> original = (receiver, value) =>
            {
                TestAssert.AreSame(fixture.Receiver, receiver);
                TestAssert.AreSame(parameter, value);
                nativeCalls++;
            };
            PresentationEvents.ExecuteView(buySell, guards, PresentationOperation.MarketBuySell, fixture.Receiver, parameter, original);
            TestAssert.AreEqual(1, nativeCalls);
            TestAssert.IsTrue(buyPost.OriginalCompleted);
            TestAssert.AreEqual(MarketSelectionStatus.Active, lease.GetStatus(out _));

            var select = fixture.CreateNavigationEvents();
            bool veto = true;
            bool replace = false;
            MarketSelectionLease newerLease = null;
            TestAssert.IsTrue(select.TryRegister("test", "veto-or-replace", args =>
            {
                args.SkipOriginalFunction = veto;
                if (replace)
                    args.Replacement = _ => TestAssert.IsTrue(fish.TryBegin(fixture.Receiver, 24, out newerLease));
            }, null, out _));
            PresentationEvents.ExecuteView(select, guards, PresentationOperation.MarketSelectGoods, fixture.Receiver, parameter, original);
            TestAssert.AreEqual(1, nativeCalls);
            TestAssert.AreEqual(MarketSelectionStatus.Active, lease.GetStatus(out _));

            veto = false;
            PresentationEvents.ExecuteView(select, guards, PresentationOperation.ExtendedFeaturesAction, fixture.Receiver, parameter, original);
            TestAssert.AreEqual(2, nativeCalls);
            TestAssert.AreEqual(MarketSelectionStatus.Active, lease.GetStatus(out _));

            replace = true;
            PresentationEvents.ExecuteView(select, guards, PresentationOperation.MarketSelectGoods, fixture.Receiver, parameter, original);
            TestAssert.AreEqual(2, nativeCalls);
            TestAssert.AreEqual(MarketSelectionStatus.Closed, lease.GetStatus(out _));
            TestAssert.AreEqual(MarketSelectionStatus.Active, newerLease.GetStatus(out _));

            replace = false;
            // An ordinary selection of the same stock anchor still retires the virtual selection.
            PresentationEvents.ExecuteView(select, guards, PresentationOperation.MarketSelectGoods, fixture.Receiver, parameter, original);
            TestAssert.AreEqual(3, nativeCalls);
            TestAssert.AreEqual(MarketSelectionStatus.Closed, newerLease.GetStatus(out _));
        }

        [TestMethod]
        public void MarketSelectionClosesOnAcknowledgementTimeoutAndIsolatesRejectedAndReentrantTrades()
        {
            var fixture = new MarketSelectionFixture();
            int attempts = 0;
            MarketSelectionLease tag = null;
            bool nestedAccepted = true;
            var owner = fixture.Register("fish", _ =>
            {
                attempts++;
                nestedAccepted = tag.TrySubmit(MarketPriceDirection.Sell, 5);
                if (attempts == 1) return false;
                throw new InvalidOperationException("test trade failure");
            });
            TestAssert.IsTrue(owner.TryBegin(fixture.Receiver, 24, out var pending));
            for (int i = 0; i < 120; i++) fixture.GuiCheck();
            TestAssert.AreEqual(MarketSelectionStatus.Closed, pending.GetStatus(out _));

            fixture.Observe(24, 6, 90);
            TestAssert.IsTrue(owner.TryBegin(fixture.Receiver, 24, out tag));
            fixture.UnityThread = false;
            tag.Close();
            TestAssert.IsFalse(tag.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.AreEqual(0, attempts);
            fixture.UnityThread = true;
            TestAssert.IsFalse(tag.TrySubmit(MarketPriceDirection.Buy, 0));
            TestAssert.IsFalse(tag.TrySubmit((MarketPriceDirection)10, 5));
            TestAssert.IsFalse(tag.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.IsFalse(nestedAccepted);
            TestAssert.AreEqual(MarketSelectionStatus.Active, tag.GetStatus(out _));
            TestAssert.IsFalse(tag.TrySubmit(MarketPriceDirection.Buy, 5));
            TestAssert.AreEqual(2, attempts);
            TestAssert.AreEqual(MarketSelectionStatus.Closed, tag.GetStatus(out _));
        }

        private static CrusaderDE.MainViewModel NewMarketReceiver() => (CrusaderDE.MainViewModel)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(CrusaderDE.MainViewModel));

        private sealed class MarketSelectionFixture
        {
            internal readonly MarketSelectionBroker Broker;
            internal CrusaderDE.MainViewModel Receiver = NewMarketReceiver();
            internal object World = new object(), Hud = new object();
            internal bool UnityThread = true;
            internal int Player = 1;
            internal int Reads;
            internal MarketSelectionFrame Frame;
            private readonly InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs> guiChecks =
                new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();

            internal MarketSelectionFixture()
            {
                Frame = CreateFrame(0, 6, 90);
                Broker = new MarketSelectionBroker(() => UnityThread, Read);
                TestAssert.IsTrue(guiChecks.TryRegister("test", "gui", null, Broker.AfterGuiChecks, out _, isActive: Broker.HasPendingDemand));
            }

            private bool Read(CrusaderDE.MainViewModel receiver, out MarketSelectionFrame frame)
            {
                Reads++;
                frame = Frame;
                return ReferenceEquals(Receiver, receiver);
            }

            internal MarketSelectionRegistration Register(string owner, Func<MarketSelectionTrade, bool> submit)
            {
                TestAssert.IsTrue(Broker.TryRegister(owner, "good", submit, out var registration, out _));
                return registration;
            }

            internal InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs> CreateNavigationEvents()
            {
                var events = new InterceptionEvent<PresentationPreEventArgs, PresentationPostEventArgs>();
                TestAssert.IsTrue(events.TryRegister("test", "navigation", Broker.BeforeNavigation, Broker.AfterNavigation,
                    out _, isActive: Broker.HasDemand));
                return events;
            }

            internal MarketSelectionFrame CreateFrame(int good, int slot, uint globalId) =>
                new MarketSelectionFrame(World, Hud, Player, good, slot, globalId);

            internal void Observe(int good, int slot, uint globalId)
            {
                Frame = CreateFrame(good, slot, globalId);
                GuiCheck();
            }

            internal void GuiCheck() => PresentationEvents.Execute(guiChecks,
                new PresentationPreEventArgs(PresentationOperation.GuiChecks, null, null), _ => { });
        }


        [TestMethod]
        public void InstalledManagedTargetsAndFullRecruitmentMaterialIlContractAreValid()
        {
            MethodInfo gui = typeof(FatControler).GetMethod("NoesisGUIUpdateChecksInGame", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsNotNull(gui);
            RecruitmentMaterialUiIlContract.Validate(gui);
            foreach (string name in new[] { "ButtonEnterCreateTroop", "ButtonLeaveCreateTroop", "ButtonTroopPanelMouseEnter", "ButtonTroopPanelMouseLeave", "ButtonUnitRechargeRock",
                "ButtonNewTradeGoodsType", "ButtonCycleTradeGoodsType", "ButtonBuySell", "ButtonNewTradeType", "ButtonExtendedFeaturesFunction" })
            {
                var method = typeof(CrusaderDE.MainViewModel).GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(object) }, null);
                Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsNotNull(method, name); Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual(typeof(void), method.ReturnType);
            }
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsNotNull(typeof(EngineInterface).GetMethod("GameAction", new[] { typeof(Enums.GameActionCommand), typeof(int), typeof(int), typeof(int) }));
            Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsNotNull(typeof(CrusaderDE.HUD_Main).GetMethod("UpdateRollover", Type.EmptyTypes));
        }
    }
}
