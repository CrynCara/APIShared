using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordVariantManifestTests
    {
        [TestMethod]
        public void ReadsNewFieldNames()
        {
            const string json = @"{ ""customLords"": [""Bischof"", ""Abt""], ""aiLords"": [""SK_ABBOT""], ""lordGraphicsTypes"": [2, 7],
                ""cultures"": [""European"", ""nonEuropean""], ""allAi"": true, ""includeHumans"": true, ""description"": ""Ruins"" }";
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out var s, out var description, out var error), error);
            CollectionAssert.AreEqual(new[] { "Bischof", "Abt" }, new List<string>(s.CustomLords));
            CollectionAssert.AreEqual(new[] { "SK_ABBOT" }, new List<string>(s.AiLords));
            CollectionAssert.AreEqual(new[] { 2, 7 }, new List<int>(s.LordGraphicsTypes));
            CollectionAssert.AreEqual(new[] { LordCulture.European, LordCulture.NonEuropean }, new List<LordCulture>(s.Cultures));
            Assert.IsTrue(s.AllAi);
            Assert.IsTrue(s.IncludeHumans);
            Assert.AreEqual("Ruins", description);
        }

        [TestMethod]
        public void ReadsLegacyGebaeudeJson()
        {
            const string json = "{ \"lord\": \"SK_ABBOT\", \"customLords\": [ \"Bischof\" ], \"beschreibung\": \"Reconquista tile_ruins (HD x4plus -> x2) f\u00fcr Abt und Bischof\" }";
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out var s, out var description, out var error), error);
            CollectionAssert.AreEqual(new[] { "SK_ABBOT" }, new List<string>(s.AiLords));
            CollectionAssert.AreEqual(new[] { "Bischof" }, new List<string>(s.CustomLords));
            Assert.IsFalse(s.AllAi);
            StringAssert.Contains(description, "Reconquista");

            Assert.IsTrue(LordVariantManifest.TryReadPackage(
                @"{ ""lordTypen"": [ 2, 7 ], ""customLord"": ""X"", ""lords"": [""A""], ""alleSpieler"": true, ""beschreibung"": ""d"" }",
                out s, out description, out error), error);
            CollectionAssert.AreEqual(new[] { 2, 7 }, new List<int>(s.LordGraphicsTypes));
            CollectionAssert.AreEqual(new[] { "X" }, new List<string>(s.CustomLords));
            CollectionAssert.AreEqual(new[] { "A" }, new List<string>(s.AiLords));
            Assert.IsTrue(s.IncludeHumans);
            Assert.AreEqual("d", description);
        }

        [TestMethod]
        public void OwnerRadiusDefaultsToThreeAndIsValidated()
        {
            Assert.IsTrue(LordVariantManifest.TryReadPackage("{ \"lord\": \"SK_ABBOT\" }", out _, out _, out int radius, out string error), error);
            Assert.AreEqual(3, radius, "Legacy manifests and manifests without the field use 3.");
            Assert.IsTrue(LordVariantManifest.TryReadPackage("{ \"allAi\": true, \"ownerRadius\": 0 }", out _, out _, out radius, out error), error);
            Assert.AreEqual(0, radius);
            Assert.IsTrue(LordVariantManifest.TryReadPackage("{ \"allAi\": true, \"ownerRadius\": 10 }", out _, out _, out radius, out error), error);
            Assert.AreEqual(10, radius);
            foreach (string bad in new[] { "11", "-1", "\"3\"", "2.5" })
            {
                Assert.IsFalse(LordVariantManifest.TryReadPackage("{ \"allAi\": true, \"ownerRadius\": " + bad + " }", out var s, out _, out radius, out error), bad);
                Assert.IsNull(s);
                StringAssert.Contains(error, "ownerRadius");
                Assert.AreEqual(3, radius);
            }
        }

        [TestMethod]
        public void StarLordMeansAllAi()
        {
            Assert.IsTrue(LordVariantManifest.TryReadPackage(@"{ ""lord"": ""*"" }", out var s, out _, out var error), error);
            Assert.IsTrue(s.AllAi);
            Assert.AreEqual(0, s.AiLords.Count);
        }

        [TestMethod]
        public void AtlasFrameNumberFromName()
        {
            const string json = @"{ ""frames"": [
                { ""name"": ""tile_buildings2 1009"", ""rect"": { ""x"": 1, ""y"": 2, ""w"": 3, ""h"": 4 } },
                { ""name"": ""anim_castle-12x"", ""rect"": { ""x"": 5, ""y"": 6, ""w"": 7, ""h"": 8 }, ""pivot"": { ""x"": 0.25, ""y"": 0.75 } } ] }";
            var frames = LordVariantManifest.ReadAtlas(json, "tile_buildings2", _ => Assert.Fail("no warning expected"));
            Assert.AreEqual(2, frames.Count);
            Assert.AreEqual(1009, frames[0].VanillaImage);
            Assert.AreEqual("tile_buildings2", frames[0].Group);
            Assert.AreEqual(1f, frames[0].X); Assert.AreEqual(2f, frames[0].Y);
            Assert.AreEqual(3f, frames[0].W); Assert.AreEqual(4f, frames[0].H);
            Assert.AreEqual(0.5f, frames[0].PivotX); Assert.AreEqual(0.5f, frames[0].PivotY);
            Assert.AreEqual(64f, frames[0].PixelsPerUnit);
            Assert.AreEqual(12, frames[1].VanillaImage);
            Assert.AreEqual(0.25f, frames[1].PivotX); Assert.AreEqual(0.75f, frames[1].PivotY);
        }

        [TestMethod]
        public void AtlasReadsPixelsPerUnit()
        {
            var frames = LordVariantManifest.ReadAtlas(
                @"{ ""pixelsPerUnit"": 32, ""frames"": [ { ""name"": ""g 1"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 1, ""h"": 1 } } ] }",
                "g", _ => { });
            Assert.AreEqual(32f, frames[0].PixelsPerUnit);
        }

        [TestMethod]
        public void AtlasSkipsUnparsableNameWithOneWarning()
        {
            const string json = @"{ ""frames"": [
                { ""name"": ""nonumber"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 1, ""h"": 1 } },
                { ""name"": ""g abc"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 1, ""h"": 1 } },
                { ""name"": ""g 5"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 1, ""h"": 1 } },
                { ""name"": ""g-"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 1, ""h"": 1 } } ] }";
            var warnings = new List<string>();
            var frames = LordVariantManifest.ReadAtlas(json, "g", warnings.Add);
            Assert.AreEqual(1, frames.Count);
            Assert.AreEqual(5, frames[0].VanillaImage);
            Assert.AreEqual(1, warnings.Count);
        }

        [TestMethod]
        public void MalformedAtlasReturnsEmptyWithOneWarning()
        {
            var warnings = new List<string>();
            var frames = LordVariantManifest.ReadAtlas("{ nope", "g", warnings.Add);
            Assert.AreEqual(0, frames.Count);
            Assert.AreEqual(1, warnings.Count);
        }

        [TestMethod]
        public void MalformedPackageJsonReturnsError()
        {
            Assert.IsFalse(LordVariantManifest.TryReadPackage("{ nope", out var s, out var description, out var error));
            Assert.IsNull(s);
            Assert.AreEqual(string.Empty, description);
            Assert.IsFalse(string.IsNullOrEmpty(error));

            Assert.IsFalse(LordVariantManifest.TryReadPackage("[1]", out _, out _, out error));
            Assert.IsFalse(string.IsNullOrEmpty(error));
            Assert.IsFalse(LordVariantManifest.TryReadPackage(@"{ ""cultures"": [""Martian""] }", out _, out _, out error));
            Assert.IsFalse(string.IsNullOrEmpty(error));
            Assert.IsFalse(LordVariantManifest.TryReadPackage(@"{ ""lordGraphicsTypes"": [""x""] }", out _, out _, out error));
            Assert.IsFalse(LordVariantManifest.TryReadPackage(null, out _, out _, out error));
        }
    }
}
