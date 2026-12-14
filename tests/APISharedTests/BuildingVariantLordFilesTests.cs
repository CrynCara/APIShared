using System.Collections.Generic;
using APIShared.Buildings.Variants;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class BuildingVariantLordFilesTests
    {
        [TestMethod]
        public void EntriesAreReadAtTopLevelAndInsideLord()
        {
            string json = "{ \"lord\": { \"min_tax\": 4, \"building_variants\": [ { \"variant\": \"xcara.sultansbarracks:sultans-barracks\", " +
                "\"replaces\": \"STRUCT_BARRACKS_STONE\", \"nth\": 2 }, {\"replaces\":\"MAPPER_INN\",\"variant\":\"mod.guid:bazaar:a\"} ] } }";
            var problems = new List<string>();
            var entries = BuildingVariantLordFiles.Parse(json, problems);
            Assert.AreEqual(0, problems.Count, string.Join("; ", problems));
            Assert.AreEqual(2, entries.Count);
            Assert.AreEqual("xcara.sultansbarracks", entries[0].Owner);
            Assert.AreEqual("sultans-barracks", entries[0].Id);
            Assert.AreEqual("STRUCT_BARRACKS_STONE", entries[0].Replaces);
            Assert.AreEqual(2, entries[0].Nth);
            Assert.AreEqual("mod.guid", entries[1].Owner, "the key splits at the first colon");
            Assert.AreEqual("bazaar:a", entries[1].Id);
            Assert.AreEqual(1, entries[1].Nth, "nth defaults to 1");

            entries = BuildingVariantLordFiles.Parse("{ \"building_variants\": [], \"lord\": {} }", problems);
            Assert.AreEqual(0, entries.Count);
            Assert.AreEqual(0, BuildingVariantLordFiles.Parse("{ \"lord\": { \"defensive_troops\": [1, 2] } }", problems).Count);
            Assert.AreEqual(0, problems.Count);
        }

        [TestMethod]
        public void InvalidEntriesAreSkippedWithAReason()
        {
            string json = "{ \"building_variants\": [ { \"variant\": \"nocolon\", \"replaces\": \"BARRACKS_STONE\" }, " +
                "{ \"variant\": \"a:b\" }, { \"variant\": \"a:b\", \"replaces\": \"BARRACKS_STONE\", \"nth\": 0 }, " +
                "{ \"variant\": \"a:b\", \"replaces\": \"BARRACKS_STONE\", \"nth\": 3 } ] }";
            var problems = new List<string>();
            var entries = BuildingVariantLordFiles.Parse(json, problems);
            Assert.AreEqual(1, entries.Count);
            Assert.AreEqual(3, entries[0].Nth);
            Assert.AreEqual(3, problems.Count, string.Join("; ", problems));

            problems.Clear();
            Assert.AreEqual(0, BuildingVariantLordFiles.Parse("{ \"building_variants\": 5 }", problems).Count);
            Assert.AreEqual(1, problems.Count);
        }

        [TestMethod]
        public void StructuresResolveFromStructAndMapperNames()
        {
            Assert.IsTrue(BuildingVariantLordFiles.TryResolveStructure("STRUCT_BARRACKS_STONE", out eStructs a));
            Assert.AreEqual(eStructs.STRUCT_BARRACKS_STONE, a);
            Assert.IsTrue(BuildingVariantLordFiles.TryResolveStructure("MAPPER_BARRACKS_STONE", out eStructs b));
            Assert.AreEqual(eStructs.STRUCT_BARRACKS_STONE, b);
            Assert.IsTrue(BuildingVariantLordFiles.TryResolveStructure("barracks_wood", out eStructs c));
            Assert.AreEqual(eStructs.STRUCT_BARRACKS_WOOD, c);
            Assert.IsTrue(BuildingVariantLordFiles.TryResolveStructure("MAPPER_STORES", out eStructs d), "a mapper name whose structure is named differently");
            Assert.AreEqual(eStructs.STRUCT_GOODS_YARD, d);
            Assert.IsTrue(BuildingVariantLordFiles.TryResolveStructure("9", out eStructs e));
            Assert.AreEqual(eStructs.STRUCT_BARRACKS_STONE, e);
            Assert.IsFalse(BuildingVariantLordFiles.TryResolveStructure("STRUCT_NULL", out _));
            Assert.IsFalse(BuildingVariantLordFiles.TryResolveStructure("NO_SUCH_THING", out _));
            Assert.IsFalse(BuildingVariantLordFiles.TryResolveStructure("", out _));
            Assert.AreEqual(eStructs.STRUCT_BARRACKS_STONE, BuildingVariantLordFiles.StructureOf((int)eMappers.MAPPER_BARRACKS_STONE));
            Assert.AreEqual(eStructs.STRUCT_NULL, BuildingVariantLordFiles.StructureOf(0));
        }

        [TestMethod]
        public void TheNthStepOfTheStructureIsFound()
        {
            var steps = new[] { eStructs.STRUCT_HOVEL, eStructs.STRUCT_BARRACKS_STONE, eStructs.STRUCT_TOWER, eStructs.STRUCT_BARRACKS_STONE };
            eStructs Of(int step) => steps[step - 1];
            Assert.AreEqual(2, BuildingVariantLordFiles.FindStep(steps.Length, Of, eStructs.STRUCT_BARRACKS_STONE, 1, out int count));
            Assert.AreEqual(2, count);
            Assert.AreEqual(4, BuildingVariantLordFiles.FindStep(steps.Length, Of, eStructs.STRUCT_BARRACKS_STONE, 2, out _));
            Assert.AreEqual(0, BuildingVariantLordFiles.FindStep(steps.Length, Of, eStructs.STRUCT_BARRACKS_STONE, 3, out count));
            Assert.AreEqual(2, count);
            Assert.AreEqual(0, BuildingVariantLordFiles.FindStep(steps.Length, Of, eStructs.STRUCT_BARRACKS_WOOD, 1, out count));
            Assert.AreEqual(0, count);
        }
    }
}
