using System;
using System.Linq;
using System.Collections.Generic;
using APIShared.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APISharedTests
{
    [TestClass]
    public sealed class AutomationSetupTests
    {
        [TestMethod]
        public void ExplicitPositionsReserveSlotsBeforeUnpinnedPlayersArePlaced()
        {
            var current = new[] { 0, 2, -10, -10, -10, -10, -10, -10 };
            var map = new[,] { { 1, 1 }, { 2, 2 }, { -1, -1 }, { 3, 3 },
                { -1, -1 }, { -1, -1 }, { -1, -1 }, { -1, -1 } };
            int[] result = SkirmishSetupRules.AssignStarts(current, map, new[] { 1, 3, 4 },
                new int?[] { null, 0, 3 });
            CollectionAssert.AreEqual(new[] { 2, 0, -10, 3, -10, -10, -10, -10 }, result);
            Assert.AreEqual(0, current[0], "Planning must leave the live setup untouched.");
            Assert.ThrowsExactly<InvalidOperationException>(() => SkirmishSetupRules.AssignStarts(
                current, map, new[] { 1, 3 }, new int?[] { 2, null }));
        }

        [TestMethod]
        public void StartPlanRejectsDuplicatePositionsAndAmbiguousRotation()
        {
            var opponent = new SkirmishAiSlot(AILords.SK_ABBOT)
            {
                Placement = new SkirmishSlotPlacement(startPosition: 0),
                AivRotationDegrees = 90,
                Aivs = new[] { new SkirmishAiv(1), new SkirmishAiv(2) }
            };
            var options = new SkirmishStartOptions("map", new[] { opponent })
            {
                Human = new SkirmishSlotPlacement(startPosition: 0)
            };
            Assert.ThrowsExactly<ArgumentException>(() => new SkirmishSetupPlan(options));
            var candidate = new[] { new SkirmishAiv(1) };
            opponent.Aivs = candidate;
            Assert.ThrowsExactly<ArgumentException>(() => new SkirmishSetupPlan(options));
            options.Human = new SkirmishSlotPlacement(startPosition: 1);
            var plan = new SkirmishSetupPlan(options);
            candidate[0] = new SkirmishAiv(2);
            opponent.AivRotationDegrees = 270;
            Assert.AreEqual(1, plan.Opponents[0].Aivs[0].Variant);
            Assert.AreEqual(90, plan.Opponents[0].Rotation);
        }

        [TestMethod]
        [DataRow(null, 0, 0)]
        [DataRow(null, 1, 1)]
        [DataRow(false, 1, 0)]
        [DataRow(true, 0, 1)]
        public void ExtremeTroopsPreservesTheStockDefaultOrVerifiesTheExactExplicitFlag(
            bool? requested, int lobbyFlag, int expected)
        {
            var options = new SkirmishStartOptions("map", new[] { new SkirmishAiSlot(AILords.SK_RAT) })
            {
                ExtremeTroops = requested
            };
            var plan = new SkirmishSetupPlan(options);
            options.ExtremeTroops = expected == 0;
            var setup = new EngineInterface.MultiplayerSetupData { extreme_troops = lobbyFlag };

            plan.ApplyRules(setup);
            Assert.AreEqual(expected, setup.extreme_troops);
            plan.VerifyRules(setup);

            // The normal BeforeLaunch callback may modify the same live setup before Verify.
            setup.extreme_troops = 1 - expected;
            if (requested.HasValue)
                Assert.ThrowsExactly<InvalidOperationException>(() => plan.VerifyRules(setup));
            else
                plan.VerifyRules(setup);
        }

        [TestMethod]
        public void FixedVariantAndRotationEncodeVanillasNativeSelectors()
        {
            Assert.AreEqual(0, -1 - SkirmishSetupRules.LobbyRotation(0, null));
            Assert.AreEqual(102, -1 - SkirmishSetupRules.LobbyRotation(2, 0));
            Assert.AreEqual(400, -1 - SkirmishSetupRules.LobbyRotation(0, 270));
            Assert.AreEqual(-1, -1 - SkirmishSetupRules.LobbyRotation(null, null));
        }

        [TestMethod]
        public void EveryAcceptedNativeLordMapsToItsVanillaLobbyType()
        {
            // The names/order are the actual audited Vanilla SkirmishAIAddClick
            // builtin cases 0..28; their native AILords equivalents are 1..29.
            var expected=new[]{AILords.SK_RAT,AILords.SK_SNAKE,AILords.SK_PIG,AILords.SK_WOLF,
                AILords.SK_SALADIN,AILords.SK_CALIPH,AILords.SK_SULTAN,AILords.SK_RICHARD,
                AILords.SK_FREDERICK,AILords.SK_PHILLIP,AILords.SK_WAZIR,AILords.SK_EMIR,
                AILords.SK_NIZAR,AILords.SK_SHERIFF,AILords.SK_MARSHAL,AILords.SK_ABBOT,
                AILords.SK_JEWEL,AILords.SK_SENTINEL,AILords.SK_NOMAD,AILords.SK_KAHIN,
                AILords.SK_CANARY,AILords.SK_TRADER,AILords.SK_SERGEANT,AILords.SK_LIONESS,
                AILords.SK_CROCODILE,AILords.SK_BALDWIN,AILords.SK_BULLSEYE,AILords.SK_DLC4A,AILords.SK_DLC4B};
            CollectionAssert.AreEqual(expected,Enum.GetValues(typeof(AILords)).Cast<AILords>()
                .Where(l=>l>AILords.SK_NULL && l<AILords.SK_X1).ToArray());
            for(int lobbyType=0;lobbyType<expected.Length;lobbyType++)
                Assert.AreEqual(lobbyType,AutomationRun.SkirmishLobbyLordType(expected[lobbyType]),expected[lobbyType].ToString());
        }
        [TestMethod]
        public void SentinelsCustomSlotsAndUndefinedLordsAreRejected()
        {
            foreach(var lord in new[]{AILords.SK_NULL,AILords.SK_X1,AILords.SK_X8,AILords.SK_TEMP,(AILords)uint.MaxValue})
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(()=>AutomationRun.SkirmishLobbyLordType(lord));
        }

        [TestMethod, DoNotParallelize]
        public void ManualFrameChecksReadinessAndIgnoresDuplicateReentrantAndRenderAdvances()
        {
            const System.Reflection.BindingFlags staticPrivate =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var active = typeof(AutomationClient).GetField("active", staticPrivate);
            var render = typeof(AutomationClient).GetMethod("Drive", staticPrivate);
            Assert.IsNull(active.GetValue(null));
            var trace = new List<string>();
            AutomationRun run = null;
            AutomationResult result = null;
            int cleanups = 0;
            bool nestedAccepted = false;
            bool callbackKeptSlot = false;
            IEnumerable<AutomationWait> Step()
            {
                try { trace.Add("step"); yield return AutomationWait.NextFrame; trace.Add("resume"); }
                finally { cleanups++; }
            }

            run = new AutomationRun(Guid.NewGuid(), new[]
            {
                new AutomationStep("manual", TimeSpan.FromMinutes(1), _ => Step())
            }, null, null, new BepInEx.Logging.ManualLogSource("AutomationManualFixture"), value =>
            {
                result = value;
                callbackKeptSlot = ReferenceEquals(run, active.GetValue(null));
            }, false, () =>
            {
                trace.Add("readiness");
                nestedAccepted |= run.AdvanceManualFrame(100);
            });

            try
            {
                active.SetValue(null, run);
                // UiWork can still have a captured callback from the previous render-driven run.
                render.Invoke(null, null);
                Assert.AreEqual(0, trace.Count);
                Assert.IsTrue(run.AdvanceManualFrame(0));
                Assert.IsTrue(run.AdvanceManualFrame(0));
                CollectionAssert.AreEqual(new[] { "readiness", "step" }, trace);
                Assert.IsTrue(nestedAccepted);
                Assert.IsTrue(run.AdvanceManualFrame(1));
                CollectionAssert.AreEqual(new[] { "readiness", "step", "readiness", "resume" }, trace);
                Assert.AreEqual(1, cleanups);
                Assert.IsFalse(run.AdvanceManualFrame(2));
                Assert.AreEqual(AutomationStatus.Passed, result.Status);
                Assert.IsTrue(callbackKeptSlot);
                Assert.IsNull(active.GetValue(null));
                var successor = new AutomationRun(Guid.NewGuid(), Array.Empty<AutomationStep>(), null, null, null, null, false);
                active.SetValue(null, successor);
                Assert.IsFalse(run.AdvanceManualFrame(3));
                Assert.AreSame(successor, active.GetValue(null));
                Assert.ThrowsExactly<InvalidOperationException>(() => successor.AdvanceManualFrame(3));
            }
            finally { active.SetValue(null, null); }
        }

        [TestMethod, DoNotParallelize]
        public void CancelledManualRunDisposesOnceOnItsNextFrame()
        {
            const System.Reflection.BindingFlags staticPrivate =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var active = typeof(AutomationClient).GetField("active", staticPrivate);
            var context = typeof(APIShared.Internal.UnityMainThreadDispatch).GetField("unityContext", staticPrivate);
            var thread = typeof(APIShared.Internal.UnityMainThreadDispatch).GetField("unityThreadId", staticPrivate);
            object oldContext = context.GetValue(null), oldThread = thread.GetValue(null);
            Assert.IsNull(active.GetValue(null));
            int cleanups = 0, readinessChecks = 0, reports = 0;
            AutomationStatus status = AutomationStatus.Passed;
            IEnumerable<AutomationWait> Step()
            {
                try { yield return AutomationWait.NextFrame; }
                finally { cleanups++; }
            }
            var run = new AutomationRun(Guid.NewGuid(), new[]
            {
                new AutomationStep("cancellable", TimeSpan.FromMinutes(1), _ => Step())
            }, null, null, new BepInEx.Logging.ManualLogSource("AutomationManualFixture"), result =>
            {
                reports++;
                status = result.Status;
            }, false, () => readinessChecks++);
            try
            {
                context.SetValue(null, new System.Threading.SynchronizationContext());
                thread.SetValue(null, System.Threading.Thread.CurrentThread.ManagedThreadId);
                active.SetValue(null, run);
                Assert.IsTrue(run.AdvanceManualFrame(4));
                run.Cancel();
                run.Cancel();
                Assert.IsTrue(run.AdvanceManualFrame(4));
                Assert.AreEqual(0, cleanups);
                Assert.IsFalse(run.AdvanceManualFrame(5));
                Assert.IsFalse(run.AdvanceManualFrame(6));
                Assert.AreEqual(1, cleanups);
                Assert.AreEqual(1, readinessChecks);
                Assert.AreEqual(1, reports);
                Assert.AreEqual(AutomationStatus.Cancelled, status);
            }
            finally
            {
                active.SetValue(null, null);
                thread.SetValue(null, oldThread);
                context.SetValue(null, oldContext);
            }
        }

        [TestMethod]
        public void PreparationRunsOnceBeforeValidationAndPlayUsesValidatedReceiver()
        {
            var trace=new List<string>();var ready=new object();int callbacks=0;
            AutomationRun.CommitSkirmishLaunch(()=>{callbacks++;trace.Add("prepare");},
                ()=>{trace.Add("validate");return ready;},
                receiver=>{Assert.AreSame(ready,receiver);trace.Add("play");});
            Assert.AreEqual(1,callbacks);
            CollectionAssert.AreEqual(new[]{"prepare","validate","play"},trace);
        }

        [TestMethod]
        public void ThrowingPreparationDoesNotValidateOrPlay()
        {
            int validations=0,plays=0;var failure=new InvalidOperationException("preparation");
            Assert.AreSame(failure,Assert.ThrowsExactly<InvalidOperationException>(()=>
                AutomationRun.CommitSkirmishLaunch<object>(()=>throw failure,
                    ()=>{validations++;return new object();},_=>plays++)));
            Assert.AreEqual(0,validations);Assert.AreEqual(0,plays);
        }

        [TestMethod]
        public void ChangedRoomOrMapIsRevalidatedAfterPreparationAndCannotLaunch()
        {
            foreach(bool changeRoom in new[]{true,false})
            {
                var original=new object();object current=original;string map="expected.map";int plays=0,checks=0;
                Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.CommitSkirmishLaunch(
                    ()=>{if(changeRoom)current=new object();else map="other.map";},
                    ()=>{checks++;if(!ReferenceEquals(current,original) || map!="expected.map")throw new InvalidOperationException();return current;},
                    _=>plays++));
                Assert.AreEqual(1,checks);Assert.AreEqual(0,plays);
            }
        }

        [TestMethod]
        public void NullPreparationRetainsValidationAndOrdinaryPlay()
        {
            var trace=new List<string>();
            AutomationRun.CommitSkirmishLaunch(null,()=>{trace.Add("validate");return 7;},
                receiver=>{Assert.AreEqual(7,receiver);trace.Add("play");});
            CollectionAssert.AreEqual(new[]{"validate","play"},trace);
        }

        [TestMethod]
        public void LegacyAndCallbackOverloadsRetainDeferredArgumentValidation()
        {
            // These iterators fail before their first game access. The existing
            // overload still accepts a third null without overload ambiguity.
            var run=(AutomationRun)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(AutomationRun));
            var old=run.StartSkirmish(null,new[]{AILords.SK_RAT},null);
            var added=run.StartSkirmish(null,new[]{AILords.SK_RAT},null,()=>Assert.Fail("Invalid arguments must not prepare"));
            using(var iterator=old.GetEnumerator())Assert.ThrowsExactly<ArgumentException>(()=>iterator.MoveNext());
            using(var iterator=added.GetEnumerator())Assert.ThrowsExactly<ArgumentException>(()=>iterator.MoveNext());
        }

        [TestMethod]
        public void SpectatorOverloadRetainsDeferredArgumentValidationInBothModes()
        {
            var run=(AutomationRun)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(AutomationRun));
            foreach(bool spectator in new[]{false,true})
            {
                var iterators=new[]{
                    run.StartSkirmish(null,new[]{AILords.SK_RAT},null,null,spectator),
                    run.StartSkirmish("map",new AILords[0],null,null,spectator),
                    run.StartSkirmish("map",new[]{AILords.SK_RAT},-1,null,spectator)};
                using(var iterator=iterators[0].GetEnumerator())Assert.ThrowsExactly<ArgumentException>(()=>iterator.MoveNext());
                using(var iterator=iterators[1].GetEnumerator())Assert.ThrowsExactly<ArgumentException>(()=>iterator.MoveNext());
                using(var iterator=iterators[2].GetEnumerator())Assert.ThrowsExactly<ArgumentOutOfRangeException>(()=>iterator.MoveNext());
            }
        }

        [TestMethod]
        public void SpectatorModeIsEnabledOnceAndTheSameLobbyMustAcceptIt()
        {
            var lobby=new object();int enables=0;
            Assert.AreSame(lobby,AutomationRun.EnterSpectatorMode(lobby,l=>{Assert.AreSame(lobby,l);enables++;},
                ()=>lobby,()=>{Assert.Fail("An accepted lobby needs no description.");return null;}));
            Assert.AreEqual(1,enables);
        }

        [TestMethod]
        public void RefusedOrReplacedSpectatorLobbyFailsWithTheGameState()
        {
            var lobby=new object();
            foreach(Func<object> accepted in new Func<object>[]{()=>null,()=>new object()})
            {
                int enables=0;
                var error=Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.EnterSpectatorMode(lobby,
                    _=>enables++,accepted,()=>"spectator flag=False, human rows=1"));
                StringAssert.Contains(error.Message,"refused spectator mode");
                StringAssert.Contains(error.Message,"human rows=1");
                Assert.AreEqual(1,enables,"The option is pressed exactly once; there is no retry.");
            }
        }

        [TestMethod]
        public void SpectatorStartRequiresASpectatorPlayState()
        {
            AutomationRun.RequireSpectatorStart(1);
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.RequireSpectatorStart(0)).Message,
                "without spectator mode");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.RequireSpectatorStart(null)).Message,
                "unavailable");
        }

        [TestMethod]
        public void SpectatorWaitsForAPopulatedHumanRowLikeVanillasSearch()
        {
            var humans=new HashSet<int>{3};
            Func<int,bool> isHuman=humans.Contains;
            Assert.IsFalse(AutomationRun.HasKickableHumanRow(new int?[8],isHuman),"Unpopulated rows kick nobody.");
            Assert.IsFalse(AutomationRun.HasKickableHumanRow(new int?[0],isHuman));
            Assert.IsFalse(AutomationRun.HasKickableHumanRow(new int?[]{1,2,null,0,9,-1,4,5},isHuman),"Only AI or invalid rows.");
            Assert.IsTrue(AutomationRun.HasKickableHumanRow(new int?[]{null,1,3},isHuman));
            Assert.IsFalse(AutomationRun.HasKickableHumanRow(new int?[]{1,2,4,5,6,7,8,2,3},isHuman),"Vanilla searches only the first eight rows.");
        }

        [TestMethod]
        public void FailingSpectatorOptionIsWrappedWithContextAndInnerException()
        {
            var inner=new NullReferenceException("rows");int accepts=0;
            var error=Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.EnterSpectatorMode(new object(),
                _=>throw inner,()=>{accepts++;return null;},()=>"spectator flag=False, human rows=1"));
            Assert.AreSame(inner,error.InnerException);
            StringAssert.Contains(error.Message,"EnableSpectatorMode");
            StringAssert.Contains(error.Message,"human rows=1");
            Assert.AreEqual(0,accepts,"A failed option is not treated as accepted.");
            var described=Assert.ThrowsExactly<InvalidOperationException>(()=>AutomationRun.EnterSpectatorMode(new object(),
                _=>throw inner,()=>null,()=>throw new InvalidCastException()));
            Assert.AreSame(inner,described.InnerException);
            StringAssert.Contains(described.Message,"state unavailable");
        }

        [TestMethod]
        public void MissingPeaceTimeNamesSpectatorModeOnlyInSpectatorRuns()
        {
            Assert.AreEqual("Peace time is not offered by this lobby.",AutomationRun.PeaceTimeNotOffered(false));
            StringAssert.Contains(AutomationRun.PeaceTimeNotOffered(true),"spectator mode may be the cause");
        }

        [TestMethod]
        public void InstalledLobbyExposesThePlayerRowsTheSpectatorWaitReads()
        {
            var field=typeof(CrusaderDE.FRONT_Multiplayer).GetField("playerRows",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
            Assert.AreEqual(typeof(CrusaderDE.FRONT_Multiplayer.PlayerRow[]),field?.FieldType);
            Assert.AreEqual(typeof(int),typeof(CrusaderDE.FRONT_Multiplayer.PlayerRow).GetField("playerID")?.FieldType);
        }
    }
}
