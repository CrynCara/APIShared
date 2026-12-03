using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordVariantSpriteIndexTests
    {
        [TestMethod]
        public void RepackedSpriteRequiresAnExactReportedPairAndOriginalResource()
        {
            var original = new object();
            var repacked = new object();
            var foreign = new object();
            var repackedForeign = new object();
            var resources = new HashSet<object>(LordVariantReferenceComparer<object>.Instance) { original };
            var replacements = new Dictionary<object, object> { [original] = repacked, [foreign] = repackedForeign };

            Assert.IsTrue(LordVariantRepackedSprites<object>.TryCreate(null, replacements, out var origins));
            replacements.Clear();
            Assert.AreSame(original, origins.FindOriginal(repacked, resources));
            Assert.IsNull(origins.FindOriginal(repackedForeign, resources));
            Assert.IsNull(origins.FindOriginal(new object(), resources));
            resources.Clear();
            Assert.IsNull(origins.FindOriginal(repacked, resources));
        }

        [TestMethod]
        public void ConflictingRepackBatchLeavesPreviouslyPublishedPairsIntact()
        {
            var original = new object();
            var repacked = new object();
            var foreign = new object();
            var resources = new HashSet<object>(LordVariantReferenceComparer<object>.Instance) { original, foreign };
            Assert.IsTrue(LordVariantRepackedSprites<object>.TryCreate(null,
                new Dictionary<object, object> { [original] = repacked }, out var origins));

            Assert.IsFalse(LordVariantRepackedSprites<object>.TryCreate(origins,
                new Dictionary<object, object> { [foreign] = repacked }, out _));
            Assert.AreSame(original, origins.FindOriginal(repacked, resources));
        }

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
        public void AuditedCanonicalObjectSurvivesAppendedAliasInEitherVisitOrder(bool aliasFirst)
        {
            const int file = 0, original = 4, appended = 7;
            var sprite = new object();
            var main = new[] { new object[appended + 1] };
            var alternate = new[] { new object[original + 1] };
            main[file][appended] = sprite;
            alternate[file][original] = sprite;
            var tables = new LordVariantSpriteTables<object>(main, alternate);
            var index = NewIndex();
            const string frame = "tile_example 4";

            if (aliasFirst)
                index.Add(file, appended, sprite, false, frame, tables.Classify(file, appended, original, sprite));
            index.Add(file, original, sprite, false, frame, tables.Classify(file, original, original, sprite));
            if (!aliasFirst)
                index.Add(file, appended, sprite, false, frame, tables.Classify(file, appended, original, sprite));

            Assert.IsTrue(index.TryResolve(file, frame, out int resolved));
            Assert.AreEqual(original, resolved);
            Assert.IsTrue(index.TryIdentifyAtSlot(sprite, file, original, out bool isExtenderOverride));
            Assert.IsFalse(isExtenderOverride);
            Assert.IsFalse(index.TryIdentifyAtSlot(sprite, file, appended, out _));
            Assert.IsFalse(index.TryIdentify(sprite, file, out _, out _));
        }

        [TestMethod]
        public void DifferentSpriteWithTheSameFrameNameIsNotSuppressedAsAnAlias()
        {
            const int file = 0, original = 4, alternateSlot = 7;
            var canonical = new object();
            var different = new object();
            var main = new[] { new object[alternateSlot + 1] };
            main[file][original] = canonical;
            main[file][alternateSlot] = different;
            var tables = new LordVariantSpriteTables<object>(main, new object[0][]);
            var index = NewIndex();
            const string frame = "tile_example 4";

            index.Add(file, original, canonical, false, frame, tables.Classify(file, original, original, canonical));
            index.Add(file, alternateSlot, different, false, frame,
                tables.Classify(file, alternateSlot, original, different));

            Assert.IsFalse(index.TryResolve(file, frame, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(different, file, original, out _));
            Assert.IsTrue(index.TryIdentifyAtSlot(canonical, file, original, out _));
        }

        [TestMethod]
        public void ContradictoryCanonicalObservationsCannotBeReplacedByLaterEvidence()
        {
            var index = NewIndex();
            var sprite = new object();
            const string frame = "tile_example 4";
            var canonical = LordVariantSpriteIndex<object>.SlotEvidence.Canonical;
            index.Add(0, 4, sprite, false, frame, canonical);
            index.Add(0, 5, sprite, false, frame, canonical);
            index.Add(0, 4, sprite, false, frame, canonical);

            Assert.IsFalse(index.TryResolve(0, frame, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(sprite, 0, 4, out _));
            Assert.IsFalse(index.TryIdentifyAtSlot(sprite, 0, 5, out _));
        }

        [TestMethod]
        public void TableShapeDetectsSameLoaderRowReplacementAndExactReadDetectsInPlaceChange()
        {
            var original = new object();
            var main = new[] { new[] { original } };
            var alternate = new object[1][];
            var tables = new LordVariantSpriteTables<object>(main, alternate);

            Assert.IsTrue(tables.Matches(main, alternate));
            Assert.IsTrue(tables.Contains(0, 0, original));
            main[0][0] = new object();
            Assert.IsTrue(tables.Matches(main, alternate), "An in-place value change keeps the same shape.");
            Assert.IsFalse(tables.Contains(0, 0, original), "The observed original is no longer in that slot.");
            main[0] = new[] { original, original };
            Assert.IsFalse(tables.IsIndexedFile(0));
            Assert.IsFalse(tables.Matches(main, alternate), "A same-loader row replacement requires a new index.");
            Assert.IsTrue(tables.IsCurrent(main, alternate));
            Assert.IsTrue(tables.Contains(0, 0, original), "A proven canonical draw can still use the live row.");
            var rebuilt = new LordVariantSpriteTables<object>(main, alternate);
            Assert.IsTrue(rebuilt.Matches(main, alternate));
            Assert.IsFalse(rebuilt.Matches((object[][])main.Clone(), alternate), "Replacing the table is a new shape.");
        }

        private static LordVariantSpriteIndex<object> NewIndex() =>
            new LordVariantSpriteIndex<object>(1, EqualityComparer<object>.Default);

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
