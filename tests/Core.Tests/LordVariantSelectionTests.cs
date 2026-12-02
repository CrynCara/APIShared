using System.Linq;
using APIShared.Presentation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Core.Tests
{
    [TestClass]
    public class LordVariantSelectionTests
    {
        private sealed class Pkg
        {
            public string Name; public LordVariantSelector Selector;
            public override string ToString() => Name;
        }

        private static Pkg P(string name, LordVariantSelector s) => new Pkg { Name = name, Selector = s };
        private static string[] Names(System.Collections.Generic.IReadOnlyList<Pkg> l) => l.Select(p => p.Name).ToArray();
        private static string[] Order(Pkg[] pkgs, LordIdentity who) =>
            Names(LordVariantSelection.Order(pkgs, p => p.Selector, who));

        [TestMethod]
        public void CustomLordBeatsAiLord()
        {
            var a = P("A", new LordVariantSelector(customLords: new[] { "Bischof" }));
            var b = P("B", new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }));
            // Custom stage matches A; the AI-lord stage is skipped because a custom name is set.
            CollectionAssert.AreEqual(new[] { "A" }, Order(new[] { b, a }, new LordIdentity("Bischof", "SK_ABBOT", 0, LordCulture.European, true)));
            // Without a custom name the AI-lord stage applies.
            CollectionAssert.AreEqual(new[] { "B" }, Order(new[] { a, b }, new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true)));
        }

        [TestMethod]
        public void AiLordStageSkippedWhenCustomLordSet()
        {
            var p = P("P", new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }));
            Assert.AreEqual(0, Order(new[] { p }, new LordIdentity("X", "SK_ABBOT", 0, LordCulture.European, true)).Length);
        }

        [TestMethod]
        public void GraphicsTypeOnlyForAi()
        {
            var p = P("P", new LordVariantSelector(lordGraphicsTypes: new[] { 7 }));
            CollectionAssert.AreEqual(new[] { "P" }, Order(new[] { p }, new LordIdentity("", "", 7, LordCulture.Unknown, true)));
            Assert.AreEqual(0, Order(new[] { p }, new LordIdentity("", "", 7, LordCulture.Unknown, false)).Length);
        }

        [TestMethod]
        public void AllAiNeedsIncludeHumansForHumans()
        {
            var ai = P("AiOnly", new LordVariantSelector(allAi: true));
            var all = P("All", new LordVariantSelector(allAi: true, includeHumans: true));
            var human = new LordIdentity("", "", -1, LordCulture.Unknown, false);
            var bot = new LordIdentity("", "", -1, LordCulture.Unknown, true);
            CollectionAssert.AreEqual(new[] { "All" }, Order(new[] { ai, all }, human));
            CollectionAssert.AreEqual(new[] { "AiOnly", "All" }, Order(new[] { ai, all }, bot));
        }

        [TestMethod]
        public void SamePackageAppearsOnce()
        {
            var p = P("P", new LordVariantSelector(customLords: new[] { "Bischof" }, lordGraphicsTypes: new[] { 3 }, allAi: true));
            CollectionAssert.AreEqual(new[] { "P" }, Order(new[] { p }, new LordIdentity("Bischof", "SK_ABBOT", 3, LordCulture.European, true)));
        }

        [TestMethod]
        public void TwoMatchingPackagesKeepRegistrationOrder()
        {
            var a = P("A", new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }));
            var b = P("B", new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }));
            var who = new LordIdentity("", "SK_ABBOT", 0, LordCulture.European, true);
            CollectionAssert.AreEqual(new[] { "A", "B" }, Order(new[] { a, b }, who));
            CollectionAssert.AreEqual(new[] { "B", "A" }, Order(new[] { b, a }, who));
        }

        [TestMethod]
        public void StagesAreOrderedCustomAiLordTypeCultureAllAi()
        {
            var all = P("All", new LordVariantSelector(allAi: true));
            var type = P("Type", new LordVariantSelector(lordGraphicsTypes: new[] { 3 }));
            var lord = P("Lord", new LordVariantSelector(aiLords: new[] { "SK_ABBOT" }));
            var culture = P("Culture", new LordVariantSelector(cultures: new[] { LordCulture.European }));
            var who = new LordIdentity("", "SK_ABBOT", 3, LordCulture.European, true);
            CollectionAssert.AreEqual(new[] { "Lord", "Type", "Culture", "All" }, Order(new[] { all, culture, type, lord }, who));
        }

        [TestMethod]
        public void CultureStageMatchesBetweenTypeAndAllAi()
        {
            var all = P("All", new LordVariantSelector(allAi: true));
            var cul = P("Cul", new LordVariantSelector(cultures: new[] { LordCulture.European }));
            var type = P("Type", new LordVariantSelector(lordGraphicsTypes: new[] { 3 }));
            var who = new LordIdentity("", "", 3, LordCulture.European, true);
            CollectionAssert.AreEqual(new[] { "Type", "Cul", "All" }, Order(new[] { all, cul, type }, who));
        }

        [TestMethod]
        public void CultureUnknownNeverMatches()
        {
            var p = P("P", new LordVariantSelector(cultures: new[] { LordCulture.Unknown, LordCulture.European }));
            Assert.AreEqual(0, Order(new[] { p }, new LordIdentity("", "", 0, LordCulture.Unknown, true)).Length);
        }

        [TestMethod]
        public void CultureForHumansNeedsIncludeHumans()
        {
            var no = P("No", new LordVariantSelector(cultures: new[] { LordCulture.European }));
            var yes = P("Yes", new LordVariantSelector(cultures: new[] { LordCulture.European }, includeHumans: true));
            var human = new LordIdentity("", "", -1, LordCulture.European, false);
            CollectionAssert.AreEqual(new[] { "Yes" }, Order(new[] { no, yes }, human));
        }

        [TestMethod]
        public void MatchingIsOrdinalAndCaseSensitive()
        {
            var p = P("P", new LordVariantSelector(customLords: new[] { "Bischof" }));
            Assert.AreEqual(0, Order(new[] { p }, new LordIdentity("bischof", "", 0, LordCulture.Unknown, true)).Length);
        }
    }
}
