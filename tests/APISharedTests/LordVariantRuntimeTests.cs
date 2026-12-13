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
                Assert.AreEqual(1, notes.Count(n => n.StartsWith("[Legacy] gebaeude.json is no longer read") && n.Contains("package.json")
                    && n.Contains("lord/lords -> aiLords")), "A folder with only gebaeude.json explains the migration.");
                Assert.AreEqual(3, notes.Count);
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void FolderPlanPrefersDdsPerSlotAndKeepsThePngAsFallback()
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantDds_" + Guid.NewGuid().ToString("N"));
            try
            {
                string package = Path.Combine(root, "Abbot");
                string[] names = { "body_archer", "body_crossbowman", "body_swordsman", "body_spearman", "tile_churches" };
                foreach (string group in names)
                {
                    Directory.CreateDirectory(Path.Combine(package, group));
                    File.WriteAllText(Path.Combine(package, group, "atlas.json"), "{}");
                }
                void Put(string group, params string[] files)
                {
                    foreach (string file in files) File.WriteAllText(Path.Combine(package, group, file), "fixture");
                }
                Put("body_archer", "atlas.png", "atlas_m.png", "atlas.dds", "atlas_m.dds"); // both formats: DDS wins, PNG is the fallback
                Put("body_crossbowman", "atlas.dds", "atlas_m.dds");                        // DDS only
                Put("body_swordsman", "atlas.dds", "atlas_m.png");                          // DDS colour, PNG mask
                Put("body_spearman", "atlas.png", "atlas_m.dds");                           // PNG colour, DDS mask
                Put("tile_churches", "atlas.png");                                          // PNG only
                File.WriteAllText(Path.Combine(package, "package.json"), @"{ ""aiLords"": ""SK_ABBOT"" }");
                var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tile_churches"] = 8,
                    ["body_swordsman"] = 30,
                    ["body_archer"] = 31,
                    ["body_crossbowman"] = 32,
                    ["body_spearman"] = 33
                };
                var notes = new List<string>();

                List<LordVariantPackagePlan> plans = LordVariantPackageFolder.Plan(root, groups, notes.Add);

                Assert.AreEqual(1, plans.Count, string.Join(" | ", notes));
                Dictionary<string, LordVariantGroupPlan> planned = plans[0].Groups.ToDictionary(g => g.Name);
                CollectionAssert.AreEquivalent(names, planned.Keys.ToArray());
                string Atlas(string group) => Path.GetFileName(planned[group].AtlasPng);
                string Mask(string group) => planned[group].Mask == null ? null : Path.GetFileName(planned[group].Mask);
                Assert.AreEqual("atlas.dds", Atlas("body_archer"));
                Assert.AreEqual("atlas_m.dds", Mask("body_archer"));
                Assert.AreEqual("atlas.png", Path.GetFileName(planned["body_archer"].AtlasFallback));
                Assert.AreEqual("atlas_m.png", Path.GetFileName(planned["body_archer"].MaskFallback));
                foreach (string single in new[] { "body_crossbowman", "body_swordsman", "body_spearman", "tile_churches" })
                {
                    Assert.IsNull(planned[single].AtlasFallback, single);
                    Assert.IsNull(planned[single].MaskFallback, single);
                }
                Assert.AreEqual("atlas.dds", Atlas("body_crossbowman"));
                Assert.AreEqual("atlas_m.dds", Mask("body_crossbowman"));
                Assert.AreEqual("atlas.dds", Atlas("body_swordsman"));
                Assert.AreEqual("atlas_m.png", Mask("body_swordsman"));
                Assert.AreEqual("atlas.png", Atlas("body_spearman"));
                Assert.AreEqual("atlas_m.dds", Mask("body_spearman"));
                Assert.AreEqual("atlas.png", Atlas("tile_churches"));
                Assert.IsNull(Mask("tile_churches"));
                Assert.AreEqual(0, notes.Count, string.Join(" | ", notes));
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void FolderPlanNamesBothFormatsWhenAnImageIsMissing()
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantDds_" + Guid.NewGuid().ToString("N"));
            try
            {
                string package = Path.Combine(root, "Abbot");
                foreach (string group in new[] { "body_archer", "body_swordsman" })
                {
                    Directory.CreateDirectory(Path.Combine(package, group));
                    File.WriteAllText(Path.Combine(package, group, "atlas.json"), "{}");
                }
                File.WriteAllText(Path.Combine(package, "body_archer", "atlas_m.dds"), "fixture");   // no colour atlas
                File.WriteAllText(Path.Combine(package, "body_swordsman", "atlas.dds"), "fixture"); // no mask
                File.WriteAllText(Path.Combine(package, "package.json"), @"{ ""aiLords"": ""SK_ABBOT"" }");
                var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["body_swordsman"] = 30, ["body_archer"] = 31 };
                var notes = new List<string>();

                List<LordVariantPackagePlan> plans = LordVariantPackageFolder.Plan(root, groups, notes.Add);

                Assert.AreEqual(0, plans.Count);
                Assert.IsTrue(notes.Any(n => n.Contains("body_archer: atlas.png (or atlas.dds) or atlas.json missing")), string.Join(" | ", notes));
                Assert.IsTrue(notes.Any(n => n.Contains("body_swordsman: unit group without team-colour mask atlas_m.png (or atlas_m.dds) skipped")), string.Join(" | ", notes));
                StringAssert.Contains(LordVariantPackageFolder.Unreadable(@"xtlas.dds"), "BC1, BC3 or BC7");
                Assert.AreEqual("", LordVariantPackageFolder.Unreadable(@"xtlas.png"));
            }
            finally { Directory.Delete(root, true); }
        }

        // Stand-in image for the atlas/mask choice: the fixture file holds "WxH" or "unreadable". The engine's Texture2D
        // cannot be created in the test host, so Load's choice is driven through PickPair with the paths the plan resolved.
        private sealed class FakeImage
        {
            internal string Path; internal int W, H; internal bool Released;
        }

        private static FakeImage ReadFake(string path, List<FakeImage> created)
        {
            string text = File.ReadAllText(path).Trim();
            if (text == "unreadable") return null;
            string[] size = text.Split('x');
            var image = new FakeImage { Path = path, W = int.Parse(size[0]), H = int.Parse(size[1]) };
            created.Add(image);
            return image;
        }

        private static (bool ok, FakeImage atlas, FakeImage mask, List<FakeImage> atlases, List<FakeImage> masks, List<string> notes)
            PickFromFolder(Action<string> fill)
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantPick_" + Guid.NewGuid().ToString("N"));
            try
            {
                string group = Path.Combine(root, "pkg", "body_archer");
                Directory.CreateDirectory(group);
                File.WriteAllText(Path.Combine(root, "pkg", "package.json"), @"{ ""aiLords"": ""SK_ABBOT"" }");
                File.WriteAllText(Path.Combine(group, "atlas.json"), "{}");
                fill(group);
                var notes = new List<string>();
                List<LordVariantPackagePlan> plans = LordVariantPackageFolder.Plan(root,
                    new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["body_archer"] = 31 }, notes.Add);
                LordVariantGroupPlan plan = plans.Single().Groups.Single();
                var atlasPaths = new List<string> { plan.AtlasPng };
                if (plan.AtlasFallback != null) atlasPaths.Add(plan.AtlasFallback);
                var maskPaths = new List<string> { plan.Mask };
                if (plan.MaskFallback != null) maskPaths.Add(plan.MaskFallback);
                var atlases = new List<FakeImage>();
                var masks = new List<FakeImage>();
                bool ok = LordVariantPackageFolder.PickPair(atlasPaths, maskPaths,
                    path => ReadFake(path, atlases), path => ReadFake(path, masks),
                    (mask, atlas) => mask != null && mask.W == atlas.W && mask.H == atlas.H,
                    (mask, atlas) => mask.W + "x" + mask.H, atlas => atlas.W + "x" + atlas.H,
                    atlas => atlas.Released = true, mask => mask.Released = true, notes.Add,
                    out FakeImage chosenAtlas, out FakeImage chosenMask, out _, out _);
                return (ok, chosenAtlas, chosenMask, atlases, masks, notes);
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void LoadFallsBackToThePngPairWhenNoMaskFitsTheLargerDdsAtlas()
        {
            // Serp's case: a readable 4096 atlas.dds, a matching 2048 atlas.png + atlas_m.png; the frames fit both.
            var r = PickFromFolder(g =>
            {
                File.WriteAllText(Path.Combine(g, "atlas.dds"), "4096x4096");
                File.WriteAllText(Path.Combine(g, "atlas.png"), "2048x2048");
                File.WriteAllText(Path.Combine(g, "atlas_m.png"), "2048x2048");
            });

            Assert.IsTrue(r.ok, string.Join(" | ", r.notes));
            Assert.AreEqual("atlas.png", Path.GetFileName(r.atlas.Path));
            Assert.AreEqual("atlas_m.png", Path.GetFileName(r.mask.Path));
            Assert.IsTrue(r.atlases.Single(a => a.Path.EndsWith("atlas.dds")).Released, "The unused DDS atlas is freed.");
            Assert.IsFalse(r.atlas.Released);
            Assert.IsFalse(r.mask.Released);
            Assert.AreEqual(1, r.masks.Count, "The mask is loaded once and reused for the second atlas.");
            Assert.IsTrue(r.notes.Any(n => n.Contains("atlas_m.png must be readable and match the atlas size (atlas.dds is 4096x4096, the mask 2048x2048); trying atlas.png instead.")),
                string.Join(" | ", r.notes));
        }

        [TestMethod]
        public void LoadKeepsTheDdsPairAndNeverReadsThePngsWhenItFits()
        {
            var r = PickFromFolder(g =>
            {
                File.WriteAllText(Path.Combine(g, "atlas.dds"), "4096x4096");
                File.WriteAllText(Path.Combine(g, "atlas_m.dds"), "4096x4096");
                File.WriteAllText(Path.Combine(g, "atlas.png"), "2048x2048");
                File.WriteAllText(Path.Combine(g, "atlas_m.png"), "2048x2048");
            });

            Assert.IsTrue(r.ok);
            Assert.AreEqual("atlas.dds", Path.GetFileName(r.atlas.Path));
            Assert.AreEqual("atlas_m.dds", Path.GetFileName(r.mask.Path));
            Assert.AreEqual(1, r.atlases.Count);
            Assert.AreEqual(1, r.masks.Count);
            Assert.AreEqual(0, r.notes.Count, string.Join(" | ", r.notes));
        }

        [TestMethod]
        public void LoadTriesEveryMaskPerAtlasAndLoadsEachMaskOnce()
        {
            // Unreadable mask DDS, oversized atlas DDS: the PNG pair wins after both masks were tried against the DDS atlas.
            var r = PickFromFolder(g =>
            {
                File.WriteAllText(Path.Combine(g, "atlas.dds"), "4096x4096");
                File.WriteAllText(Path.Combine(g, "atlas_m.dds"), "unreadable");
                File.WriteAllText(Path.Combine(g, "atlas.png"), "2048x2048");
                File.WriteAllText(Path.Combine(g, "atlas_m.png"), "2048x2048");
            });

            Assert.IsTrue(r.ok, string.Join(" | ", r.notes));
            Assert.AreEqual("atlas.png", Path.GetFileName(r.atlas.Path));
            Assert.AreEqual("atlas_m.png", Path.GetFileName(r.mask.Path));
            Assert.AreEqual(1, r.masks.Count, "Only the readable mask was created, once.");
            Assert.IsTrue(r.notes.Any(n => n.StartsWith("atlas_m.dds must be readable") && n.Contains("BC1, BC3 or BC7") && n.EndsWith("; trying atlas_m.png.")),
                string.Join(" | ", r.notes));
        }

        [TestMethod]
        public void LoadSkipsTheGroupAndFreesEverythingWhenNoCombinationFits()
        {
            var r = PickFromFolder(g =>
            {
                File.WriteAllText(Path.Combine(g, "atlas.dds"), "4096x4096");
                File.WriteAllText(Path.Combine(g, "atlas.png"), "2048x2048");
                File.WriteAllText(Path.Combine(g, "atlas_m.png"), "1024x1024");
            });

            Assert.IsFalse(r.ok);
            Assert.IsNull(r.atlas);
            Assert.IsNull(r.mask);
            Assert.IsTrue(r.atlases.All(a => a.Released) && r.masks.All(m => m.Released));
            Assert.IsTrue(r.notes.Last().EndsWith("; group skipped."), string.Join(" | ", r.notes));
        }

        [TestMethod]
        public void LoadUsesTheFallbackAtlasWhenTheDdsYieldsNoSprite()
        {
            var r = PickFromFolder(g =>
            {
                File.WriteAllText(Path.Combine(g, "atlas.dds"), "unreadable");
                File.WriteAllText(Path.Combine(g, "atlas.png"), "2048x2048");
                File.WriteAllText(Path.Combine(g, "atlas_m.png"), "2048x2048");
            });

            Assert.IsTrue(r.ok);
            Assert.AreEqual("atlas.png", Path.GetFileName(r.atlas.Path));
            Assert.IsTrue(r.notes.Any(n => n.StartsWith("no sprite could be loaded from atlas.dds") && n.EndsWith("; trying atlas.png instead.")),
                string.Join(" | ", r.notes));
        }

        [TestMethod]
        public void FolderWithOnlyLegacyManifestsExplainsTheMigration()
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantLegacy_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "tile_churches"));
                File.WriteAllText(Path.Combine(root, "gebaeude.json"), @"{ ""lord"": ""SK_ABBOT"" }");
                var notes = new List<string>();
                Assert.AreEqual(0, LordVariantPackageFolder.Plan(root, new Dictionary<string, int> { ["tile_churches"] = 49 }, notes.Add).Count);
                Assert.AreEqual(1, notes.Count, string.Join(" | ", notes));
                StringAssert.Contains(notes[0], "gebaeude.json is no longer read");
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void FolderPlanReadsMasksForTeamColourGroupsAndManifestWarnings()
        {
            string root = Path.Combine(Path.GetTempPath(), "LordVariantMasks_" + Guid.NewGuid().ToString("N"));
            try
            {
                string package = Path.Combine(root, "Mills");
                var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["anim_windmill"] = (int)Enums.GM.GM_WINDMILL_ANIMS,
                    ["anim_stables"] = (int)Enums.GM.GM_STABLE_ANIMS,
                    ["anim_castle"] = (int)Enums.GM.GM_CASTLE_ANIMS,
                    ["tile_churches"] = (int)Enums.GM.GM_CHURCHS
                };
                foreach (string group in groups.Keys)
                {
                    Directory.CreateDirectory(Path.Combine(package, group));
                    File.WriteAllText(Path.Combine(package, group, "atlas.png"), "fixture");
                    File.WriteAllText(Path.Combine(package, group, "atlas.json"), "{}");
                }
                File.WriteAllText(Path.Combine(package, "anim_windmill", "atlas_m.png"), "fixture");
                File.WriteAllText(Path.Combine(package, "anim_castle", "atlas_m.png"), "fixture");
                File.WriteAllText(Path.Combine(package, "package.json"), @"{ ""lords"": [""SK_ABBOT""] }");
                var notes = new List<string>();

                List<LordVariantPackagePlan> plans = LordVariantPackageFolder.Plan(root, groups, notes.Add, LordVariantGmFiles.UsesTeamColour);

                Assert.AreEqual(1, plans.Count, "Warnings do not refuse the package.");
                Assert.IsNull(plans[0].OwnerRadius, "Without ownerRadius the legacy metadata is absent.");
                var byName = plans[0].Groups.ToDictionary(g => g.Name);
                Assert.AreEqual(4, byName.Count, "Team-colour groups without a mask are kept: the paint skips them.");
                Assert.IsNotNull(byName["anim_windmill"].Mask, "A team-colour building animation reads its mask.");
                Assert.IsFalse(byName["anim_windmill"].IsUnit);
                Assert.IsNull(byName["anim_stables"].Mask);
                Assert.IsNull(byName["anim_castle"].Mask, "A mask beside a plain group is ignored.");
                Assert.IsNull(byName["tile_churches"].Mask);
                Assert.AreEqual(1, notes.Count(n => n == "[Mills] anim_stables uses team colour; add atlas_m.png (or atlas_m.dds) or the images are skipped."));
                Assert.AreEqual(1, notes.Count(n => n.StartsWith("[Mills] anim_castle: atlas_m.png ignored")));
                Assert.AreEqual(1, notes.Count(n => n.StartsWith("[Mills] legacy gebaeude.json field(s)") && n.Contains("\"lords\" (use \"aiLords\")")));
                Assert.AreEqual(1, notes.Count(n => n.StartsWith("[Mills] package.json selects no player")));
                Assert.AreEqual(4, notes.Count, string.Join(" | ", notes));
            }
            finally { Directory.Delete(root, true); }
        }

        [TestMethod]
        public void GmFileTableMatchesTheGameMaterials()
        {
            Assert.IsTrue(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_WINDMILL_ANIMS));
            Assert.IsTrue(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_FLAG_ANIMS));
            Assert.IsTrue(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_BODY_SWORDSMAN));
            Assert.IsFalse(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_CASTLE_ANIMS), "anim_castle is plain.");
            Assert.IsFalse(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_BUILDINGS2));
            Assert.IsFalse(LordVariantGmFiles.UsesTeamColour((int)Enums.GM.GM_TREE_OAK), "Trees use the foliage material.");
            Assert.IsFalse(LordVariantGmFiles.UsesTeamColour(1023));
            Assert.IsTrue(LordVariantGmFiles.IsUnitFile((int)Enums.GM.GM_BODY_SIEGE_TOWER), "Plain body files are unit files too.");
            Assert.IsTrue(LordVariantGmFiles.IsUnitFile((int)Enums.GM.GM_ANIM_MISSILE_FIRE), "body_missile_fire is a body group.");
            Assert.IsFalse(LordVariantGmFiles.IsUnitFile((int)Enums.GM.GM_WINDMILL_ANIMS));
            Assert.IsFalse(LordVariantGmFiles.IsUnitFile((int)Enums.GM.GM_PILLARS));
        }

        private static readonly UnityEngine.Sprite Art = (UnityEngine.Sprite)System.Runtime.Serialization.FormatterServices
            .GetUninitializedObject(typeof(UnityEngine.Sprite));

        // Building (churches), body (swordsman) and both; explicit radii always win.
        [TestMethod]
        [DataRow(new[] { (int)Enums.GM.GM_CHURCHS }, null, 0)]
        [DataRow(new[] { (int)Enums.GM.GM_BODY_SWORDSMAN }, null, 0)]
        [DataRow(new[] { (int)Enums.GM.GM_BODY_SWORDSMAN, (int)Enums.GM.GM_WINDMILL_ANIMS }, null, 0)]
        [DataRow(new[] { (int)Enums.GM.GM_BODY_SWORDSMAN, (int)Enums.GM.GM_CHURCHS }, null, 0)]
        [DataRow(new[] { (int)Enums.GM.GM_CHURCHS }, 0, 0)]
        [DataRow(new[] { (int)Enums.GM.GM_BODY_SWORDSMAN }, 5, 5)]
        [DataRow(new[] { (int)Enums.GM.GM_CHURCHS }, 5, 5)]
        public void LegacyOwnerRadiusDefaultsToZero(int[] files, int? explicitRadius, int expected)
        {
            var sprites = files.ToDictionary(f => (f, 1), _ => Art);
            var selector = new LordVariantSelector(allAi: true);
            Assert.AreEqual(expected, new LordVariantPackage("code", selector, sprites, ownerRadius: explicitRadius).OwnerRadius);
            var atlas = files.ToDictionary(f => (f, "group 1"), _ => Art);
            Assert.AreEqual(expected, new LordVariantPackage("folder", selector, atlas, null, explicitRadius, 0, false).OwnerRadius,
                "Folder packages use the same rule.");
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
