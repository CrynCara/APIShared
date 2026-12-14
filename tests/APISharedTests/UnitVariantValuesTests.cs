using APIShared.Presentation;
using APIShared.Units;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitVariantValuesTests
    {
        [TestMethod]
        public void EmptyRowIsEmptyAndValid()
        {
            var row = new UnitVariantValues();
            Assert.IsTrue(row.IsEmpty);
            Assert.IsTrue(row.Validate(out _));
        }

        [TestMethod]
        public void OutOfRangeValuesAreRefused()
        {
            Assert.IsFalse(new UnitVariantValues { ArrowDamageTaken = -1 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { BoltDamageTaken = UnitVariantValues.MaximumDamage + 1 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { Speed = 0 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { Speed = UnitVariantValues.MaximumSpeed + 1 }.Validate(out _));
            Assert.IsTrue(new UnitVariantValues { Speed = 1, ArrowDamageTaken = 0, SlingDamageTaken = 900 }.Validate(out _));
        }

        [TestMethod]
        public void CopyIsDetached()
        {
            var row = new UnitVariantValues { Speed = 3 };
            var copy = row.Copy();
            row.Speed = 1;
            Assert.AreEqual(3, copy.Speed);
            Assert.IsFalse(copy.IsEmpty);
        }

        [TestMethod]
        public void ManifestUnitVariantIsReadFromTheCanonicalKey()
        {
            Assert.IsTrue(LordVariantManifest.TryReadUnitVariant("{\"unitVariant\": \"xcara.sultansbarracks:mamluk\"}", out string owner, out string id, out _));
            Assert.AreEqual("xcara.sultansbarracks", owner); Assert.AreEqual("mamluk", id);
            Assert.IsTrue(LordVariantManifest.TryReadUnitVariant("{\"unitVariant\": \"alpha%3Abeta:mamluk%20\"}", out owner, out id, out _));
            Assert.AreEqual("alpha:beta", owner); Assert.AreEqual("mamluk ", id);
            Assert.AreEqual(UnitCatalog.KeyOf(owner, id), "alpha%3Abeta:mamluk%20");
        }

        [TestMethod]
        public void ManifestWithoutUnitVariantStaysALordPackage()
        {
            Assert.IsTrue(LordVariantManifest.TryReadUnitVariant("{\"aiLords\": [\"*\"]}", out string owner, out string id, out _));
            Assert.IsNull(owner); Assert.IsNull(id);
        }

        [TestMethod]
        public void MalformedUnitVariantIsRefused()
        {
            Assert.IsFalse(LordVariantManifest.TryReadUnitVariant("{\"unitVariant\": \"mamluk\"}", out _, out _, out string error));
            StringAssert.Contains(error, "full unit key");
            Assert.IsFalse(LordVariantManifest.TryReadUnitVariant("{\"unitVariant\": 5}", out _, out _, out _));
        }
    }
}
