using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class LordVariantRuntimeTests
    {
        private static LordIdentitySources Working(Action onRead = null) => new LordIdentitySources
        {
            CustomLord = p => { onRead?.Invoke(); return "Kahin"; },
            AiLord = p => "SK_ABBOT",
            GraphicsType = p => 7,
            IsAi = p => true,
            Culture = p => LordCulture.NonEuropean
        };

        [TestMethod]
        public void ReaderReturnsFalseWhenApiThrows()
        {
            var warnings = new List<string>();
            int frame = 0;
            var sources = Working();
            sources.AiLord = p => throw new InvalidOperationException("boom");
            var reader = new LordIdentityReader(sources, warnings.Add, () => frame);

            Assert.IsFalse(reader.TryGet(3, out _));
            frame += LordIdentityReader.RetryFrames;
            Assert.IsFalse(reader.TryGet(3, out _));
            Assert.AreEqual(1, warnings.Count, "one warning per player");
            Assert.IsFalse(reader.TryGet(4, out _));
            Assert.AreEqual(2, warnings.Count);
        }

        [TestMethod]
        public void ReaderCachesAndClearResets()
        {
            int reads = 0;
            var reader = new LordIdentityReader(Working(() => reads++), null, () => 0);

            Assert.IsTrue(reader.TryGet(2, out LordIdentity first));
            Assert.IsTrue(reader.TryGet(2, out LordIdentity second));
            Assert.AreEqual(1, reads);
            Assert.AreEqual("Kahin", first.CustomLord);
            Assert.AreEqual("SK_ABBOT", second.AiLord);
            Assert.AreEqual(7, second.GraphicsType);
            Assert.AreEqual(LordCulture.NonEuropean, second.Culture);
            Assert.IsTrue(second.IsAi);

            reader.Clear();
            Assert.IsTrue(reader.TryGet(2, out _));
            Assert.AreEqual(2, reads);
        }

        [TestMethod]
        public void ReaderMapsCulturesAndSkipsGraphicsTypeForHumans()
        {
            Assert.AreEqual(LordCulture.European, LordIdentityReader.CultureOf(APIShared.LordSkin.Bessy));
            Assert.AreEqual(LordCulture.NonEuropean, LordIdentityReader.CultureOf(APIShared.LordSkin.BedouinFemale));
            Assert.AreEqual(LordCulture.Unknown, LordIdentityReader.CultureOf(APIShared.LordSkin.Unknown));

            var sources = Working();
            sources.IsAi = p => false;
            sources.GraphicsType = p => throw new InvalidOperationException("must not be read for humans");
            Assert.IsTrue(new LordIdentityReader(sources, null, () => 0).TryGet(1, out LordIdentity human));
            Assert.AreEqual(-1, human.GraphicsType);
            Assert.IsFalse(human.IsAi);
        }

        private static LordIdentitySources Counting(Action onCall, bool fail = false)
        {
            var s = Working();
            s.IsAi = p => { onCall(); if (fail) throw new InvalidOperationException("boom"); return true; };
            return s;
        }

        [TestMethod]
        public void SourcesCalledOnceWithinRetryWindowOnFailure()
        {
            int calls = 0, frame = 100;
            var reader = new LordIdentityReader(Counting(() => calls++, true), null, () => frame);
            for (int i = 0; i < 50; i++) { Assert.IsFalse(reader.TryGet(1, out _)); frame++; }
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void FailureRetriedAfterWindow()
        {
            int calls = 0, frame = 100;
            var reader = new LordIdentityReader(Counting(() => calls++, true), null, () => frame);
            reader.TryGet(1, out _);
            frame += LordIdentityReader.RetryFrames - 1;
            reader.TryGet(1, out _);
            Assert.AreEqual(1, calls);
            frame++;
            reader.TryGet(1, out _);
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void UnknownCultureReprobedOnlyAfterWindow()
        {
            int calls = 0, frame = 0;
            var culture = LordCulture.Unknown;
            var sources = Counting(() => calls++);
            sources.Culture = p => culture;
            var reader = new LordIdentityReader(sources, null, () => frame);
            Assert.IsTrue(reader.TryGet(5, out LordIdentity before));
            Assert.AreEqual(LordCulture.Unknown, before.Culture);
            culture = LordCulture.European;
            frame = LordIdentityReader.RetryFrames - 1;
            Assert.IsTrue(reader.TryGet(5, out before));
            Assert.AreEqual(LordCulture.Unknown, before.Culture);
            Assert.AreEqual(1, calls);
            frame = LordIdentityReader.RetryFrames;
            Assert.IsTrue(reader.TryGet(5, out LordIdentity after));
            Assert.AreEqual(LordCulture.European, after.Culture);
            frame = 100000;
            reader.TryGet(5, out _);
            Assert.AreEqual(2, calls, "known culture is cached permanently");
        }

        [TestMethod]
        public void ClearDropsCachedFailure()
        {
            int calls = 0, frame = 0;
            var reader = new LordIdentityReader(Counting(() => calls++, true), null, () => frame);
            reader.TryGet(1, out _);
            reader.Clear();
            reader.TryGet(1, out _);
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void HumanIdentityDoesNotNeedAiLord()
        {
            var sources = Working();
            sources.IsAi = p => false;
            sources.AiLord = p => throw new InvalidOperationException("must not be read for humans");
            Assert.IsTrue(new LordIdentityReader(sources, null, () => 0).TryGet(1, out LordIdentity who));
            Assert.AreEqual("Kahin", who.CustomLord);
            Assert.AreEqual(string.Empty, who.AiLord);
        }

        [TestMethod]
        public void FolderPlanReadsPackagePolicyAndSkipsUnusableGroups()
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantPlan_" + Guid.NewGuid().ToString("N"));
            try
            {
                string package = Path.Combine(root, "Abbot");
                foreach (string group in new[] { "tile_churches", "body_swordsman", "body_archer", "no_such_group" })
                {
                    Directory.CreateDirectory(Path.Combine(package, group));
                    File.WriteAllText(Path.Combine(package, group, "atlas.png"), "fixture");
                    File.WriteAllText(Path.Combine(package, group, "atlas.json"), "{}");
                }
                File.WriteAllText(Path.Combine(package, "body_archer", "atlas_m.png"), "fixture");
                File.WriteAllText(Path.Combine(package, "package.json"),
                    @"{ ""aiLords"": ""SK_ABBOT"", ""ownerRadius"": 4, ""priority"": -3, ""replaceExtenderOverrides"": true }");
                string legacy = Path.Combine(root, "Legacy");
                Directory.CreateDirectory(legacy);
                File.WriteAllText(Path.Combine(legacy, "gebaeude.json"), @"{ ""lord"": ""SK_ABBOT"" }");
                var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tile_churches"] = 8,
                    ["body_swordsman"] = 30,
                    ["body_archer"] = 31
                };
                var notes = new List<string>();

                List<LordVariantPackagePlan> plans = LordVariantPackageFolder.Plan(root, groups, notes.Add);

                Assert.AreEqual(1, plans.Count);
                Assert.AreEqual("Abbot", plans[0].Name);
                CollectionAssert.AreEqual(new[] { "SK_ABBOT" }, plans[0].Selector.AiLords.ToArray());
                Assert.AreEqual(4, plans[0].OwnerRadius);
                Assert.AreEqual(-3, plans[0].Priority);
                Assert.IsTrue(plans[0].ReplaceExtenderOverrides);
                CollectionAssert.AreEqual(new[] { "body_archer", "tile_churches" }, plans[0].Groups.Select(g => g.Name).ToArray());
                Assert.IsTrue(plans[0].Groups[0].IsUnit && plans[0].Groups[0].Mask != null);
                Assert.AreEqual(1, notes.Count(n => n.Contains("body_swordsman") && n.Contains("atlas_m.png")));
                Assert.AreEqual(1, notes.Count(n => n.Contains("no_such_group")));
                Assert.AreEqual(2, notes.Count);
            }
            finally { Directory.Delete(root, true); }
        }

        // Unity objects (Texture2D, Sprite) need the native engine and cannot be created in the test host,
        // so the rect/pivot mapping and bounds check are tested on the pure part of the atlas loader.
        [TestMethod]
        public void AtlasFrameMappingDescribesRectPivotAndBounds()
        {
            // 4x2 test image, two 2x2 frames
            var frames = new List<LordVariantFrame>
            {
                new LordVariantFrame("tile_buildings2", 11, 0f, 0f, 2f, 2f, 0.5f, 0.25f, 64f),
                new LordVariantFrame("tile_buildings2", 12, 2f, 0f, 2f, 2f, 0f, 1f, 100f)
            };
            var specs = new Dictionary<int, LordVariantAtlas.SpriteSpec>();
            foreach (var frame in frames) specs[frame.VanillaImage] = LordVariantAtlas.Describe(frame);

            Assert.AreEqual(2, specs.Count);
            Assert.AreEqual(0.25f, specs[11].Pivot.y);
            Assert.AreEqual(64f, specs[11].PixelsPerUnit);
            Assert.AreEqual(2f, specs[12].Rect.x);
            Assert.AreEqual(2f, specs[12].Rect.width);
            Assert.AreEqual(1f, specs[12].Pivot.y);
            Assert.IsTrue(LordVariantAtlas.FitsInto(specs[11], 4, 2));
            Assert.IsTrue(LordVariantAtlas.FitsInto(specs[12], 4, 2));
            Assert.IsFalse(LordVariantAtlas.FitsInto(specs[12], 3, 2));
            Assert.IsFalse(LordVariantAtlas.FitsInto(LordVariantAtlas.Describe(
                new LordVariantFrame("g", 1, 0f, 0f, 0f, 2f, 0.5f, 0.5f, 64f)), 4, 2));
        }
    }
}
