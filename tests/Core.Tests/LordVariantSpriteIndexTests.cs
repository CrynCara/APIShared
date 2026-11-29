using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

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
