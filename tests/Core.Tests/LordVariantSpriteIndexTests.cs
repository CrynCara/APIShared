using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SlotEvidence = APIShared.Presentation.LordVariantSpriteIndex<object>.SlotEvidence;

namespace Core.Tests
{
    [TestClass]
    public class LordVariantSpriteIndexTests
    {
        [TestMethod]
        public void GraphicsGroupsWithTheSameImageNumberResolveDistinctGmSlots()
        {
            const int file = 1;
            var index = new LordVariantSpriteIndex<object>(2, EqualityComparer<object>.Default);
            var sea = new object();
            var shore = new object();
            index.Add(file, 1, sea, false, "tile_sea_new_01 1");
            index.Add(file, 2168, shore, false, "tile_sea_shore 1");

            Assert.IsTrue(index.TryResolve(file, "tile_sea_new_01 1", out int seaSlot));
            Assert.IsTrue(index.TryResolve(file, "tile_sea_shore 1", out int shoreSlot));
            Assert.AreEqual(1, seaSlot);
            Assert.AreEqual(2168, shoreSlot);
            Assert.IsTrue(index.TryIdentify(shore, file, out int drawnSlot, out bool isExtenderOverride));
            Assert.AreEqual(shoreSlot, drawnSlot);
            Assert.IsFalse(isExtenderOverride);
        }

        [TestMethod]
        public void SpriteIdentityDistinguishesOriginalAndConfirmedOverrideAtOneSlot()
        {
            const int file = 1;
            var index = new LordVariantSpriteIndex<object>(2, EqualityComparer<object>.Default);
            var original = new object();
            var extenderOverride = new object();
            const string frame = "body_pikeman 5";
            index.Add(file, 5, original, false, frame);
            index.Add(file, 5, extenderOverride, true, frame);

            Assert.IsTrue(index.TryResolve(file, frame, out int slot));
            Assert.AreEqual(5, slot);
            Assert.IsTrue(index.TryIdentify(original, file, out _, out bool originalIsOverride));
            Assert.IsFalse(originalIsOverride);
            Assert.IsTrue(index.TryIdentify(extenderOverride, file, out int overrideSlot, out bool registered));
            Assert.AreEqual(slot, overrideSlot);
            Assert.IsTrue(registered);
            Assert.IsFalse(index.TryIdentify(new object(), file, out _, out _));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AppendedAliasDoesNotProveWhichSlotWasPainted(bool appendVisitedFirst)
        {
            const string frame = "tile_castle 17";
            const int original = 17;
            const int appended = 1600;
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var shared = new object();

            index.Add(0, appendVisitedFirst ? appended : original, shared, false, frame);
            index.Add(0, appendVisitedFirst ? original : appended, shared, false, frame);

            Assert.IsFalse(index.TryIdentify(shared, 0, out _, out _));
            Assert.IsFalse(index.TryResolve(0, frame, out _));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ExactCanonicalSlotSurvivesAliasWhenLoaderPlacementIsKnown(bool appendVisitedFirst)
        {
            const string frame = "tile_walls 17";
            const int original = 17;
            const int appended = 1600;
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var shared = new object();

            if (appendVisitedFirst)
                index.Add(0, appended, shared, false, frame, SlotEvidence.Alias);
            index.Add(0, original, shared, false, frame, SlotEvidence.Canonical);
            if (!appendVisitedFirst)
                index.Add(0, appended, shared, false, frame, SlotEvidence.Alias);

            Assert.IsFalse(index.TryIdentify(shared, 0, out _, out _));
            Assert.IsTrue(index.TryIdentifyAtSlot(shared, 0, original, out bool originalOverride));
            Assert.IsFalse(originalOverride);
            Assert.IsFalse(index.TryIdentifyAtSlot(shared, 0, appended, out _));
            Assert.IsTrue(index.TryResolve(0, frame, out int mapped));
            Assert.AreEqual(original, mapped);
        }

        [TestMethod]
        public void ExactLookupRejectsAnAliasAbsentFromTheCanonicalSlot()
        {
            const string frame = "tile_walls 17";
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var shared = new object();
            index.Add(0, 1600, shared, false, frame, SlotEvidence.Alias);

            Assert.IsFalse(index.TryIdentify(shared, 0, out _, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(shared, 0, 17, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(shared, 0, 1600, out _));
            Assert.IsFalse(index.TryResolve(0, frame, out _));
        }

        [TestMethod]
        public void ExactLookupRequiresIndexedSlotAndSpriteIdentity()
        {
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var original = new object();
            var registered = new object();
            index.Add(0, 17, original, false, "tile_walls 17");
            index.Add(0, 17, registered, true, "tile_walls 17");

            Assert.IsTrue(index.TryIdentifyAtSlot(original, 0, 17, out bool originalOverride));
            Assert.IsFalse(originalOverride);
            Assert.IsTrue(index.TryIdentifyAtSlot(registered, 0, 17, out bool registeredOverride));
            Assert.IsTrue(registeredOverride);
            Assert.IsFalse(index.TryIdentifyAtSlot(original, 0, 1600, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(new object(), 0, 17, out _));
        }


        [TestMethod]
        public void DistinctSpritesWithOneFrameNameDoNotShareTheirSlotOrOrigin()
        {
            const string frame = "tile_castle 17";
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var original = new object();
            var registered = new object();
            index.Add(0, 17, original, false, frame);
            index.Add(0, 1600, registered, true, frame);

            Assert.IsFalse(index.TryResolve(0, frame, out _));
            Assert.IsTrue(index.TryIdentify(original, 0, out int originalSlot, out bool originalOverride));
            Assert.AreEqual(17, originalSlot);
            Assert.IsFalse(originalOverride);
            Assert.IsTrue(index.TryIdentify(registered, 0, out int registeredSlot, out bool registeredOverride));
            Assert.AreEqual(1600, registeredSlot);
            Assert.IsTrue(registeredOverride);
            Assert.IsFalse(index.TryIdentify(new object(), 0, out _, out _));
        }


        [TestMethod]
        public void ConflictingSlotAssignmentsRefuseAmbiguousSpriteAndAtlasFrame()
        {
            var index = new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);
            var shared = new object();
            index.Add(0, 4, shared, false, "tile_example 1");
            index.Add(0, 5, shared, false, "tile_example 1");
            index.Add(0, 4, shared, false, "tile_example 1");

            Assert.IsFalse(index.TryIdentify(shared, 0, out _, out _));
            Assert.IsFalse(index.TryResolve(0, "tile_example 1", out _));
        }
    }
}
