using System;
using APIShared.Units;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitCatalogTests
    {
        private static readonly UnitCatalogEntry[] Two = {
            new UnitCatalogEntry("xcara.sultansbarracks", "mamluk", 83),
            new UnitCatalogEntry("ensrick.byzantine", "mamluk", 23),
            new UnitCatalogEntry("xcara.sultansbarracks", "qaraghulam", 28) };

        [TestMethod]
        public void KeyJoinsOwnerAndVariant() =>
            Assert.AreEqual("xcara.sultansbarracks:mamluk", Two[0].Key);

        [TestMethod]
        public void FullKeyResolvesEvenWhenTheBareNameIsShared()
        {
            Assert.IsTrue(UnitCatalog.Resolve(Two, "ensrick.byzantine:mamluk", out var e, out _));
            Assert.AreEqual(23, e.NativeType);
        }

        [TestMethod]
        public void UniqueBareNameResolvesCaseInsensitively()
        {
            Assert.IsTrue(UnitCatalog.Resolve(Two, " Qaraghulam ", out var e, out _));
            Assert.AreEqual("xcara.sultansbarracks:qaraghulam", e.Key);
        }

        [TestMethod]
        public void SharedBareNameIsRefusedAndNamesEveryKey()
        {
            Assert.IsFalse(UnitCatalog.Resolve(Two, "mamluk", out var e, out string reason));
            Assert.IsNull(e.Key);
            StringAssert.Contains(reason, "xcara.sultansbarracks:mamluk");
            StringAssert.Contains(reason, "ensrick.byzantine:mamluk");
        }

        [TestMethod]
        public void UnknownNameIsRefused()
        {
            Assert.IsFalse(UnitCatalog.Resolve(Two, "cataphract", out _, out string reason));
            StringAssert.Contains(reason, "cataphract");
            Assert.IsFalse(UnitCatalog.Resolve(Two, " ", out _, out _));
        }

        [TestMethod]
        public void FullKeyIsCaseSensitive() =>
            Assert.IsFalse(UnitCatalog.Resolve(Two, "XCARA.sultansbarracks:mamluk", out _, out _));

        [TestMethod]
        public void RegistryAcceptedPairsGetDistinctKeysThatResolveBackInEitherOrder()
        {
            var registry = new UnitIdentityRegistry(_ => default, () => null, () => false, 1);
            var pairs = new[] { ("alpha:beta", "mamluk"), ("alpha", "beta:mamluk"), ("sample", "mamluk "), ("sample", "mamluk") };
            foreach (var (owner, id) in pairs) Assert.IsTrue(registry.Register(owner, id, 83, out _, out _), owner + "/" + id);
            var forward = Array.ConvertAll(pairs, p => new UnitCatalogEntry(p.Item1, p.Item2, 83));
            var backward = (UnitCatalogEntry[])forward.Clone(); Array.Reverse(backward);
            CollectionAssert.AllItemsAreUnique(Array.ConvertAll(forward, e => e.Key));
            foreach (var all in new[] { forward, backward })
                foreach (var (owner, id) in pairs)
                {
                    Assert.IsTrue(UnitCatalog.Resolve(all, UnitCatalog.KeyOf(owner, id), out var e, out string reason), reason);
                    Assert.AreEqual(owner, e.OwnerGuid); Assert.AreEqual(id, e.VariantId);
                    Assert.IsTrue(UnitCatalog.Find(all, owner, id, out e)); Assert.AreEqual(id, e.VariantId);
                }
            Assert.AreEqual("alpha%3Abeta:mamluk", UnitCatalog.KeyOf("alpha:beta", "mamluk"));
            Assert.AreEqual("sample:mamluk%20", UnitCatalog.KeyOf("sample", "mamluk "));
        }

        [TestMethod]
        public void KeyOfRefusesIdsTheRegistryRefuses()
        {
            Assert.ThrowsExactly<ArgumentException>(() => UnitCatalog.KeyOf(" ", "mamluk"));
            Assert.ThrowsExactly<ArgumentException>(() => UnitCatalog.KeyOf("mod", null));
            Assert.ThrowsExactly<ArgumentException>(() => UnitCatalog.KeyOf("mod", new string('x', 129)));
        }

        [TestMethod]
        public void ExactLookupIsOrdinal()
        {
            Assert.IsTrue(UnitCatalog.Find(Two, "ensrick.byzantine", "mamluk", out var e)); Assert.AreEqual(23, e.NativeType);
            Assert.IsFalse(UnitCatalog.Find(Two, "ensrick.byzantine", "Mamluk", out _));
        }

        [TestMethod]
        public void NullOwnerReadsForeignMarksAndOwnerReadsStayFiltered()
        {
            uint live = 88; object world = new object();
            var registry = new UnitIdentityRegistry(slot => new UnitIdentityProbe { Alive = true, GlobalId = slot == 8 ? live : 0, NativeType = 83 },
                () => world, () => true, 1, () => 1);
            Assert.IsTrue(registry.Register("other.mod", "mamluk", 83, out _, out _));
            registry.StageRestore(new[] { new UnitIdentityRow { Owner = "other.mod", Variant = "mamluk", NativeType = 83, UnitId = 8, GlobalId = 88 } }, 1);
            Assert.IsTrue(registry.ApplyPrepared());
            Assert.IsTrue(registry.TryGet(null, 8, 88, out var any)); Assert.AreEqual("other.mod", any.OwnerGuid);
            Assert.IsTrue(registry.TryGetLive(null, 8, 88, out _));
            Assert.IsFalse(registry.TryGet("my.mod", 8, 88, out _));
            Assert.IsFalse(registry.TryGetLive("my.mod", 8, 88, out _));
            // The slot was reused by another unit: neither the old nor the new GlobalId reads as the mark.
            live = 99;
            Assert.IsFalse(registry.TryGetLive(null, 8, 88, out _));
            Assert.IsFalse(registry.TryGet(null, 8, 99, out _));
            Assert.IsFalse(registry.TryGetLive(null, 8, 99, out _));
        }

        [TestMethod]
        public void LiveReadsDuringResyncNeedAnAuthenticatedChore()
        {
            Assert.IsTrue(UnitIdentityRuntime.AdmitsLiveRead(true, false, false));
            Assert.IsFalse(UnitIdentityRuntime.AdmitsLiveRead(true, true, false));
            Assert.IsTrue(UnitIdentityRuntime.AdmitsLiveRead(true, true, true));
            Assert.IsFalse(UnitIdentityRuntime.AdmitsLiveRead(false, false, true));
            Assert.IsFalse(UnitIdentityRuntime.AdmitsLiveRead(false, true, true));
        }
    }
}
