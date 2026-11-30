using System.Collections.Generic;
using APIShared;
using APIShared.Buildings;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using Cell = APIShared.Buildings.ConstructionCostModifierTable.Cell;

namespace APISharedTests
{
    [TestClass]
    public sealed class ConstructionCostRegistrationTests
    {
        private static readonly ConstructionCostTarget Target = ConstructionCostTarget.FromStructure(eStructs.STRUCT_GATE_WOOD);
        private static readonly Cell Wood = new Cell(Target, eGoods.STORED_WOOD_PLANKS);

        [TestMethod]
        public void OrderedEnabledOwnersDetermineTheFixedCost()
        {
            var first = Handle("a", "first", 0, 10);
            var second = Handle("a", "second", 0, 20);
            var lastOwner = Handle("b", "first", 0, 30);
            var priority = Handle("a", "first", 1, 0);
            var registrations = new List<ConstructionCostModifierHandle> { priority, lastOwner, second, first };
            registrations.Sort(ConstructionCostModifiers.Compare);
            Assert.AreEqual(0, ConstructionCostModifiers.Compose(registrations)[Wood]);
            priority.Enabled = false;
            Assert.AreEqual(30, ConstructionCostModifiers.Compose(registrations)[Wood]);
            lastOwner.Enabled = false;
            Assert.AreEqual(20, ConstructionCostModifiers.Compose(registrations)[Wood]);
            first.Enabled = false;
            Assert.AreEqual(20, ConstructionCostModifiers.Compose(registrations)[Wood]);
            second.Enabled = false;
            Assert.AreEqual(0, ConstructionCostModifiers.Compose(registrations).Count);
        }

        [TestMethod]
        public void SelectionCopiesSupportedCostsAndRejectsInvalidInputs()
        {
            var selection = new Dictionary<eGoods, int> { [eGoods.STORED_WOOD_PLANKS] = 0 };
            var source = new Dictionary<ConstructionCostTarget, IReadOnlyDictionary<eGoods, int>> { [Target] = selection };
            Assert.IsTrue(ConstructionCostModifiers.TryBuildSelection(source, _ => true, out var costs, out _));
            selection[eGoods.STORED_WOOD_PLANKS] = -1;
            Assert.AreEqual(0, costs[Wood]);
            Assert.IsFalse(ConstructionCostModifiers.TryBuildSelection(source, _ => true, out _, out _));
            selection.Clear();
            selection[eGoods.STORED_WOOD_PLANKS] = 1;
            Assert.IsFalse(ConstructionCostModifiers.TryBuildSelection(source, _ => false, out _, out _));
            selection[eGoods.STORED_FOOD_BREAD] = 20;
            Assert.IsFalse(ConstructionCostModifiers.TryBuildSelection(source, _ => true, out _, out _));
            Assert.IsTrue(ConstructionCostModifiers.TryBuildSelection(null, _ => false, out var empty, out _));
            Assert.AreEqual(0, empty.Count);
        }

        [TestMethod]
        public void RetiringAtTheReplacementBoundaryStillRestoresThePreviousCost()
        {
            int liveCost = 30;
            var table = ClaimCost(() => liveCost, value => liveCost = value);
            var lifecycle = StartMission();
            lifecycle.Register("fixture", "restore", note =>
            {
                if (note.Kind == MissionLifecycleKind.End) Retire(table, lifecycle, note);
            });

            lifecycle.Begin(NewMission());

            Assert.AreEqual(30, liveCost);
            Assert.IsFalse(table.HasOwnedCells);
        }

        [TestMethod]
        public void RetiringAnOldMissionCannotRewriteTheSameValueInAReentrantReplacement()
        {
            int liveCost = 30;
            var table = ClaimCost(() => liveCost, value => liveCost = value);
            var lifecycle = StartMission();
            lifecycle.Register("fixture", "load-first", note =>
            {
                if (note.Kind != MissionLifecycleKind.End) return;
                long replacement = lifecycle.Context.SessionId;
                lifecycle.BeginNativeLoad(replacement);
                liveCost = 20;
                lifecycle.CompleteNativeLoad(replacement, true);
            });
            lifecycle.Register("fixture", "restore-late", note =>
            {
                if (note.Kind == MissionLifecycleKind.End) Retire(table, lifecycle, note);
            });

            lifecycle.Begin(NewMission());

            Assert.AreEqual(20, liveCost, "The replacement has the same price as the retired override.");
            Assert.IsFalse(table.HasOwnedCells);
        }

        [TestMethod]
        public void DeferredRetirementCannotUseTheNextAttemptsEmptyWorld()
        {
            int liveCost = 30;
            var table = ClaimCost(() => liveCost, value => liveCost = value);
            var lifecycle = StartMission();
            MissionLifecycleNotification deferred = null;
            long first = lifecycle.Context.SessionId;
            lifecycle.Register("fixture", "capture", note =>
            {
                if (note.Kind == MissionLifecycleKind.End && note.Context.SessionId == first) deferred = note;
            });
            lifecycle.End(MissionEndReason.Unloaded);
            lifecycle.Begin(NewMission());
            lifecycle.End(MissionEndReason.Failed);
            Assert.IsNull(lifecycle.Context);
            Assert.IsNull(lifecycle.NativeClock);
            Assert.IsNotNull(deferred);

            Retire(table, lifecycle, deferred);

            Assert.AreEqual(20, liveCost, "A later empty-world boundary cannot authorize the old restore.");
            Assert.IsFalse(table.HasOwnedCells);
        }

        [TestMethod]
        public void RetiringCannotRestoreAfterAnUntrackedReentrantLoad()
        {
            int liveCost = 30;
            var table = ClaimCost(() => liveCost, value => liveCost = value);
            var lifecycle = StartMission();
            lifecycle.Register("fixture", "untracked-load-first", note =>
            {
                if (note.Kind != MissionLifecycleKind.End) return;
                // The outer managed operation's attempt ID is not yet assigned during this End.
                using (lifecycle.EnterNativeLoadWrapper())
                {
                    lifecycle.BeginNativeLoad(0);
                    liveCost = 20;
                    lifecycle.CompleteNativeLoad(0, true);
                }
            });
            lifecycle.Register("fixture", "restore-late", note =>
            {
                if (note.Kind != MissionLifecycleKind.End) return;
                Assert.AreSame(note.ReplacementContext, lifecycle.Context);
                Assert.IsNull(lifecycle.NativeClock);
                Retire(table, lifecycle, note);
            });

            lifecycle.Begin(NewMission());

            Assert.AreEqual(20, liveCost, "An untracked load can reset costs without publishing a new world.");
            Assert.IsFalse(table.HasOwnedCells);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void EndPublishedInsideARunningWrapperCannotAuthorizeRestoration(bool deliverAfterExit)
        {
            int liveCost = 30;
            var table = ClaimCost(() => liveCost, value => liveCost = value);
            var lifecycle = StartMission();
            MissionLifecycleNotification end = null;
            lifecycle.Register("fixture", "capture", note =>
            {
                if (note.Kind == MissionLifecycleKind.End) end = note;
            });

            using (lifecycle.EnterNativeLoadWrapper())
            {
                using (lifecycle.EnterNativeLoadWrapper())
                    lifecycle.End(MissionEndReason.Unloaded);
                Assert.IsNotNull(end);
                Assert.IsNull(lifecycle.IdleNativeLoadBoundary, "An outer wrapper remains active.");
                if (!deliverAfterExit) Retire(table, lifecycle, end);
            }
            if (deliverAfterExit) Retire(table, lifecycle, end);

            Assert.IsNotNull(lifecycle.IdleNativeLoadBoundary);
            Assert.AreEqual(20, liveCost, "An End captured during a load was never at a restore boundary.");
            Assert.IsFalse(table.HasOwnedCells);
        }

        private static MissionLifecycleState StartMission()
        {
            var lifecycle = new MissionLifecycleState(error => Assert.Fail(error.ToString()));
            var context = NewMission();
            long id = lifecycle.Begin(context);
            lifecycle.BeginNativeLoad(id);
            lifecycle.CompleteNativeLoad(id, true);
            lifecycle.Ready(id, context);
            return lifecycle;
        }

        private static MissionContext NewMission() => new MissionContext(0, MissionStartKind.NewGame, default, null, null, false);

        private static ConstructionCostModifierTable ClaimCost(System.Func<int> read, System.Action<int> write)
        {
            var table = new ConstructionCostModifierTable(_ => (read(), read()),
                (_, native, visual) =>
                {
                    Assert.AreEqual(native, visual);
                    write(native.Value);
                });
            table.Reconcile(new Dictionary<Cell, int> { [Wood] = 20 }, error => Assert.Fail(error.ToString()));
            Assert.IsTrue(table.HasOwnedCells);
            return table;
        }

        private static void Retire(ConstructionCostModifierTable table, MissionLifecycleState lifecycle,
            MissionLifecycleNotification note) => ConstructionCostModifiers.RetireTable(table, note, lifecycle.Context,
            lifecycle.NativeClock, lifecycle.LastAttemptId, lifecycle.IdleNativeLoadBoundary,
            error => Assert.Fail(error.ToString()));

        private static ConstructionCostModifierHandle Handle(string owner, string id, int order, int cost) =>
            new ConstructionCostModifierHandle(owner, id, order) { Enabled = true, Costs = { [Wood] = cost } };
    }
}
