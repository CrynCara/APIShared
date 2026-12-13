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
    }
}
