using System.Collections.Generic;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordVariantManifestTests
    {
        [TestMethod]
        public void ReadsSelectorsAndDescription()
        {
            const string json = @"{ ""customLords"": [""Bischof"", ""Abt""], ""aiLords"": [""SK_ABBOT""], ""lordGraphicsTypes"": [2, 7],
                ""cultures"": [""European"", ""nonEuropean""], ""allAi"": true, ""includeHumans"": true, ""description"": ""Ruins"" }";
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out var selector, out var description,
                out _, out _, out _, out var error), error);
            CollectionAssert.AreEqual(new[] { "Bischof", "Abt" }, new List<string>(selector.CustomLords));
            CollectionAssert.AreEqual(new[] { "SK_ABBOT" }, new List<string>(selector.AiLords));
            CollectionAssert.AreEqual(new[] { 2, 7 }, new List<int>(selector.LordGraphicsTypes));
            CollectionAssert.AreEqual(new[] { LordCulture.European, LordCulture.NonEuropean }, new List<LordCulture>(selector.Cultures));
            Assert.IsTrue(selector.AllAi);
            Assert.IsTrue(selector.IncludeHumans);
            Assert.AreEqual("Ruins", description);
        }

        [TestMethod]
        public void PackageDefaultsPreserveOverridesAndLeaveTheRadiusAutomatic()
        {
            const string json = @"{ ""aiLords"": ""SK_ABBOT"" }";
            var warnings = new List<string>();
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out _, out _, out int? radius, out int priority,
                out bool replace, out string error, warnings.Add), error);
            Assert.IsNull(radius, "An absent ownerRadius is chosen by the package from its files.");
            Assert.AreEqual(0, priority);
            Assert.IsFalse(replace);
            Assert.AreEqual(0, warnings.Count);
        }

        [TestMethod]
        [DataRow("0", 0)]
        [DataRow("5", 5)]
        [DataRow("10", 10)]
        public void ReadsExplicitPackagePolicy(string radiusJson, int expected)
        {
            string json = @"{ ""allAi"": true, ""ownerRadius"": " + radiusJson + @", ""priority"": -2, ""replaceExtenderOverrides"": true }";
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out _, out _, out int? radius, out int priority,
                out bool replace, out string error), error);
            Assert.AreEqual(expected, radius);
            Assert.AreEqual(-2, priority);
            Assert.IsTrue(replace);
        }

        [TestMethod]
        public void LegacyFieldNamesAndAnEmptySelectorAreReportedOnce()
        {
            const string json = @"{ ""lord"": ""SK_ABBOT"", ""lordTypen"": [2], ""alleSpieler"": true, ""beschreibung"": ""x"",
                ""customLord"": ""Bischof"", ""lords"": [""SK_RAT""] }";
            var warnings = new List<string>();
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out var selector, out _, out _, out _, out _,
                out string error, warnings.Add), error);
            Assert.AreEqual(0, selector.AiLords.Count + selector.CustomLords.Count + selector.LordGraphicsTypes.Count,
                "Legacy fields stay unread.");
            Assert.AreEqual(2, warnings.Count);
            foreach (string pair in new[] { "\"lord\" (use \"aiLords\")", "\"lords\" (use \"aiLords\")",
                "\"customLord\" (use \"customLords\")", "\"lordTypen\" (use \"lordGraphicsTypes\")",
                "\"alleSpieler\" (use \"includeHumans\")", "\"beschreibung\" (use \"description\")" })
                StringAssert.Contains(warnings[0], pair);
            StringAssert.Contains(warnings[1], "selects no player");
        }

        [TestMethod]
        [DataRow(@"{ ""includeHumans"": true }", true)]
        [DataRow(@"{ ""aiLords"": ""*"" }", false)]
        [DataRow(@"{ ""cultures"": [""European""] }", false)]
        [DataRow(@"{ ""lordGraphicsTypes"": [3] }", false)]
        [DataRow(@"{ ""customLords"": ""Bischof"" }", false)]
        public void EmptySelectorWarnsWithoutRefusing(string json, bool empty)
        {
            var warnings = new List<string>();
            Assert.IsTrue(LordVariantManifest.TryReadPackage(json, out _, out _, out _, out _, out _,
                out string error, warnings.Add), error);
            Assert.AreEqual(empty ? 1 : 0, warnings.Count);
        }

        [TestMethod]
        [DataRow("ownerRadius", "11")]
        [DataRow("ownerRadius", "-1")]
        [DataRow("ownerRadius", "\"3\"")]
        [DataRow("ownerRadius", "2.5")]
        [DataRow("priority", "true")]
        [DataRow("replaceExtenderOverrides", "\"true\"")]
        public void InvalidPolicyRefusesThePackage(string key, string value)
        {
            string json = "{ \"" + key + "\": " + value + " }";
            Assert.IsFalse(LordVariantManifest.TryReadPackage(json, out var selector, out _, out int? radius,
                out int priority, out bool replace, out string error));
            Assert.IsNull(selector);
            StringAssert.Contains(error, key);
            Assert.IsNull(radius);
            Assert.AreEqual(0, priority);
            Assert.IsFalse(replace);
        }

        [TestMethod]
        public void StarLordMeansAllAi()
        {
            Assert.IsTrue(LordVariantManifest.TryReadPackage(@"{ ""aiLords"": ""*"" }", out var selector, out _,
                out _, out _, out _, out var error), error);
            Assert.IsTrue(selector.AllAi);
            Assert.AreEqual(0, selector.AiLords.Count);
        }

        [TestMethod]
        public void AtlasFrameNumberFromName()
        {
            const string json = @"{ ""frames"": [
                { ""name"": ""tile_buildings2 1009"", ""rect"": { ""x"": 1, ""y"": 2, ""w"": 3, ""h"": 4 } },
                { ""name"": ""tile_buildings2-0012x"", ""rect"": { ""x"": 5, ""y"": 6, ""w"": 7, ""h"": 8 }, ""pivot"": { ""x"": 0.25, ""y"": 0.75 } } ] }";
            var frames = LordVariantManifest.ReadAtlas(json, "tile_buildings2", _ => Assert.Fail("no warning expected"));
            Assert.AreEqual(2, frames.Count);
            Assert.AreEqual(1009, frames[0].VanillaImage);
            Assert.AreEqual("tile_buildings2", frames[0].Group);
            Assert.AreEqual(1f, frames[0].X);
            Assert.AreEqual(2f, frames[0].Y);
            Assert.AreEqual(3f, frames[0].W);
            Assert.AreEqual(4f, frames[0].H);
            Assert.AreEqual(0.5f, frames[0].PivotX);
            Assert.AreEqual(0.5f, frames[0].PivotY);
            Assert.AreEqual(64f, frames[0].PixelsPerUnit);
            Assert.AreEqual(12, frames[1].VanillaImage);
            Assert.AreEqual(0.25f, frames[1].PivotX);
            Assert.AreEqual(0.75f, frames[1].PivotY);
        }

        [TestMethod]
        public void GroupsSharingGmFileKeepDistinctFrameKeys()
        {
            const string json = @"{ ""frames"": [
                { ""name"": ""tile_sea_new_01 7"", ""rect"": { ""x"": 0, ""y"": 0, ""w"": 2, ""h"": 2 } },
                { ""name"": ""TILE_SEA_SHORE-007x"", ""rect"": { ""x"": 2, ""y"": 0, ""w"": 2, ""h"": 2 } } ] }";
            var sea = LordVariantManifest.ReadAtlas(json, "tile_sea_new_01", _ => { });
            var shore = LordVariantManifest.ReadAtlas(json, "tile_sea_shore", _ => { });
            Assert.AreEqual(1, sea.Count);
            Assert.AreEqual(1, shore.Count);
            Assert.AreEqual(7, sea[0].VanillaImage);
            Assert.AreEqual(7, shore[0].VanillaImage);
            Assert.AreNotEqual(sea[0].SlotName, shore[0].SlotName);
            Assert.AreEqual(LordVariantFrameNames.Normalize("tile_sea_shore 7"), shore[0].SlotName);
            Assert.AreEqual(2f, shore[0].X);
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
        [DataRow("{ nope")]
        [DataRow("[1]")]
        [DataRow(@"{ ""cultures"": [""Martian""] }")]
        [DataRow(@"{ ""lordGraphicsTypes"": [""x""] }")]
        [DataRow(null)]
        public void MalformedPackageJsonReturnsError(string json)
        {
            Assert.IsFalse(LordVariantManifest.TryReadPackage(json, out var selector, out var description,
                out _, out _, out _, out var error));
            Assert.IsNull(selector);
            Assert.AreEqual(string.Empty, description);
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }
    }
}
