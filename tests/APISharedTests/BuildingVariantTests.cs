using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Buildings.Variants;
using APIShared.Savegames;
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
            ledger.AddPlan(new BuildingVariantPlanEntry(1, 3, b1.Identity, Inn, BuildingVariantPlanAnchor.Anywhere));
            other.AddPlan(new BuildingVariantPlanEntry(1, 3, b1.Identity, Inn, BuildingVariantPlanAnchor.Anywhere));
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

        // ---- limits of the saved record

        private static string Name(char first, int length) => first + new string('\u7AE0', length - 1);   // three UTF-8 bytes each

        // Serpens66's fixture: one variant with a 36-character owner and a 128-character CJK ID on 2,389 buildings.
        [TestMethod]
        public void ManyMarksOfOneVariantFitOneEntry()
        {
            BuildingVariant variant = Register(ledger, Guid.NewGuid().ToString(), Name('a', 128), Inn);
            for (int id = 1; id <= 2389; id++) { world[id] = new BuildingVariantLive((uint)id, Inn, 1); Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, variant, id, (uint)id)); }
            byte[] marks = ledger.EncodeMarks();
            Assert.IsTrue(marks.Length < 50000, marks.Length + " bytes");
            RoundTripThroughSaveRecord(ledger);
        }

        // The worst state the ledger accepts: every mark and plan slot used, with as many different keys as allowed, each
        // as long as allowed in the widest UTF-8 form.
        [TestMethod]
        public void EveryAcceptedStateIsSaveable()
        {
            int limit = VersionedSaveRecordCodec.MaximumEntryBytes, worstMarks = BuildingVariantLedger.WorstCaseMarkBytes, worstPlans = BuildingVariantLedger.WorstCasePlanBytes;
            Assert.IsTrue(worstMarks <= limit && worstPlans <= limit, worstMarks + " / " + worstPlans + " of " + limit);
            var variants = new List<BuildingVariant>();
            for (int k = 0; k < BuildingVariantLedger.MaximumKeys; k++)
                variants.Add(Register(ledger, Name((char)('A' + k % 26), 128), Name((char)('a' + k / 26), 127) + (char)('0' + k % 10), Inn));
            BuildingVariant extra = Register(ledger, Name('z', 128), Name('z', 128), Inn);
            for (int id = 1; id <= BuildingVariantLedger.MaximumEntries + 1; id++) world[id] = new BuildingVariantLive((uint)id, Inn, 1);
            for (int id = 1; id <= BuildingVariantLedger.MaximumEntries; id++)
                Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, variants[(id - 1) % variants.Count], id, (uint)id));
            Assert.AreEqual(BuildingVariantLedger.MaximumKeys, ledger.MarkKeyCount);
            BuildingVariantMarkResult full = ledger.TryMark(variants[0], BuildingVariantLedger.MaximumEntries + 1, BuildingVariantLedger.MaximumEntries + 1, BuildingVariantOrigin.Simulation, out _);
            Assert.AreEqual(BuildingVariantMarkStatus.Refused, full.Status, "no more marks");
            Assert.IsTrue(ledger.TryUnmark(variants[5], 6, 6, out _));
            BuildingVariantMarkResult newKey = ledger.TryMark(extra, 6, 6, BuildingVariantOrigin.Simulation, out _);
            Assert.AreEqual(BuildingVariantMarkStatus.Refused, newKey.Status, "no more different variants: " + newKey);
            Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, variants[7], 6, 6), "a known variant still fits");

            for (int n = 0; n < BuildingVariantLedger.MaximumEntries; n++)
                Assert.IsTrue(ledger.AddPlan(new BuildingVariantPlanEntry(1 + n % 8, 1 + n / 8 % 999, variants[n % variants.Count].Identity, Inn,
                    n % 3 == 0 ? BuildingVariantPlanAnchor.Anywhere : BuildingVariantPlanAnchor.Offset(-BuildingVariantPlanAnchor.MaximumOffset, n % 65))));
            Assert.IsFalse(ledger.AddPlan(new BuildingVariantPlanEntry(1, 1, variants[0].Identity, Inn)), "no more plan entries");

            byte[] marks = ledger.EncodeMarks(), plans = ledger.EncodePlans();
            Assert.IsTrue(marks.Length <= BuildingVariantLedger.WorstCaseMarkBytes && plans.Length <= BuildingVariantLedger.WorstCasePlanBytes,
                marks.Length + " / " + plans.Length + " bytes");
            RoundTripThroughSaveRecord(ledger);
        }

        [TestMethod]
        public void PlanEntriesBeyondTheSavedLimitsAreRefused()
        {
            var keys = Enumerable.Range(0, BuildingVariantLedger.MaximumKeys + 1).Select(k => new BuildingVariantKey("mod", "v" + k)).ToList();
            for (int k = 0; k < BuildingVariantLedger.MaximumKeys; k++) Assert.IsTrue(ledger.AddPlan(new BuildingVariantPlanEntry(1, 1 + k % 999, keys[k], Inn)));
            Assert.IsFalse(ledger.AddPlan(new BuildingVariantPlanEntry(1, 2, keys[BuildingVariantLedger.MaximumKeys], Inn)));
            ledger.ClearPlans(1);
            Assert.AreEqual(0, ledger.PlanCount);
            Assert.IsTrue(ledger.AddPlan(new BuildingVariantPlanEntry(1, 2, keys[BuildingVariantLedger.MaximumKeys], Inn)), "cleared plans free their keys");
            Assert.IsFalse(ledger.AddPlan(new BuildingVariantPlanEntry(0, 2, keys[0], Inn)) || ledger.AddPlan(new BuildingVariantPlanEntry(1, BuildingVariantLedger.MaximumStep, keys[0], Inn)));
        }

        [TestMethod]
        public void KeysWhichUtf8CannotCarryAreRefused()
        {
            Assert.IsFalse(new BuildingVariantKey("mod", "a\uD800b").IsValid, "unpaired high surrogate");
            Assert.IsFalse(new BuildingVariantKey("mod", "\uDC00").IsValid, "unpaired low surrogate");
            Assert.IsTrue(new BuildingVariantKey("mod", "\uD83D\uDE00" + new string('x', 126)).IsValid, "a pair counts as two units");
            Assert.IsFalse(new BuildingVariantKey("mod", new string('x', 129)).IsValid);
        }

        // The ledger's entries pass the real versioned writer and envelope and come back as the same state.
        private void RoundTripThroughSaveRecord(BuildingVariantLedger source)
        {
            Assert.IsTrue(VersionedSaveKnownEntries.TryCreate(new[] { "marks", "plans" }, out var known, out string reason), reason);
            var writer = new VersionedSaveWriter(known, true, false, "synthetic");
            writer.Write("marks", source.EncodeMarks());
            writer.Write("plans", source.EncodePlans());
            writer.Close();
            byte[] record = VersionedSaveRecordCodec.Encode(writer.RecordVersion, writer.MinimumReaderVersion, writer.Written);
            Assert.IsNotNull(record, "the record envelope accepted the entries");
            var decoded = VersionedSaveRecordCodec.Decode(record, 1);
            Assert.IsNotNull(decoded.Entries, decoded.Detail);
            Assert.IsTrue(decoded.Entries.TryGet("marks", out byte[] marks), decoded.Detail);
            Assert.IsTrue(decoded.Entries.TryGet("plans", out byte[] plans), decoded.Detail);
            Assert.IsTrue(BuildingVariantLedger.TryDecode(marks, plans, out BuildingVariantLedger.Record saved));
            BuildingVariantLedger restored = source.CreateSuccessor();
            Assert.AreEqual(0, restored.Restore(saved));
            CollectionAssert.AreEqual(source.EncodeMarks(), restored.EncodeMarks());
            CollectionAssert.AreEqual(source.EncodePlans(), restored.EncodePlans());
        }

        // ---- maps

        [TestMethod]
        public void MapMarksJoinTheStartedMission()
        {
            BuildingVariant inn = Register(ledger, "mod.a", "x", Inn), rival = Register(ledger, "mod.b", "y", Inn);
            for (int id = 1; id <= 3; id++) world[id] = new BuildingVariantLive((uint)(10 + id), Inn, 1);
            Mark(ledger, inn, 1, 11); Mark(ledger, inn, 2, 12);
            ledger.AddPlan(new BuildingVariantPlanEntry(4, 9, inn.Identity, Inn));
            Assert.IsTrue(BuildingVariantLedger.TryDecode(ledger.EncodeMarks(), ledger.EncodePlans(), out BuildingVariantLedger.Record map));

            // The started mission already marked building 2 for another variant and resolved its own castle plan.
            BuildingVariantLedger started = ledger.CreateSuccessor();
            Mark(started, rival, 2, 12);
            started.AddPlan(new BuildingVariantPlanEntry(3, 5, rival.Identity, Inn));
            Assert.AreEqual(1, started.Merge(map), "the map's mark on building 2 gives way");
            BuildingVariantView view = started.CreateView();
            Assert.IsTrue(view.TryGet(1, 11, out BuildingVariantMark first) && ReferenceEquals(first.Variant, inn));
            Assert.IsTrue(view.TryGet(2, 12, out BuildingVariantMark second) && ReferenceEquals(second.Variant, rival));
            Assert.IsTrue(started.TryGetPlan(3, 5, out _), "the start's plans stay");
            Assert.IsFalse(started.TryGetPlan(4, 9, out _), "a map's plans are not used");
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
                Assert.IsTrue(assignments.TryAdd(data, 3, keep, InnMapper, BuildingVariantPlanAnchor.StepTile, out _));
                Assert.IsTrue(assignments.TryAdd(data, 3, keep, InnMapper, BuildingVariantPlanAnchor.StepTile, out _), "repeating the same assignment is harmless");
                Assert.IsTrue(assignments.TryAdd(data, 3, yard, InnMapper, BuildingVariantPlanAnchor.StepTile, out _), "another building type of the same step");
                Assert.IsFalse(assignments.TryAdd(data, 3, rival, InnMapper, BuildingVariantPlanAnchor.StepTile, out string reason));
                StringAssert.Contains(reason, "mod.a/x");
                Assert.IsFalse(assignments.TryAdd(data, 3, rival, InnMapper, BuildingVariantPlanAnchor.Anywhere, out _), "anywhere would also find the first one");
                Assert.IsFalse(assignments.TryAdd(data, 3, rival, BrewerMapper, BuildingVariantPlanAnchor.StepTile, out _), "the step builds one native mapper");
                Assert.IsFalse(assignments.TryAdd(data, 1, keep, InnMapper, BuildingVariantPlanAnchor.StepTile, out _), "a wall step");
                Assert.IsFalse(assignments.TryAdd(data, 0, keep, InnMapper, BuildingVariantPlanAnchor.StepTile, out _) || assignments.TryAdd(data, 5, keep, InnMapper, BuildingVariantPlanAnchor.StepTile, out _) ||
                    assignments.TryAdd(data, 3, null, InnMapper, BuildingVariantPlanAnchor.StepTile, out _) || assignments.TryAdd(data, 3, keep, 0, BuildingVariantPlanAnchor.StepTile, out _));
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
                new BuildingVariantPlanEntry(2, 7, new BuildingVariantKey("mod", "v"), type, anywhere ? BuildingVariantPlanAnchor.Anywhere : BuildingVariantPlanAnchor.StepTile);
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
        public void SameTypeResultsOfOneStepAreSelectedByAnchor()
        {
            const int yard = 10, storesMapper = 52;
            BuildingVariant east = Register(ledger, "mod.a", "east", yard), west = Register(ledger, "mod.b", "west", yard), any = Register(ledger, "mod.c", "any", yard);
            BuildingVariantPlanMatch.Built At(int id, int x, int y) => new BuildingVariantPlanMatch.Built(id, new BuildingVariantLive((uint)id, yard, 2, x, y));
            // Seen in the game: a stockpile step creates four goods yards at 0,0, 3,0, 0,3 and 3,3 from its tile.
            var built = new List<BuildingVariantPlanMatch.Built> { At(20, 100, 100), At(21, 103, 100), At(22, 100, 103), At(23, 103, 103) };
            BuildingVariantPlanEntry Entry(BuildingVariant v, BuildingVariantPlanAnchor anchor) => new BuildingVariantPlanEntry(2, 7, v.Identity, yard, anchor);
            Assert.AreEqual(0, BuildingVariantPlanMatch.Find(Entry(east, BuildingVariantPlanAnchor.StepTile), 100, 100, built));
            Assert.AreEqual(1, BuildingVariantPlanMatch.Find(Entry(east, BuildingVariantPlanAnchor.Offset(3, 0)), 100, 100, built));
            Assert.AreEqual(3, BuildingVariantPlanMatch.Find(Entry(west, BuildingVariantPlanAnchor.Offset(3, 3)), 100, 100, built));
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(any, BuildingVariantPlanAnchor.Anywhere), 100, 100, built), "four yards: ambiguous");
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(east, BuildingVariantPlanAnchor.Offset(2, 0)), 100, 100, built), "no yard there");
            // A rebuild creates only the lost yard; the anchor still names it.
            Assert.AreEqual(0, BuildingVariantPlanMatch.Find(Entry(west, BuildingVariantPlanAnchor.Offset(3, 3)), 100, 100, new List<BuildingVariantPlanMatch.Built> { At(30, 103, 103) }));
            Assert.AreEqual(-1, BuildingVariantPlanMatch.Find(Entry(east, BuildingVariantPlanAnchor.Offset(3, 0)), 100, 100, new List<BuildingVariantPlanMatch.Built> { At(30, 103, 103) }));

            short[] plan = { 100, 0, 2, storesMapper, 500, InnMapper, 600 };
            using (var memory = new PlanMemory())
            {
                Assert.IsTrue(BuildingVariantPlanData.TryRead(memory.Add(0, 0, plan), out BuildingVariantPlanData data));
                var assignments = new BuildingVariantPlanAssignments();
                Assert.IsTrue(assignments.TryAdd(data, 1, east, storesMapper, BuildingVariantPlanAnchor.Offset(3, 0), out string reason), reason);
                Assert.IsTrue(assignments.TryAdd(data, 1, west, storesMapper, BuildingVariantPlanAnchor.Offset(3, 3), out reason), "two variants of one type, " + reason);
                Assert.IsTrue(assignments.TryAdd(data, 1, east, storesMapper, BuildingVariantPlanAnchor.StepTile, out reason), "one variant on two yards");
                Assert.IsFalse(assignments.TryAdd(data, 1, any, storesMapper, BuildingVariantPlanAnchor.Offset(3, 3), out reason), "the same yard twice");
                StringAssert.Contains(reason, "mod.b/west");
                Assert.IsFalse(assignments.TryAdd(data, 1, any, storesMapper, BuildingVariantPlanAnchor.Anywhere, out _), "anywhere among exact anchors");
                Assert.AreEqual(3, assignments.Items.Count);
                var alone = new BuildingVariantPlanAssignments();
                Assert.IsTrue(alone.TryAdd(data, 1, any, storesMapper, BuildingVariantPlanAnchor.Anywhere, out _));
                Assert.IsFalse(alone.TryAdd(data, 1, east, storesMapper, BuildingVariantPlanAnchor.Offset(3, 0), out _), "an exact anchor beside anywhere");
            }
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BuildingVariantPlanAnchor.Offset(BuildingVariantPlanAnchor.MaximumOffset + 1, 0));
            Assert.AreEqual(BuildingVariantPlanAnchor.Offset(0, 0), BuildingVariantPlanAnchor.StepTile);
            Assert.AreNotEqual(BuildingVariantPlanAnchor.Anywhere, BuildingVariantPlanAnchor.StepTile);

            // Anchors are saved with the plan.
            ledger.AddPlan(Entry(east, BuildingVariantPlanAnchor.Offset(3, 0)));
            ledger.AddPlan(Entry(west, BuildingVariantPlanAnchor.Offset(-3, 3)));
            ledger.AddPlan(Entry(any, BuildingVariantPlanAnchor.Anywhere));
            Assert.AreEqual(0, Restore(ledger, ledger.CreateSuccessor()));
            Assert.IsTrue(BuildingVariantLedger.TryDecode(null, ledger.EncodePlans(), out BuildingVariantLedger.Record record));
            CollectionAssert.AreEqual(new[] { "offset 3,0", "offset -3,3", "anywhere" }, record.Plans.Select(p => p.Anchor.ToString()).ToArray());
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

        [TestMethod]
        public void PlansAreSelectedByFingerprintEvenWithTheSamePlaceholder()
        {
            // Two mods use the placeholder 173 in their own castles; the castles differ only in the build tile.
            const int placeholder = 173;
            BuildingVariant bazaar = Register(ledger, "mod.a", "bazaar", Inn), market = Register(ledger, "mod.b", "market", Inn);
            short[] castleA = { 100, 0, 2, placeholder, 500, InnMapper, 600 }, castleB = { 100, 0, 2, placeholder, 501, InnMapper, 600 };
            using (var memory = new PlanMemory())
            {
                short* a = memory.Add(0, 0, castleA), b = memory.Add(1, 0, castleB);
                Assert.IsTrue(BuildingVariantPlanData.TryRead(a, out BuildingVariantPlanData dataA));
                Assert.IsTrue(BuildingVariantPlanData.TryRead(b, out BuildingVariantPlanData dataB));
                string fingerprintA = dataA.Fingerprint, fingerprintB = dataB.Fingerprint;
                Assert.AreEqual(64, fingerprintA.Length);
                Assert.AreNotEqual(fingerprintA, fingerprintB, "a different build tile is a different castle");
                Assert.IsTrue(BuildingVariantPlanData.TryRead(memory.Add(2, 0, castleA), out BuildingVariantPlanData copy));
                Assert.AreEqual(fingerprintA, copy.Fingerprint, "the same castle file gives the same fingerprint");

                BuildingVariantPlanner For(BuildingVariant variant, string own) => plan =>
                {
                    if (plan.Fingerprint != own) return;
                    for (int step = 1; step <= plan.StepCount; step++)
                        if (plan.GetMapper(step) == placeholder) Assert.IsTrue(plan.TryAssign(step, variant, (eMappers)InnMapper, out _));
                };
                var translation = new BuildingVariantPlanTranslation();
                translation.Open(memory.Pointers, new[] { For(bazaar, fingerprintA), For(market, fingerprintB) }, (text, error) => Assert.Fail(text));
                Assert.IsTrue(translation.TryGet(1, 0, out BuildingVariantPlanAssignments first));
                Assert.IsTrue(translation.TryGet(2, 0, out BuildingVariantPlanAssignments second));
                Assert.IsTrue(translation.TryGet(3, 0, out BuildingVariantPlanAssignments third));
                Assert.AreEqual("bazaar", string.Join(",", first.Items.Select(i => i.Variant.VariantId)));
                Assert.AreEqual("market", string.Join(",", second.Items.Select(i => i.Variant.VariantId)), "the first planner leaves the other mod's castle alone");
                Assert.AreEqual("bazaar", string.Join(",", third.Items.Select(i => i.Variant.VariantId)));
                translation.Close(memory.Pointers);
                Assert.AreEqual(placeholder, a[3]);
                Assert.AreEqual(placeholder, b[3]);
            }
        }

        [TestMethod]
        public void PlannerThatThrowsLeavesNoAssignment()
        {
            BuildingVariant broken = Register(ledger, "mod.a", "broken", Brewery), valid = Register(ledger, "mod.b", "valid", Inn);
            using (var memory = new PlanMemory())
            {
                short* plan = memory.Add(0, 0, Plan);
                BuildingVariantPlanner failing = offered =>
                {
                    Assert.IsTrue(offered.TryAssign(2, broken, (eMappers)BrewerMapper, out _));
                    throw new InvalidOperationException("half done");
                };
                BuildingVariantPlanner later = offered => Assert.IsTrue(offered.TryAssign(2, valid, (eMappers)InnMapper, out string reason), reason);
                int failures = 0;
                var translation = new BuildingVariantPlanTranslation();
                translation.Open(memory.Pointers, new[] { failing, later }, (text, error) => failures++);
                Assert.AreEqual(1, failures);
                Assert.IsTrue(translation.TryGet(1, 0, out BuildingVariantPlanAssignments result));
                Assert.AreEqual("2:valid", string.Join(",", result.Items.Select(i => i.Step + ":" + i.Variant.VariantId)));
                Assert.AreEqual(InnMapper, plan[OwnAt], "the failed planner's mapper never reaches the game");
                translation.Close(memory.Pointers);
                Assert.AreEqual(OwnMapper, plan[OwnAt]);
            }
        }

        // ---- placement clicks

        [TestMethod]
        public void RefusedClickLeavesALaterOrdinaryBuildUnmarked()
        {
            BuildingVariant bazaar = Register(ledger, "mod.a", "bazaar", Inn);
            const long manager = 0x10000;
            var memory = new ChoreMemory(manager);
            // The click handler refused the placement: no build order was queued.
            int before = memory.Counter;
            Assert.AreEqual(0, BuildingVariantChoreQueue.FindQueuedBuild(manager, 1, before, memory.Counter, memory.ReadInt, memory.ReadByte, out _));
            var clicks = new BuildingVariantClicks();
            // Later, with the goods there, the player places an ordinary inn over the same tile.
            int ordinary = memory.Queue(3, BuildingVariantChoreQueue.BuildOpcode, 1);
            Assert.IsFalse(clicks.TryTake(ordinary, 1, 376, 305, 5, memory.Pending, out _), "nothing remembers the refused click");
            Assert.AreEqual(0, clicks.Count);
        }

        [TestMethod]
        public void AcceptedOrderKeepsItsVariantAfterPlacementModeEnds()
        {
            BuildingVariant bazaar = Register(ledger, "mod.a", "bazaar", Inn);
            const long manager = 0x10000;
            var memory = new ChoreMemory(manager);
            memory.Queue(0, 4, 1);   // an unrelated order of the same player
            int before = memory.Counter;
            int accepted = memory.Queue(7, BuildingVariantChoreQueue.BuildOpcode, 1);
            Assert.AreEqual(accepted, BuildingVariantChoreQueue.FindQueuedBuild(manager, 1, before, memory.Counter, memory.ReadInt, memory.ReadByte, out int slot));
            Assert.AreEqual(7, slot);
            Assert.AreEqual(0, BuildingVariantChoreQueue.FindQueuedBuild(manager, 2, before, memory.Counter, memory.ReadInt, memory.ReadByte, out _), "another player");
            var clicks = new BuildingVariantClicks();
            clicks.Add(new BuildingVariantClicks.Click(bazaar, 1, 378, 307, accepted, slot), memory.Pending);
            // The placement mode ended long ago; the order still carries the variant when it executes.
            Assert.IsFalse(clicks.TryTake(accepted + 1, 1, 376, 305, 5, memory.Pending, out _), "another order over the same tile");
            Assert.IsTrue(clicks.TryTake(accepted, 1, 376, 305, 5, memory.Pending, out BuildingVariantClicks.Click click));
            Assert.AreSame(bazaar, click.Variant);
            Assert.IsFalse(clicks.TryTake(accepted, 1, 376, 305, 5, memory.Pending, out _), "used once");

            // Two build orders from one click are ambiguous and bind nothing.
            before = memory.Counter;
            memory.Queue(8, BuildingVariantChoreQueue.BuildOpcode, 1);
            memory.Queue(9, BuildingVariantChoreQueue.BuildOpcode, 1);
            Assert.AreEqual(0, BuildingVariantChoreQueue.FindQueuedBuild(manager, 1, before, memory.Counter, memory.ReadInt, memory.ReadByte, out _));
            // An executed order is no longer pending.
            before = memory.Counter;
            memory.Queue(10, BuildingVariantChoreQueue.BuildOpcode, 1, state: 10);
            Assert.AreEqual(0, BuildingVariantChoreQueue.FindQueuedBuild(manager, 1, before, memory.Counter, memory.ReadInt, memory.ReadByte, out _));
        }

        [TestMethod]
        public void BindingLastsExactlyAsLongAsItsOrderIsPending()
        {
            BuildingVariant bazaar = Register(ledger, "mod.a", "bazaar", Inn);
            const long manager = 0x10000;
            var memory = new ChoreMemory(manager);
            var clicks = new BuildingVariantClicks();
            BuildingVariantClicks.Click Bind(int at, int player = 1)
            {
                int before = memory.Counter;
                memory.Queue(at, BuildingVariantChoreQueue.BuildOpcode, player);
                int command = BuildingVariantChoreQueue.FindQueuedBuild(manager, player, before, memory.Counter, memory.ReadInt, memory.ReadByte, out int slot);
                Assert.AreEqual(at, slot);
                var click = new BuildingVariantClicks.Click(bazaar, player, 300 + at, 200, command, slot);
                clicks.Add(click, memory.Pending);
                return click;
            }

            // A backlog of 40 pending orders, more than the former 32: the first one, queued before all others and held
            // through a pause of any length (the ledger reads no clock), still carries its variant.
            var backlog = new List<BuildingVariantClicks.Click>();
            for (int at = 0; at < 40; at++) backlog.Add(Bind(at));
            Assert.AreEqual(40, clicks.Count);
            Assert.IsTrue(BuildingVariantChoreQueue.IsPending(manager, backlog[0], memory.ReadInt, memory.ReadByte));
            memory.Execute(0);
            Assert.IsTrue(clicks.TryTake(backlog[0].CommandId, 1, backlog[0].X, backlog[0].Y, 1, memory.Pending, out BuildingVariantClicks.Click first));
            Assert.AreSame(bazaar, first.Variant);
            Assert.AreEqual(39, clicks.Count);

            // An order Vanilla carried out without a build (its goods were gone) is reclaimed on the next click.
            memory.Execute(1);
            Assert.IsFalse(BuildingVariantChoreQueue.IsPending(manager, backlog[1], memory.ReadInt, memory.ReadByte), "completed slot");
            Bind(100);
            Assert.AreEqual(39, clicks.Count, "slot 1 reclaimed, slot 100 bound");
            Assert.IsFalse(clicks.TryTake(backlog[1].CommandId, 1, backlog[1].X, backlog[1].Y, 1, memory.Pending, out _));

            // A slot reused by another order of the same player: the old binding is gone, the new order gets its own.
            memory.Execute(2);
            BuildingVariantClicks.Click reused = Bind(2);
            Assert.AreNotEqual(backlog[2].CommandId, reused.CommandId);
            Assert.IsFalse(clicks.TryTake(backlog[2].CommandId, 1, backlog[2].X, backlog[2].Y, 1, memory.Pending, out _), "the former order of slot 2");
            Assert.IsTrue(clicks.TryTake(reused.CommandId, 1, reused.X, reused.Y, 1, memory.Pending, out _), "the new order of slot 2");

            // Reused by an order which the placement hook did not bind (another player, another opcode): reclaimed as well.
            memory.Queue(3, BuildingVariantChoreQueue.BuildOpcode, 2);
            memory.Queue(4, 4, 1);
            Assert.IsFalse(BuildingVariantChoreQueue.IsPending(manager, backlog[3], memory.ReadInt, memory.ReadByte), "another sender");
            Assert.IsFalse(BuildingVariantChoreQueue.IsPending(manager, backlog[4], memory.ReadInt, memory.ReadByte), "another opcode");
            Assert.IsTrue(clicks.TryTake(backlog[5].CommandId, 1, backlog[5].X, backlog[5].Y, 1, memory.Pending, out _));
            Assert.AreEqual(35, clicks.Count, "slots 6..39 and 100 remain");

            // Without a readable queue nothing is reclaimed; the mission reset clears the rest.
            memory.Execute(6);
            Bind(101);
            clicks.Add(new BuildingVariantClicks.Click(bazaar, 1, 0, 0, 1, 102), null);
            Assert.AreEqual(36, clicks.Count, "slot 6 reclaimed by the click at 101; the unchecked add keeps the rest");
            clicks.Clear();
            Assert.AreEqual(0, clicks.Count);
        }

        private sealed class ChoreMemory
        {
            private readonly long manager;
            private readonly Dictionary<long, int> ints = new Dictionary<long, int>();
            private readonly Dictionary<long, byte> bytes = new Dictionary<long, byte>();
            internal ChoreMemory(long manager) { this.manager = manager; ints[manager + BuildingVariantChoreQueue.CounterOffset] = 41; }
            internal int Counter => ints[manager + BuildingVariantChoreQueue.CounterOffset];
            internal int ReadInt(IntPtr at) => ints.TryGetValue((long)at, out int value) ? value : 0;
            internal byte ReadByte(IntPtr at) => bytes.TryGetValue((long)at, out byte value) ? value : (byte)0;
            internal bool Pending(BuildingVariantClicks.Click click) => BuildingVariantChoreQueue.IsPending(manager, click, ReadInt, ReadByte);
            // Vanilla carried the order out: the slot is no longer pending.
            internal void Execute(int slot) =>
                bytes[manager + BuildingVariantChoreQueue.EntriesOffset + slot * (long)BuildingVariantChoreQueue.EntryBytes + 9] = 0;
            // As 0x23990 does: the entry gets player, opcode, state 1 and player * 100,000,000 + counter; the counter grows.
            internal int Queue(int slot, byte opcode, int player, byte state = 1)
            {
                long entry = manager + BuildingVariantChoreQueue.EntriesOffset + slot * (long)BuildingVariantChoreQueue.EntryBytes;
                int command = player * 100000000 + Counter;
                ints[entry + 4] = player;
                bytes[entry + 8] = opcode;
                bytes[entry + 9] = state;
                ints[entry + 12] = command;
                ints[manager + BuildingVariantChoreQueue.CounterOffset] = Counter + 1;
                return command;
            }
        }

        // ---- observers and predicates

        [TestMethod]
        public void ObserversSeeEachChangeBeforeTheChangesItCauses()
        {
            BuildingVariant inn = Variant("mod.a", "x", Inn);
            var mark = new BuildingVariantMark(inn, 4, 40, 0);
            foreach (bool unmark in new[] { false, true })
            {
                BuildingVariantNotifier notifier = null;
                notifier = new BuildingVariantNotifier((text, error) => Assert.Fail(text));
                var first = new List<string>();
                var second = new List<string>();
                // The first observer initializes the saved value on Marked, or ends the mark, from its callback.
                Assert.IsTrue(notifier.TryAdd(new BuildingVariantNotifier.Observer("mod.a", "first", change =>
                {
                    first.Add(change.Kind + "(" + change.Mark.Value + ")");
                    if (change.Kind != BuildingVariantChangeKind.Marked) return;
                    notifier.Notify(unmark
                        ? new BuildingVariantChange(BuildingVariantChangeKind.Ended, mark)
                        : new BuildingVariantChange(BuildingVariantChangeKind.ValueChanged, new BuildingVariantMark(inn, 4, 40, 7)));
                })));
                Assert.IsTrue(notifier.TryAdd(new BuildingVariantNotifier.Observer("mod.b", "second", change => second.Add(change.Kind + "(" + change.Mark.Value + ")"))));
                Assert.IsFalse(notifier.TryAdd(new BuildingVariantNotifier.Observer("mod.b", "second", _ => { })));
                notifier.Notify(new BuildingVariantChange(BuildingVariantChangeKind.Marked, mark, BuildingVariantOrigin.Player));
                string[] expected = unmark ? new[] { "Marked(0)", "Ended(0)" } : new[] { "Marked(0)", "ValueChanged(7)" };
                CollectionAssert.AreEqual(expected, first);
                CollectionAssert.AreEqual(expected, second, "the later observer sees the same order");
                notifier.Notify(new BuildingVariantChange(BuildingVariantChangeKind.Cleared));
                Assert.AreEqual(3, second.Count, "the queue is empty again after a cascade");
            }
        }

        [TestMethod]
        public void PredicatesRunOutsideTheRegistryLock()
        {
            var gate = new object();
            var cache = new object();
            world[1] = new BuildingVariantLive(11, Inn, 2);
            bool gateHeld = true;
            using (var readerHoldsCache = new ManualResetEventSlim())
            using (var checking = new ManualResetEventSlim())
            {
                BuildingVariant inn = Variant("mod.a", "x", Inn, () => !Monitor.IsEntered(gate), (BuildingVariantCandidate candidate, out string reason) =>
                {
                    reason = "";
                    gateHeld = Monitor.IsEntered(gate);
                    checking.Set();
                    // A pure check that reads the mod's cache while a UI reader holds the cache and asks the registry.
                    if (!Monitor.TryEnter(cache, TimeSpan.FromSeconds(5))) { reason = "lock cycle"; return false; }
                    Monitor.Exit(cache);
                    return true;
                });
                Assert.IsTrue(ledger.TryAddVariant(inn));
                var reader = new Thread(() =>
                {
                    lock (cache)
                    {
                        readerHoldsCache.Set();
                        checking.Wait(TimeSpan.FromSeconds(5));
                        lock (gate) ledger.Find(inn.Identity);   // what TryFind does
                    }
                });
                reader.Start();
                Assert.IsTrue(readerHoldsCache.Wait(TimeSpan.FromSeconds(5)));
                BuildingVariantMarkResult result = BuildingVariantMarking.Mark(gate, () => ledger, () => { }, inn, 1, 11,
                    BuildingVariantOrigin.Simulation, new List<BuildingVariantMark>());
                Assert.IsTrue(reader.Join(TimeSpan.FromSeconds(10)));
                Assert.AreEqual(BuildingVariantMarkStatus.Marked, result.Status, result.ToString());
            }
            Assert.IsFalse(gateHeld);
            Assert.AreEqual(1, ledger.MarkCount);
        }

        [TestMethod]
        public void MarkIsCheckedAgainAfterThePredicates()
        {
            var gate = new object();
            BuildingVariant rival = Register(ledger, "mod.b", "rival", Inn);
            Action during = () => { };
            BuildingVariant inn = Variant("mod.a", "x", Inn, accepts: (BuildingVariantCandidate candidate, out string reason) => { reason = ""; during(); return true; });
            Assert.IsTrue(ledger.TryAddVariant(inn));
            BuildingVariantMarkStatus Run(int id, uint globalId, List<BuildingVariantMark> ended = null) =>
                BuildingVariantMarking.Mark(gate, () => ledger, () => { }, inn, id, globalId, BuildingVariantOrigin.Simulation, ended ?? new List<BuildingVariantMark>()).Status;

            // Another mark claims the building while the predicate runs: the existing claim wins.
            world[1] = new BuildingVariantLive(11, Inn, 2);
            during = () => { lock (gate) Assert.AreEqual(BuildingVariantMarkStatus.Marked, Mark(ledger, rival, 1, 11)); };
            Assert.AreEqual(BuildingVariantMarkStatus.Conflict, Run(1, 11));
            // The building is replaced while the predicate runs: the new building is not marked.
            world[2] = new BuildingVariantLive(21, Inn, 2);
            during = () => world[2] = new BuildingVariantLive(22, Inn, 2);
            Assert.AreEqual(BuildingVariantMarkStatus.NotFound, Run(2, 21));
            // The same check with a different type on the ID.
            world[3] = new BuildingVariantLive(31, Inn, 2);
            during = () => world[3] = new BuildingVariantLive(31, Brewery, 2);
            Assert.AreEqual(BuildingVariantMarkStatus.WrongType, Run(3, 31));
            during = () => { };
            world[4] = new BuildingVariantLive(41, Inn, 2);
            Assert.AreEqual(BuildingVariantMarkStatus.Marked, Run(4, 41));
            Assert.IsTrue(ledger.CreateView().TryGet(1, 11, out BuildingVariantMark held) && ReferenceEquals(held.Variant, rival));
            Assert.IsFalse(ledger.CreateView().TryGet(2, 22, out _));
        }

        [TestMethod]
        public void ResyncBoundIsTheLargestRecord()
        {
            Assert.AreEqual(1843220, BuildingVariants.MaximumResyncBytes);
            Assert.AreEqual(BuildingVariants.MaximumResyncBytes, sizeof(int) + BuildingVariantLedger.WorstCaseMarkBytes + BuildingVariantLedger.WorstCasePlanBytes);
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
