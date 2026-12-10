using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Buildings.Variants;
using MessagePack;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    // Contracts of the building-variant registry that saves, peers and AI castles depend on. The production ledger, plan
    // reader and plan translation run on a dictionary of buildings and on unmanaged plan data instead of the game.
    [TestClass]
    public sealed unsafe class BuildingVariantTests
    {
        private const int Inn = (int)eStructs.STRUCT_INN, Brewery = (int)eStructs.STRUCT_BREWERS_WORKSHOP;
        private const int BrewerMapper = 76, InnMapper = 92, OwnMapper = 172;

        private readonly Dictionary<int, BuildingVariantLive> world = new Dictionary<int, BuildingVariantLive>();
        private BuildingVariantLedger ledger;

        [TestInitialize]
        public void Start() => ledger = NewLedger();

        private BuildingVariantLedger NewLedger() =>
            new BuildingVariantLedger(id => world.TryGetValue(id, out BuildingVariantLive building) ? building : (BuildingVariantLive?)null);

        private static BuildingVariant Variant(string owner, string id, int type, Func<bool> enabled = null, BuildingVariantAcceptance accepts = null) =>
            new BuildingVariant(new BuildingVariantRegistration(owner, id, (eStructs)type) { IsEnabled = enabled, Accepts = accepts });

        private static BuildingVariant Register(BuildingVariantLedger target, string owner, string id, int type)
        {
            BuildingVariant variant = Variant(owner, id, type);
            Assert.IsTrue(target.TryAddVariant(variant));
            return variant;
        }

        private static BuildingVariantMarkStatus Mark(BuildingVariantLedger target, BuildingVariant variant, int id, uint globalId) =>
            target.TryMark(variant, id, globalId, BuildingVariantOrigin.Simulation, out _).Status;

        // ---- identity

        [TestMethod]
        public void VariantsOfSeveralModsCoexistOnOneNativeType()
        {
            BuildingVariant bazaar = Register(ledger, "mod.a", "bazaar", Inn);
            BuildingVariant tavern = Register(ledger, "mod.a", "tavern", Inn);
            BuildingVariant sameId = Register(ledger, "mod.b", "bazaar", Inn);
            Assert.IsFalse(ledger.TryAddVariant(Variant("mod.a", "bazaar", Brewery)), "the key alone identifies a variant");
            for (int id = 1; id <= 4; id++) world[id] = new BuildingVariantLive((uint)(100 + id), Inn, 1);

            Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, bazaar, 1, 101));
            Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, tavern, 2, 102));
            Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, sameId, 3, 103));

            BuildingVariantView view = ledger.CreateView();
            Assert.IsTrue(view.TryGet(1, 101, out BuildingVariantMark first) && ReferenceEquals(first.Variant, bazaar));
            Assert.IsTrue(view.TryGet(2, 102, out BuildingVariantMark second) && ReferenceEquals(second.Variant, tavern));
            Assert.IsTrue(view.TryGet(3, 103, out BuildingVariantMark third) && ReferenceEquals(third.Variant, sameId));
            Assert.IsFalse(view.TryGet(4, 104, out _), "an ordinary inn stays ordinary");
            Assert.IsFalse(view.TryGet(1, 999, out _), "another building on the same ID is not marked");
            Assert.IsFalse(view.TryGet(-1, 101, out _) || view.TryGet(int.MaxValue, 101, out _));
        }

        [TestMethod]
        public void CompetingClaimKeepsTheValidMarkForEitherRegistrationOrder()
        {
            world[5] = new BuildingVariantLive(50, Inn, 2);
            foreach (bool reversed in new[] { false, true })
            {
                BuildingVariantLedger target = NewLedger();
                BuildingVariant[] both = { Variant("mod.a", "x", Inn), Variant("mod.b", "y", Inn) };
                foreach (BuildingVariant variant in reversed ? Enumerable.Reverse(both) : both) Assert.IsTrue(target.TryAddVariant(variant));
                Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(target, both[1], 5, 50));
                BuildingVariantMarkResult refused = target.TryMark(both[0], 5, 50, BuildingVariantOrigin.Simulation, out BuildingVariantMark? ended);
                Assert.AreEqual(BuildingVariantMarkStatus.Conflict, refused.Status);
                Assert.AreEqual("mod.b/y", refused.Detail);
                Assert.IsNull(ended);
                Assert.IsTrue(target.CreateView().TryGet(5, 50, out BuildingVariantMark mark) && ReferenceEquals(mark.Variant, both[1]));
                Assert.AreEqual(BuildingVariantMarkStatus.AlreadyMarked, Mark(target, both[1], 5, 50));
            }
        }

        [TestMethod]
        public void ReplacedBuildingEndsTheOldMark()
        {
            BuildingVariant first = Register(ledger, "mod.a", "x", Inn), second = Register(ledger, "mod.b", "y", Inn);
            world[5] = new BuildingVariantLive(50, Inn, 2);
            Mark(ledger, first, 5, 50);
            world[5] = new BuildingVariantLive(51, Inn, 2);
            Assert.AreEqual(BuildingVariantMarkStatus.NotFound, Mark(ledger, second, 5, 50));
            BuildingVariantMarkResult result = ledger.TryMark(second, 5, 51, BuildingVariantOrigin.Simulation, out BuildingVariantMark? ended);
            Assert.AreEqual(BuildingVariantMarkStatus.Marked, result.Status, "a claim on a building that is gone blocks nothing");
            Assert.AreEqual(50u, ended.Value.GlobalId);
            Assert.IsFalse(ledger.EndIfReplaced(5, 51, out _));
            Assert.IsTrue(ledger.EndIfReplaced(5, 52, out ended) && ended.Value.GlobalId == 51);
            Mark(ledger, second, 5, 51);
            Assert.IsFalse(ledger.EndRemoved(5, 50, out _), "a late removal of the earlier building changes nothing");
            Assert.IsTrue(ledger.EndRemoved(5, 51, out _));
            Assert.AreEqual(0, ledger.CreateView().Marks.Count);
        }

        [TestMethod]
        public void RefusedMarksChangeNothing()
        {
            bool enabled = false;
            BuildingVariantCandidate seen = default;
            BuildingVariant variant = Variant("mod.a", "x", Inn, () => enabled, (BuildingVariantCandidate candidate, out string reason) =>
            { seen = candidate; reason = "no grass"; return candidate.TileX == 7; });
            Assert.IsTrue(ledger.TryAddVariant(variant));
            world[1] = new BuildingVariantLive(11, Inn, 3, x: 6, y: 9);
            world[2] = new BuildingVariantLive(12, Brewery, 3);
            Assert.AreEqual(BuildingVariantMarkStatus.Disabled, Mark(ledger, variant, 1, 11));
            enabled = true;
            BuildingVariantMarkResult refused = ledger.TryMark(variant, 1, 11, BuildingVariantOrigin.Player, out _);
            Assert.AreEqual("Refused: no grass", refused.ToString());
            Assert.AreEqual(3, seen.OwnerPlayerId);
            Assert.AreEqual(BuildingVariantOrigin.Player, seen.Origin);
            Assert.AreEqual(BuildingVariantMarkStatus.WrongType, Mark(ledger, variant, 2, 12));
            Assert.AreEqual(BuildingVariantMarkStatus.NotFound, Mark(ledger, variant, 3, 13));
            Assert.AreEqual(0, ledger.MarkCount);
        }

        [TestMethod]
        public void OnlyTheHolderChangesItsMark()
        {
            BuildingVariant holder = Register(ledger, "mod.a", "x", Inn), other = Register(ledger, "mod.b", "y", Inn);
            world[1] = new BuildingVariantLive(11, Inn, 3);
            Mark(ledger, holder, 1, 11);
            Assert.IsFalse(ledger.TrySetValue(other, 1, 11, 5, out _) || ledger.TryUnmark(other, 1, 11, out _) || ledger.TryUnmark(holder, 1, 12, out _));
            Assert.IsTrue(ledger.TrySetValue(holder, 1, 11, uint.MaxValue, out bool changed) && changed);
            Assert.IsTrue(ledger.TrySetValue(holder, 1, 11, uint.MaxValue, out changed) && !changed);
            Assert.AreEqual(uint.MaxValue, ledger.CreateView().Marks.Single().Value);
            Assert.IsTrue(ledger.TryUnmark(holder, 1, 11, out BuildingVariantMark? ended) && ended.Value.Value == uint.MaxValue);
        }

        // ---- saving

        [TestMethod]
        public void AbsentModsMarksSleepAndReturn()
        {
            BuildingVariant candle = Register(ledger, "mod.candles", "maker", Brewery), bazaar = Register(ledger, "mod.core", "bazaar", Inn);
            world[3] = new BuildingVariantLive(30, Brewery, 1);
            world[4] = new BuildingVariantLive(40, Inn, 1);
            world[9] = new BuildingVariantLive(90, Brewery, 1);
            Mark(ledger, candle, 3, 30); Mark(ledger, bazaar, 4, 40); Mark(ledger, candle, 9, 90);
            ledger.TrySetValue(candle, 3, 30, 77, out _);
            ledger.AddPlan(new BuildingVariantPlanEntry(2, 14, candle.Identity, Brewery));

            // Played without mod.candles; another mod wants one of its buildings, and one is demolished meanwhile.
            BuildingVariantLedger without = Reload(ledger, out int dropped);
            BuildingVariant greedy = Register(without, "mod.greedy", "pub", Brewery);
            Assert.AreEqual(0, dropped);
            Assert.AreEqual(3, without.MarkCount);
            Assert.AreEqual(0, without.CreateView().Marks.Count, "dormant marks are not shown");
            BuildingVariantMarkResult refused = without.TryMark(greedy, 3, 30, BuildingVariantOrigin.Simulation, out _);
            Assert.AreEqual(BuildingVariantMarkStatus.Conflict, refused.Status, "a dormant mark still holds its building");
            world.Remove(9);

            BuildingVariantLedger back = NewLedger();
            BuildingVariant candleAgain = Register(back, "mod.candles", "maker", Brewery);
            Assert.AreEqual(0, Restore(without, back), "the demolished building's mark was not saved again");
            BuildingVariantMark mark = back.CreateView().Marks.Single();
            Assert.AreSame(candleAgain, mark.Variant);
            Assert.AreEqual(3, mark.BuildingId);
            Assert.AreEqual(77u, mark.Value);
            Assert.IsTrue(back.TryGetPlan(2, 14, out List<BuildingVariantPlanEntry> plan) && plan.Single().Key.Equals(candleAgain.Identity));
        }

        [TestMethod]
        public void RestoreChecksEachBuilding()
        {
            BuildingVariant inn = Register(ledger, "mod.a", "x", Inn);
            for (int id = 1; id <= 4; id++) { world[id] = new BuildingVariantLive((uint)(10 + id), Inn, 1); Mark(ledger, inn, id, (uint)(10 + id)); }
            byte[] saved = ledger.EncodeMarks();
            world[1] = new BuildingVariantLive(99, Inn, 1);       // another building
            world[2] = new BuildingVariantLive(12, Brewery, 1);   // another type
            world.Remove(3);                                      // gone
            BuildingVariantLedger next = NewLedger();
            Register(next, "mod.a", "x", Inn);
            Assert.IsTrue(BuildingVariantLedger.TryDecode(saved, null, out BuildingVariantLedger.Record record));
            Assert.AreEqual(3, next.Restore(record));
            Assert.AreEqual(4, next.CreateView().Marks.Single().BuildingId);

            // The mod now builds the variant on another native type.
            BuildingVariantLedger changed = NewLedger();
            Register(changed, "mod.a", "x", Brewery);
            Assert.AreEqual(4, changed.Restore(record));
        }

        [TestMethod]
        public void EqualStateGivesEqualBytesOnEveryPeer()
        {
            world[1] = new BuildingVariantLive(11, Inn, 1);
            world[2] = new BuildingVariantLive(12, Inn, 2);
            BuildingVariantLedger other = NewLedger();
            BuildingVariant a1 = Register(ledger, "mod.a", "x", Inn), b1 = Register(ledger, "mod.b", "y", Inn);
            BuildingVariant b2 = Register(other, "mod.b", "y", Inn), a2 = Register(other, "mod.a", "x", Inn);
            Mark(ledger, a1, 1, 11); Mark(ledger, b1, 2, 12);
            Mark(other, b2, 2, 12); Mark(other, a2, 1, 11);
            ledger.AddPlan(new BuildingVariantPlanEntry(1, 3, a1.Identity, Inn));
            ledger.AddPlan(new BuildingVariantPlanEntry(1, 3, b1.Identity, Inn, true));
            other.AddPlan(new BuildingVariantPlanEntry(1, 3, b1.Identity, Inn, true));
            other.AddPlan(new BuildingVariantPlanEntry(1, 3, a1.Identity, Inn));
            CollectionAssert.AreEqual(ledger.EncodeMarks(), other.EncodeMarks());
            CollectionAssert.AreEqual(ledger.EncodePlans(), other.EncodePlans());

            // A client which was repaired from the host's record ends with the host's state.
            BuildingVariantLedger repaired = other.CreateSuccessor();
            other.TryUnmark(a2, 1, 11, out _);
            Assert.AreEqual(0, Restore(ledger, repaired));
            CollectionAssert.AreEqual(ledger.EncodeMarks(), repaired.EncodeMarks());
            CollectionAssert.AreEqual(ledger.EncodePlans(), repaired.EncodePlans());
            Assert.AreEqual(2, repaired.CreateView().Marks.Count, "the repaired ledger knows the registered variants");
        }

        [TestMethod]
        public void DamagedRecordsAreRefusedWhole()
        {
            BuildingVariant inn = Register(ledger, "mod.a", "x", Inn);
            world[1] = new BuildingVariantLive(11, Inn, 1);
            Mark(ledger, inn, 1, 11);
            ledger.AddPlan(new BuildingVariantPlanEntry(1, 3, inn.Identity, Inn));
            byte[] marks = ledger.EncodeMarks(), plans = ledger.EncodePlans();
            Assert.IsTrue(BuildingVariantLedger.TryDecode(null, null, out _), "a record without entries is empty");
            Assert.IsTrue(BuildingVariantLedger.TryDecode(marks, plans, out _));
            for (int length = 0; length < marks.Length; length++)
                Assert.IsFalse(BuildingVariantLedger.TryDecode(marks.Take(length).ToArray(), plans, out _), "marks cut at " + length);
            for (int length = 0; length < plans.Length; length++)
                Assert.IsFalse(BuildingVariantLedger.TryDecode(marks, plans.Take(length).ToArray(), out _), "plans cut at " + length);
            Assert.IsFalse(BuildingVariantLedger.TryDecode(marks.Concat(new byte[1]).ToArray(), plans, out _));
            byte[] huge = (byte[])marks.Clone();
            huge[3] = 0x7F;
            Assert.IsFalse(BuildingVariantLedger.TryDecode(huge, plans, out _), "an absurd count");
        }

        private BuildingVariantLedger Reload(BuildingVariantLedger from, out int dropped)
        {
            BuildingVariantLedger next = NewLedger();
            dropped = Restore(from, next);
            return next;
        }

        private static int Restore(BuildingVariantLedger from, BuildingVariantLedger to)
        {
            Assert.IsTrue(BuildingVariantLedger.TryDecode(from.EncodeMarks(), from.EncodePlans(), out BuildingVariantLedger.Record record));
            return to.Restore(record);
        }

        // ---- request packet

        [TestMethod]
        public void RequestNamesTheVariantByItsKey()
        {
            var packet = new BuildingVariantPacket(new BuildingVariantKey("mod.a", "x"), 17, 1234);
            BuildingVariantPacket copy = MessagePackSerializer.Deserialize<BuildingVariantPacket>(MessagePackSerializer.Serialize(packet));
            Assert.AreEqual(packet.Key, copy.Key);
            Assert.AreEqual(17, copy.BuildingId);
            Assert.AreEqual(1234u, copy.GlobalId);
            Assert.ThrowsExactly<MessagePackSerializationException>(() => MessagePackSerializer.Serialize(
                new BuildingVariantPacket(new BuildingVariantKey("mod.a", ""), 17, 1234)));
            Assert.ThrowsExactly<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<BuildingVariantPacket>(MessagePackSerializer.Serialize(new object[] { 2, "mod.a", "x", 17, 1234u })));
        }

        // ---- AI castle plans

        private sealed class PlanMemory : IDisposable
        {
            private readonly List<IntPtr> blocks = new List<IntPtr>();
            internal readonly ulong[] Pointers = new ulong[BuildingVariantPlanTranslation.Banks * BuildingVariantPlanTranslation.PlansPerBank];
            internal short* Add(int bank, int layout, params short[] data)
            {
                IntPtr block = Marshal.AllocHGlobal(data.Length * sizeof(short));
                blocks.Add(block);
                Marshal.Copy(data, 0, block, data.Length);
                Pointers[bank * BuildingVariantPlanTranslation.PlansPerBank + layout] = (ulong)block;
                return (short*)block;
            }
            public void Dispose() { foreach (IntPtr block in blocks) Marshal.FreeHGlobal(block); }
        }

        // delay, two pauses, four steps: a wall of three cells, our own number, an ordinary inn, our number with one counted cell
        private static readonly short[] Plan = { 100, 2, 5, 9, 4, -25, 3, 1, 2, 3, OwnMapper, 700, InnMapper, 800, -OwnMapper, 1, 900 };
        private const int OwnAt = 10, CountedOwnAt = 14;

        [TestMethod]
        public void PlanIsReadInFrameOrder()
        {
            using (var memory = new PlanMemory())
            {
                Assert.IsTrue(BuildingVariantPlanData.TryRead(memory.Add(0, 0, Plan), out BuildingVariantPlanData data));
                CollectionAssert.AreEqual(new[] { 0, 25, OwnMapper, InnMapper, OwnMapper, 0 }, Enumerable.Range(0, 6).Select(data.GetMapper).ToArray());
                Assert.IsFalse(BuildingVariantPlanData.TryRead(memory.Add(0, 1, 100, 51), out _), "too many pauses");
                Assert.IsFalse(BuildingVariantPlanData.TryRead(memory.Add(0, 2, 100, 0, 0), out _), "no steps");
                Assert.IsFalse(BuildingVariantPlanData.TryRead(null, out _));
            }
        }

        [TestMethod]
        public void GameSeesNativeMappersOnlyDuringTheStart()
        {
            BuildingVariant candle = Register(ledger, "mod.candles", "maker", Brewery), tavern = Register(ledger, "mod.core", "tavern", Inn);
            using (var memory = new PlanMemory())
            {
                short* plan = memory.Add(1, 0, Plan), replaced = memory.Add(1, 1, Plan);
                var translation = new BuildingVariantPlanTranslation();
                var seen = new List<string>();
                BuildingVariantPlan kept = null;
                BuildingVariantPlanner planner = offered =>
                {
                    kept = offered;
                    seen.Add(offered.PlayerId + "/" + offered.LayoutIndex);
                    for (int step = 1; step <= offered.StepCount; step++)
                    {
                        if (offered.GetMapper(step) == OwnMapper) Assert.IsTrue(offered.TryAssign(step, candle, (eMappers)BrewerMapper, out _));
                        if (offered.GetMapper(step) == InnMapper) Assert.IsTrue(offered.TryAssign(step, tavern, (eMappers)InnMapper, out _));
                    }
                };
                int failures = 0;
                BuildingVariantPlanner broken = _ => throw new InvalidOperationException();
                translation.Open(memory.Pointers, new[] { broken, planner }, (text, error) => failures++);
                CollectionAssert.AreEqual(new[] { "2/0", "2/1" }, seen);
                Assert.AreEqual(2, failures, "a failing planner does not stop the others");
                Assert.AreEqual(BrewerMapper, plan[OwnAt]);
                Assert.AreEqual(-BrewerMapper, plan[CountedOwnAt], "the cell-count sign is kept");
                Assert.IsTrue(translation.TryGet(2, 0, out BuildingVariantPlanAssignments assignments));
                Assert.AreEqual("2:maker,3:tavern,4:maker", string.Join(",", assignments.Items.Select(i => i.Step + ":" + i.Variant.VariantId)));
                Assert.IsFalse(translation.TryGet(1, 0, out _) || translation.TryGet(2, 2, out _) || translation.TryGet(0, 0, out _) || translation.TryGet(9, 0, out _));
                Assert.IsFalse(kept.TryAssign(1, candle, (eMappers)BrewerMapper, out _), "a kept plan cannot be changed later");

                // The game imported a new plan into the second slot meanwhile; the old block is not touched again.
                memory.Pointers[BuildingVariantPlanTranslation.PlansPerBank + 1] = (ulong)memory.Add(1, 1, Plan);
                translation.Close(memory.Pointers);
                Assert.AreEqual(OwnMapper, plan[OwnAt]);
                Assert.AreEqual(-OwnMapper, plan[CountedOwnAt]);
                Assert.AreEqual(BrewerMapper, replaced[OwnAt]);
                Assert.IsFalse(translation.IsOpen);
            }
        }

        [TestMethod]
        public void OneStepTakesSeveralFittingAssignmentsAndKeepsTheFirstClaim()
        {
            BuildingVariant keep = Register(ledger, "mod.a", "x", Inn), yard = Register(ledger, "mod.a", "yard", Brewery), rival = Register(ledger, "mod.b", "y", Inn);
            using (var memory = new PlanMemory())
            {
                Assert.IsTrue(BuildingVariantPlanData.TryRead(memory.Add(0, 0, Plan), out BuildingVariantPlanData data));
                var assignments = new BuildingVariantPlanAssignments();
                Assert.IsTrue(assignments.TryAdd(data, 3, keep, InnMapper, false, out _));
                Assert.IsTrue(assignments.TryAdd(data, 3, keep, InnMapper, false, out _), "repeating the same assignment is harmless");
                Assert.IsTrue(assignments.TryAdd(data, 3, yard, InnMapper, false, out _), "another building type of the same step");
                Assert.IsFalse(assignments.TryAdd(data, 3, rival, InnMapper, false, out string reason));
                StringAssert.Contains(reason, "mod.a/x");
                Assert.IsFalse(assignments.TryAdd(data, 3, rival, BrewerMapper, false, out _), "the step builds one native mapper");
                Assert.IsFalse(assignments.TryAdd(data, 1, keep, InnMapper, false, out _), "a wall step");
                Assert.IsFalse(assignments.TryAdd(data, 0, keep, InnMapper, false, out _) || assignments.TryAdd(data, 5, keep, InnMapper, false, out _) ||
                    assignments.TryAdd(data, 3, null, InnMapper, false, out _) || assignments.TryAdd(data, 3, keep, 0, false, out _));
                Assert.AreEqual(2, assignments.Items.Count);
            }
        }

        [TestMethod]
        public void CompoundStepResolvesEachAssignmentAlone()
        {
            const int barracks = 9, left = 56, right = 57, heavy = 58;
            BuildingVariantPlanMatch.Built At(int id, int type, int owner, int x, int y) =>
                new BuildingVariantPlanMatch.Built(id, new BuildingVariantLive((uint)id, type, owner, x, y));
            BuildingVariantPlanEntry Entry(int type, bool anywhere = false) =>
                new BuildingVariantPlanEntry(2, 7, new BuildingVariantKey("mod", "v"), type, anywhere);
            // Seen in the game: one step builds the barracks on the planned tile and three parade grounds around it, on
            // sides which depend on the castle's rotation.
            var built = new List<BuildingVariantPlanMatch.Built>
            { At(10, barracks, 2, 350, 457), At(11, right, 2, 355, 457), At(12, heavy, 2, 350, 462), At(13, left, 2, 355, 462) };
            Assert.AreEqual(0, BuildingVariantPlanMatch.Find(Entry(barracks), 350, 457, built));
            Assert.AreEqual(1, BuildingVariantPlanMatch.Find(Entry(right, true), 350, 457, built));
            Assert.AreEqual(3, BuildingVariantPlanMatch.Find(Entry(left, true), 350, 457, built));
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(left), 350, 457, built), "no parade ground on that tile");
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(Inn, true), 350, 457, built), "another type");
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(barracks), 350, 457, new List<BuildingVariantPlanMatch.Built>()), "rejected placement");
            built[1] = At(11, right, 3, 355, 457);
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(right, true), 350, 457, built), "another player's building");
            built[1] = At(11, heavy, 2, 355, 457);
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(heavy, true), 350, 457, built), "ambiguous");
            Assert.AreEqual(3, BuildingVariantPlanMatch.Find(Entry(left, true), 350, 457, built), "the ambiguity affects only its own assignment");
        }

        [TestMethod]
        public void ClickBelongsToTheBuildThatCoversItsTile()
        {
            // Placing a 5x5 inn with the mouse on 378,307 builds it from 376,305.
            Assert.IsTrue(BuildingVariantPlanMatch.Covers(376, 305, 5, 378, 307));
            Assert.IsTrue(BuildingVariantPlanMatch.Covers(376, 305, 5, 380, 309));
            Assert.IsFalse(BuildingVariantPlanMatch.Covers(376, 305, 5, 381, 307));
            Assert.IsFalse(BuildingVariantPlanMatch.Covers(376, 305, 5, 378, 304));
            Assert.IsTrue(BuildingVariantPlanMatch.Covers(7, 8, 0, 7, 8), "an unknown size is one tile");
        }

        [TestMethod]
        public void PlansBelongToOnePlayer()
        {
            BuildingVariant inn = Register(ledger, "mod.a", "x", Inn);
            ledger.AddPlan(new BuildingVariantPlanEntry(1, 3, inn.Identity, Inn));
            ledger.AddPlan(new BuildingVariantPlanEntry(2, 3, inn.Identity, Inn));
            ledger.ClearPlans(1);
            Assert.IsFalse(ledger.TryGetPlan(1, 3, out _));
            Assert.IsTrue(ledger.TryGetPlan(2, 3, out _));
            Assert.IsFalse(ledger.TryGetPlan(2, 4, out _));
            ledger.Clear();
            Assert.AreEqual(0, ledger.PlanStepCount);
        }

        // ---- hot path

        [TestMethod]
        public void ReadingAndUnassignedCastleStepsDoNotAllocate()
        {
            BuildingVariant inn = Register(ledger, "mod.a", "x", Inn);
            world[1] = new BuildingVariantLive(11, Inn, 1);
            Mark(ledger, inn, 1, 11);
            BuildingVariantView view = ledger.CreateView();
            bool any = false;
            void Read(int count)
            {
                for (int i = 0; i < count; i++) any ^= view.TryGet(i & 3, 11, out _) ^ ledger.TryGetPlan(1, i, out _);
            }
            Read(100);
            long before = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySizeOrZero();
            Read(100000);
            Assert.IsTrue(AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySizeOrZero() - before < 65536);
        }
    }

    internal static class AllocationMeter
    {
        internal static long MonitoringTotalAllocatedMemorySizeOrZero(this AppDomain domain)
        {
            if (!AppDomain.MonitoringIsEnabled) AppDomain.MonitoringIsEnabled = true;
            return domain.MonitoringTotalAllocatedMemorySize;
        }
    }
}
