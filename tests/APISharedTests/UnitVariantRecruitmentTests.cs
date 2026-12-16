using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using APIShared;
using APIShared.Units;
using Native = APIShared.Units.AiMilitary.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitVariantRecruitmentTests
    {
        [TestMethod]
        public void RecruitmentValuesAreValidatedAndCopied()
        {
            Assert.IsFalse(new UnitVariantValues { RecruitBuilding = "nocolon" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitBuilding = ":id" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitBuilding = "owner:" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGold = -1 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGold = UnitVariantValues.MaximumRecruitCost + 1 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGoods = new[] { new UnitVariantGoodsCost(eGoods.STORED_GOLD, 1) } }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGoods = new[] { new UnitVariantGoodsCost(eGoods.STORED_NULL, 1) } }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGoods = new[] { new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 0) } }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGoods = new[] {
                new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 1), new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 2) } }.Validate(out _));

            var goods = new List<UnitVariantGoodsCost> { new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 1), new UnitVariantGoodsCost(eGoods.STORED_METAL_ARMOUR, 2) };
            var row = new UnitVariantValues { RecruitBuilding = "mod.guid:barracks", RecruitGold = 60, RecruitGoods = goods };
            Assert.IsTrue(row.Validate(out string reason), reason);
            Assert.IsFalse(row.IsEmpty);
            Assert.IsTrue(new UnitVariantValues { RecruitGoods = new UnitVariantGoodsCost[0] }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { RecruitGoods = new UnitVariantGoodsCost[0] }.IsEmpty, "an empty goods list is a value (free of goods)");
            var copy = row.Copy();
            goods.Clear();
            Assert.AreEqual(2, copy.RecruitGoods.Count, "the copy keeps its own goods list");
            Assert.AreEqual(60, copy.RecruitGold);
            Assert.AreEqual("mod.guid:barracks", copy.RecruitBuilding);
            Assert.IsTrue(new UnitVariantValues().IsEmpty);
        }

        [TestMethod]
        public void BuildingKeySplitsAtTheFirstColon()
        {
            Assert.IsTrue(UnitVariantValues.TrySplitBuildingKey("xcara.sultansbarracks:stone:a", out string owner, out string id));
            Assert.AreEqual("xcara.sultansbarracks", owner);
            Assert.AreEqual("stone:a", id);
            Assert.IsFalse(UnitVariantValues.TrySplitBuildingKey(null, out _, out _));
        }

        [TestMethod]
        public void AffordabilityChecksGoldThenGoods()
        {
            var stock = new Dictionary<eGoods, int> { [eGoods.STORED_SWORDS] = 1, [eGoods.STORED_METAL_ARMOUR] = 0 };
            Func<eGoods, int> read = g => stock.TryGetValue(g, out int n) ? n : 0;
            var goods = new[] { new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 1), new UnitVariantGoodsCost(eGoods.STORED_METAL_ARMOUR, 1) };
            Assert.AreEqual(UnitVariantRecruitCosts.RefuseGold, UnitVariantRecruitCosts.CheckAffordable(59, read, 60, goods, out _));
            Assert.AreEqual(UnitVariantRecruitCosts.RefuseGoods, UnitVariantRecruitCosts.CheckAffordable(60, read, 60, goods, out eGoods missing));
            Assert.AreEqual(eGoods.STORED_METAL_ARMOUR, missing);
            stock[eGoods.STORED_METAL_ARMOUR] = 1;
            Assert.AreEqual(0, UnitVariantRecruitCosts.CheckAffordable(60, read, 60, goods, out _));
            Assert.AreEqual(0, UnitVariantRecruitCosts.CheckAffordable(0, read, null, null, out _), "no own costs: the game decides");
        }

        [TestMethod]
        public void GoodsAreExchangedAgainstWhatTheGameTook()
        {
            var taken = new int[UnitVariantRecruitCosts.GoodsCount];
            taken[(int)eGoods.STORED_PIKES] = 1; taken[(int)eGoods.STORED_METAL_ARMOUR] = 1;
            int[] net = UnitVariantRecruitCosts.NetGoods(new[] {
                new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 1), new UnitVariantGoodsCost(eGoods.STORED_METAL_ARMOUR, 1) }, taken);
            Assert.AreEqual(-1, net[(int)eGoods.STORED_PIKES], "the carrier's pike is given back");
            Assert.AreEqual(0, net[(int)eGoods.STORED_METAL_ARMOUR], "shared good: nothing changes");
            Assert.AreEqual(1, net[(int)eGoods.STORED_SWORDS]);
            Assert.IsTrue(UnitVariantRecruitCosts.NetGoods(null, taken).All(n => n == 0), "null keeps the game's goods");
            int[] free = UnitVariantRecruitCosts.NetGoods(new UnitVariantGoodsCost[0], taken);
            Assert.AreEqual(-1, free[(int)eGoods.STORED_PIKES]);
            Assert.AreEqual(-1, free[(int)eGoods.STORED_METAL_ARMOUR]);
        }

        [TestMethod]
        public void GoldReplacesTheNativePrice()
        {
            Assert.AreEqual(40, UnitVariantRecruitCosts.GoldAfter(100, 80, 60));
            Assert.AreEqual(20, UnitVariantRecruitCosts.GoldAfter(100, 80, null));
            Assert.IsTrue(UnitVariantRecruitCosts.TryDifference(100, g => 0, 80, new int[UnitVariantRecruitCosts.GoodsCount], 60, null,
                out long after, out _, out _));
            Assert.AreEqual(120, after, "a cheaper variant refunds the difference");
            Assert.IsFalse(UnitVariantRecruitCosts.TryDifference(10, g => 0, 80, new int[UnitVariantRecruitCosts.GoodsCount], 100, null,
                out _, out _, out _), "never below zero");
            Assert.IsFalse(UnitVariantRecruitCosts.TryDifference(100, g => 0, 80, new int[UnitVariantRecruitCosts.GoodsCount], null,
                new[] { new UnitVariantGoodsCost(eGoods.STORED_SWORDS, 1) }, out _, out _, out _));
        }

        [TestMethod]
        public void ShareIsDeterministicAndProportional()
        {
            int hits = 0;
            for (int count = 0; count < 9; count++) if (UnitVariantRecruitCosts.SharePick(count, 1, 3, out _)) hits++;
            Assert.AreEqual(3, hits);
            var picks = Enumerable.Range(0, 4).Select(c => UnitVariantRecruitCosts.SharePick(c, 2, 2, out int p) ? p : -1).ToArray();
            CollectionAssert.AreEqual(new[] { 0, 1, 0, 1 }, picks);
            Assert.IsFalse(UnitVariantRecruitCosts.SharePick(0, 0, 3, out _));
            Assert.IsFalse(UnitVariantRecruitCosts.SharePick(0, 1, 0, out _));
        }

        [TestMethod]
        public void BuildingChoiceIsTheLowestMatchingId()
        {
            Assert.AreEqual(0, UnitVariantRecruitCosts.PickBuilding(new (int, bool)[0]));
            Assert.AreEqual(0, UnitVariantRecruitCosts.PickBuilding(new[] { (12, false) }));
            Assert.AreEqual(7, UnitVariantRecruitCosts.PickBuilding(new[] { (12, true), (3, false), (7, true) }));
        }

        // The audited entries, the stored building argument and the European goods rows match the installed CrusaderDE.dll.
        [TestMethod]
        public void InstalledImageMatchesTheAuditedRecruitment()
        {
            string path = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            byte[] file = File.ReadAllBytes(path);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                Assert.AreEqual(ApiSharedRuntime.SupportedHash, BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""));
            byte[] image = MapImage(file);
            CollectionAssert.AreEqual(UnitVariantRecruitNative.GoldEntry,
                image.Skip(UnitVariantRecruitNative.GoldRva).Take(UnitVariantRecruitNative.GoldEntry.Length).ToArray());
            CollectionAssert.AreEqual(UnitVariantRecruitNative.EuropeanEntry,
                image.Skip(UnitVariantRecruitNative.EuropeanRva).Take(UnitVariantRecruitNative.EuropeanEntry.Length).ToArray());
            // 0x181A06 mov r13d, r8d (building argument) ... 0x181DD0 mov [rsi+0x990], r13w (target building of the recruit).
            CollectionAssert.AreEqual(new byte[] { 0x45, 0x8B, 0xE8 }, image.Skip(0x181A06).Take(3).ToArray());
            CollectionAssert.AreEqual(new byte[] { 0x66, 0x44, 0x89, 0xAE, 0x90, 0x09, 0, 0 }, image.Skip(0x181DD0).Take(8).ToArray());
            // Goods rows: archer bows; pikeman pikes + metal armour; knight swords + metal armour and the horse flag.
            int Row(int type, int column) => BitConverter.ToInt32(image, UnitVariantRecruitment.EuropeanGoodsRva + (type - 22) * 16 + column * 4);
            Assert.AreEqual((int)eGoods.STORED_BOWS, Row(22, 0));
            Assert.AreEqual((int)eGoods.STORED_PIKES, Row(25, 0));
            Assert.AreEqual((int)eGoods.STORED_METAL_ARMOUR, Row(25, 1));
            Assert.AreEqual((int)eGoods.STORED_SWORDS, Row(28, 0));
            Assert.AreEqual(-1, Row(28, 3));
        }

        [TestMethod]
        public void AdmissionFollowsTheNativeBuildingRead()
        {
            Assert.AreEqual(0x1FC, UnitVariantAdmissionRules.NativeBuildingOffset(30), "engineer");
            Assert.AreEqual(0x1FC, UnitVariantAdmissionRules.NativeBuildingOffset(29), "ladderman");
            Assert.AreEqual(0x224, UnitVariantAdmissionRules.NativeBuildingOffset(5), "tunneler");
            Assert.AreEqual(-1, UnitVariantAdmissionRules.NativeBuildingOffset(37), "type 37 asks 0xBD320");
            Assert.AreEqual(0x15C, UnitVariantAdmissionRules.NativeBuildingOffset(22), "archer: barracks");
            Assert.AreEqual(0x15C, UnitVariantAdmissionRules.NativeBuildingOffset(69));
            Assert.AreEqual(0x24C, UnitVariantAdmissionRules.NativeBuildingOffset(70), "Arabian: mercenary post");
            Assert.AreEqual(0x24C, UnitVariantAdmissionRules.NativeBuildingOffset(77));
            Assert.AreEqual(0x29C, UnitVariantAdmissionRules.NativeBuildingOffset(78), "Bedouin: palisade");
            Assert.AreEqual(0x29C, UnitVariantAdmissionRules.NativeBuildingOffset(83));
            Assert.IsTrue(UnitVariantAdmissionRules.Admits(83, false), "gold types store the building argument only");
            Assert.IsTrue(UnitVariantAdmissionRules.Admits(30, false));
            Assert.IsFalse(UnitVariantAdmissionRules.Admits(22, false), "European types need the parade target hook");
            Assert.IsTrue(UnitVariantAdmissionRules.Admits(28, true));
            Assert.IsFalse(UnitVariantAdmissionRules.Admits(37, true));
            Assert.IsFalse(UnitVariantAdmissionRules.Admits(0, true));
        }

        // 0x40740 reads the building slot of the requested type from the player block and tests it at 0x40BF3 (raid admission span).
        [TestMethod]
        public void InstalledImageMatchesTheAuditedBuildingRead()
        {
            string path = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            byte[] image = MapImage(File.ReadAllBytes(path));
            const int block = 0x379ADD0;
            // mov eax, [rsi+rdx+disp32] (8B 84 16 disp32) for engineer, tunneler, below 70, 70..77 and 78+.
            foreach (var (rva, type) in new[] { (0x40B91, 30), (0x40BAD, 5), (0x40BD5, 22), (0x40BE3, 70), (0x40BEC, 83) })
            {
                CollectionAssert.AreEqual(new byte[] { 0x8B, 0x84, 0x16 }, image.Skip(rva).Take(3).ToArray(), "load at 0x" + rva.ToString("X"));
                Assert.AreEqual(block + UnitVariantAdmissionRules.NativeBuildingOffset(type), BitConverter.ToInt32(image, rva + 3), "slot of type " + type);
            }
            CollectionAssert.AreEqual(APIShared.Units.AiMilitary.Native.AiRaidAdmissionNative.RecruitBytes,
                image.Skip(APIShared.Units.AiMilitary.Native.AiRaidAdmissionNative.RecruitRva)
                    .Take(APIShared.Units.AiMilitary.Native.AiRaidAdmissionNative.RecruitBytes.Length).ToArray());
            // Defence (0x409F9) and raid (0x40AE1) cursors are stored as entry + 1 before the type test.
            CollectionAssert.AreEqual(new byte[] { 0x89, 0x84, 0x16 }, image.Skip(0x409F9).Take(3).ToArray());
            Assert.AreEqual(block + 0x3100, BitConverter.ToInt32(image, 0x409F9 + 3));
            CollectionAssert.AreEqual(new byte[] { 0x89, 0x84, 0x16 }, image.Skip(0x40AE1).Take(3).ToArray());
            Assert.AreEqual(block + 0x3104, BitConverter.ToInt32(image, 0x40AE1 + 3));
        }

        // Every source of an AI recruit maps to exactly one lord-file field and position (UnitVariantRecruitSlots).
        [TestMethod]
        public void RecordedRecruitsAreLocatedSlotExactly()
        {
            const int main = Native.AiRaidAdmissionNative.ContextRecruitment;
            void Is(string field, int index, int kind, bool moat, int pass, int subrole, int defence, int raid, int wall, string why)
            {
                Assert.IsTrue(UnitVariantRecruitSlots.TryLocate(kind, moat, pass, subrole, defence, raid, wall, out string f, out int i), why);
                Assert.AreEqual(field, f, why);
                Assert.AreEqual(index, i, why);
            }
            Is("defensive_troops", 2, main, false, 0, 0x99, 3, 7, 9, "defence pass: cursor - 1");
            Is("harrasment_troops", 0, main, false, 1, 0x99, 3, 1, 9, "raid pass: cursor - 1");
            Is("harrasment_troops", 7, main, false, 1, 0x99, 3, 8, 9, "last raid entry");
            Is("moat_digger_type", 0, main, true, 0, 0x99, 3, 1, 9, "moat work in the defence pass");
            Is("moat_digger_type", 0, main, true, 2, 0x14, 3, 1, 9, "moat work wins over the siege pass");
            Is("siege_moat_troop", 0, main, false, 2, 0xB, 0, 0, 0, "subrole 0xB");
            Is("siege_herring_troop", 0, main, false, 2, 0xD, 0, 0, 0, "subrole 0xD");
            Is("siege_storm_troop", 0, main, false, 2, 0x10, 0, 0, 0, "subrole 0x10");
            Is("siege_cover_troop", 0, main, false, 2, 0x11, 0, 0, 0, "subrole 0x11");
            Is("siege_shock_troop", 0, main, false, 2, 0x12, 0, 0, 0, "subrole 0x12");
            Is("siege_reserve_troop", 0, main, false, 2, 0x13, 0, 0, 0, "subrole 0x13");
            Is("siege_wall_troops", 0, main, false, 2, 0x14, 5, 5, 1, "wall list: cursor - 1");
            Is("siege_wall_troops", 23, main, false, 2, 0x14, 5, 5, 24, "last wall entry");
            Is("bodyguard_type", 0, Native.AiRaidAdmissionNative.ContextBodyguard, false, 2, 0x14, 0, 0, 0, "0x40230");
            Is("economy_protection_type", 0, Native.AiRaidAdmissionNative.ContextEconomyProtection, true, 1, 0, 0, 0, 0, "0x40430");
            foreach (int fixedType in new[] { 0xA, 0xC, 0xE, 0xF })
                Is(null, 0, main, false, 2, fixedType, 0, 0, 0, "fixed siege type 0x" + fixedType.ToString("X"));
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(main, false, 0, 0, 0, 0, 0, out _, out _), "defence cursor 0");
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(main, false, 1, 0, 0, 9, 0, out _, out _), "raid cursor beyond the list");
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(main, false, 2, 0x14, 0, 0, 25, out _, out _), "wall cursor beyond the list");
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(main, false, 2, 0x15, 0, 0, 0, out _, out _), "unknown subrole");
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(main, false, 3, 0xB, 1, 1, 1, out _, out _), "unknown pass");
            Assert.IsFalse(UnitVariantRecruitSlots.TryLocate(0, false, 0, 0, 1, 1, 1, out _, out _), "no record");
        }

        [TestMethod]
        public void RolesAndAdmissionSlotsCoverEveryField()
        {
            Assert.AreEqual("defensive_troops", UnitVariantRecruitSlots.FieldOfRole(1));
            Assert.AreEqual("defensive_troops", UnitVariantRecruitSlots.FieldOfRole(4), "wall defenders come from the defence list");
            Assert.AreEqual("harrasment_troops", UnitVariantRecruitSlots.FieldOfRole(2));
            Assert.AreEqual("moat_digger_type", UnitVariantRecruitSlots.FieldOfRole(5));
            Assert.AreEqual("economy_protection_type", UnitVariantRecruitSlots.FieldOfRole(6));
            Assert.AreEqual("bodyguard_type", UnitVariantRecruitSlots.FieldOfRole(7));
            Assert.AreEqual("siege_shock_troop", UnitVariantRecruitSlots.FieldOfRole(0x12));
            Assert.AreEqual("siege_reserve_troop", UnitVariantRecruitSlots.FieldOfRole(0x13), "0x13 is the reserve, not the wall list");
            Assert.AreEqual("siege_wall_troops", UnitVariantRecruitSlots.FieldOfRole(0x14));
            Assert.IsNull(UnitVariantRecruitSlots.FieldOfRole(0xA), "engineer");
            Assert.IsNull(UnitVariantRecruitSlots.FieldOfRole(3));

            // Each lord-file troop entry the game reads has its own slot inside the native row; nothing else has one.
            var slots = new HashSet<int>();
            foreach (string field in UnitVariantLordFiles.ListFields.Concat(UnitVariantLordFiles.SingleFields))
            {
                int length = field == "siege_wall_troops" ? 24 : UnitVariantLordFiles.ListFields.Contains(field) ? 8 : 1;
                for (int i = 0; i < length; i++)
                {
                    int slot = UnitVariantRecruitSlots.AdmissionSlot(field, i);
                    Assert.IsTrue(slot >= 0 && slot < Native.AiRaidAdmissionNative.VariantSlots, field + "[" + i + "]");
                    Assert.IsTrue(slots.Add(slot), "slot " + slot + " twice");
                }
                Assert.AreEqual(-1, UnitVariantRecruitSlots.AdmissionSlot(field, length), field + " past its end");
                Assert.IsTrue(UnitVariantRecruitSlots.AdmittedFields.Contains(field), field + " published");
            }
            Assert.AreEqual(8 + 8 + 24 + 9, slots.Count);
            Assert.AreEqual(-1, UnitVariantRecruitSlots.AdmissionSlot("siege_eng_amount", 0));
            // The stub indexes siege single fields by subrole - 0xB from slot 17.
            Assert.AreEqual(17, UnitVariantRecruitSlots.AdmissionSlot("siege_moat_troop", 0));
            Assert.AreEqual(17 + 0x13 - 0xB, UnitVariantRecruitSlots.AdmissionSlot("siege_reserve_troop", 0));
            Assert.AreEqual(26, UnitVariantRecruitSlots.AdmissionSlot("siege_wall_troops", 0));
            Assert.AreEqual(50, UnitVariantRecruitSlots.AdmissionSlot("bodyguard_type", 0));
            Assert.AreEqual(51, UnitVariantRecruitSlots.AdmissionSlot("economy_protection_type", 0));
            CollectionAssert.AreEqual(new[] { "bodyguard_type", "economy_protection_type" }, UnitVariantRecruitSlots.GuardFields);
            Assert.AreEqual("siege_wall_troops[3]", UnitVariantRecruitSlots.Describe("siege_wall_troops", 3));
            Assert.AreEqual("bodyguard_type", UnitVariantRecruitSlots.Describe("bodyguard_type", 0));
        }

        // The siege pass, moat work, bodyguards and economy protection read their fields where UnitVariantRecruitSlots says.
        [TestMethod]
        public void InstalledImageMatchesTheSiegeAndGuardReads()
        {
            string path = Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll");
            byte[] image = MapImage(File.ReadAllBytes(path));
            void Bytes(int rva, string hex, string why) =>
                Assert.AreEqual(hex, BitConverter.ToString(image, rva, hex.Length / 2).Replace("-", ""), why + " at 0x" + rva.ToString("X"));
            // 0x2CE40's subrole table: 11 rows of { subrole, flag }, 0xA..0x14.
            for (int i = 0; i < 11; i++) Assert.AreEqual(0xA + i, BitConverter.ToInt32(image, 0x2CEDA0 + i * 8), "subrole row " + i);
            // 0x2D120: subrole -> lord field (lord base = rcx + (index - 1) * 0x5E4, +0x240 written as -0x3A4 from the 1-based row).
            Bytes(0x2D159, "428B84095CFCFFFF", "0xB moat troop +0x240");
            Bytes(0x2D17A, "428B840964FCFFFF", "0xD herring troop +0x248");
            Bytes(0x2D1AA, "8B84085C020000", "0x10 storm troop");
            Bytes(0x2D1BF, "8B840868020000", "0x11 cover troop");
            Bytes(0x2D1D4, "8B840874020000", "0x12 shock troop");
            Bytes(0x2D1E9, "8B84087C020000", "0x13 reserve troop");
            Bytes(0x2D22C, "418B848188020000", "0x14 wall list +0x288");
            // Wall cursor PB+0x3108 (base 0x366C210 + 0x131CC8), stored as entry + 1.
            Bytes(0x2D1F7, "4B638C1AC81C1300", "wall cursor read");
            Bytes(0x2D234, "43898C1AC81C1300", "wall cursor store");
            // 0x40740 keeps the subrole at [rsp+0x30] for the building test and the group assignment.
            Bytes(0x40B3A, "89442430", "subrole saved");
            Bytes(0x40CD5, "448B442430", "subrole passed to 0x294B0");
            Bytes(0x40A61, "8BBC2864010000", "moat_digger_type +0x164");
            // Bodyguard (+0x15C) and economy protection (+0x154) types from rdi = lord + 0x5E4; roles 7 and 6.
            Bytes(0x402B1, "8B9F78FBFFFF", "bodyguard_type");
            Bytes(0x404C0, "8B9F70FBFFFF", "economy_protection_type");
            Bytes(0x403D8, "B807000000", "bodyguard role");
            Bytes(0x405C8, "B806000000", "economy protection role");
            // The two building reads APIShared owns, and their continuations (test eax,eax; je skip).
            var guard = Native.AiRaidAdmissionNative.GuardBuildingBytes;
            CollectionAssert.AreEqual(guard, image.Skip(Native.AiRaidAdmissionNative.BodyguardBuildingRva).Take(guard.Length).ToArray());
            CollectionAssert.AreEqual(guard, image.Skip(Native.AiRaidAdmissionNative.EconomyProtectionBuildingRva).Take(guard.Length).ToArray());
            Bytes(0x4030B, "85C00F84F8000000", "bodyguard skip");
            Bytes(0x4051A, "85C00F84D9000000", "economy protection skip");
            foreach (var (rva, type) in new[] { (0x402EA, 22), (0x402F9, 70), (0x40303, 83), (0x404F9, 22), (0x40508, 70), (0x40512, 83) })
                Assert.AreEqual(0x379ADD0 + UnitVariantAdmissionRules.NativeBuildingOffset(type) - 0x366C210, BitConverter.ToInt32(image, rva + 4),
                    "guard building slot of type " + type + " at 0x" + rva.ToString("X"));
        }

        [TestMethod]
        public void ParadeOffsetsRunRingByRing()
        {
            var offsets = UnitVariantSpawnRules.Offsets;
            int side = 2 * UnitVariantSpawnRules.MaxRing + 1;
            Assert.AreEqual(side * side, offsets.Length);
            Assert.AreEqual(offsets.Length, offsets.Distinct().Count(), "each tile once");
            Assert.AreEqual((0, 0), offsets[0]);
            Assert.AreEqual((-1, -1), offsets[1], "ring 1 starts at its top-left corner");
            Assert.AreEqual((0, -1), offsets[2]);
            int ring = 0;
            foreach (var o in offsets)
            {
                int r = Math.Max(Math.Abs(o.Dx), Math.Abs(o.Dy));
                Assert.IsTrue(r >= ring, "rings never shrink");
                ring = r;
            }
        }

        [TestMethod]
        public void ParadeTileIsTheRankthAcceptedOne()
        {
            var offsets = UnitVariantSpawnRules.Offsets;
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(0, (x, y) => true, out int dx, out int dy));
            Assert.AreEqual((0, 0), (dx, dy));
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(5, (x, y) => true, out dx, out dy));
            Assert.AreEqual(offsets[5], (dx, dy));
            // Blocked entrance and building row: the first accepted tile is the rank-0 tile.
            Func<int, int, bool> open = (x, y) => y > 0;
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(0, open, out dx, out dy));
            Assert.AreEqual(offsets.First(o => o.Dy > 0), (dx, dy));
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(3, open, out dx, out dy));
            Assert.AreEqual(offsets.Where(o => o.Dy > 0).ElementAt(3), (dx, dy));
            // Three accepted tiles: rank 4 shares the tile of rank 1.
            var three = new HashSet<(int, int)> { (1, 1), (-2, 0), (0, 3) };
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(4, (x, y) => three.Contains((x, y)), out dx, out dy));
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(1, (x, y) => three.Contains((x, y)), out int ex, out int ey));
            Assert.AreEqual((ex, ey), (dx, dy));
            Assert.IsFalse(UnitVariantSpawnRules.TryPick(0, (x, y) => false, out _, out _));
            Assert.IsTrue(UnitVariantSpawnRules.TryPick(-3, (x, y) => true, out dx, out dy), "negative ranks count as 0");
            Assert.AreEqual((0, 0), (dx, dy));
        }

        [TestMethod]
        public void OwnerChargeSettlesByNativeOutcome()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => new UnitVariantRecruitCharge("x", null));
            Assert.ThrowsExactly<ArgumentNullException>(() => new UnitVariantRecruitReservation(null, () => { }));
            Assert.AreEqual("custom cost", new UnitVariantRecruitCharge(null, _ => null).Description);
            var paid = new List<(int, uint)>();
            int released = 0;
            var charge = new UnitVariantRecruitCharge("1 lamellar", p => p == 2
                ? new UnitVariantRecruitReservation((id, global) => paid.Add((id, global)), () => released++) : null);
            var row = new UnitVariantValues { RecruitCharge = charge };
            Assert.IsTrue(row.Validate(out string reason), reason);
            Assert.IsTrue(row.HasRecruitCosts);
            Assert.AreSame(charge, row.Copy().RecruitCharge);

            Assert.IsNull(UnitVariantRecruitment.Reserve(charge, "o", "v", 3));
            Assert.IsNull(UnitVariantRecruitment.Reserve(new UnitVariantRecruitCharge("bad", p => throw new InvalidOperationException()),
                "o", "bad", 1));
            var accepted = UnitVariantRecruitment.Reserve(charge, "o", "v", 2);
            var rejected = UnitVariantRecruitment.Reserve(charge, "o", "v", 2);
            UnitVariantRecruitment.Settle(accepted, true, 17, 99u, "o", "v");
            UnitVariantRecruitment.Settle(rejected, false, 0, 0u, "o", "v");
            CollectionAssert.AreEqual(new[] { (17, 99u) }, paid);
            Assert.AreEqual(1, released);
        }

        [TestMethod]
        public void LordTranslationDecodesEscapesAndIgnoresUnrelatedNestedFields()
        {
            string json = "{\"meta\":{\"bodyguard_type\":\"ARCHER\"},\"lord\":{\"defensive_troops\":[\"ARCH\\u0045R\",22]}}";
            var plan = new UnitVariantLordFiles.LordPlan();
            string translated = UnitVariantLordFiles.Translate(json, plan, out int changed);
            Assert.AreEqual(1, changed);
            CollectionAssert.AreEqual(new[] { (int)eChimps.CHIMP_TYPE_ARCHER, 22 }, plan.Numbers["defensive_troops"]);
            StringAssert.Contains(translated, "\"bodyguard_type\":\"ARCHER\"");
        }

        private static byte[] MapImage(byte[] file)
        {
            int pe = BitConverter.ToInt32(file, 0x3c), count = BitConverter.ToUInt16(file, pe + 6);
            int optional = pe + 24, table = optional + BitConverter.ToUInt16(file, pe + 20);
            var image = new byte[BitConverter.ToInt32(file, optional + 56)];
            Buffer.BlockCopy(file, 0, image, 0, Math.Min(BitConverter.ToInt32(file, optional + 60), file.Length));
            for (int i = 0; i < count; i++)
            {
                int h = table + i * 40, size = BitConverter.ToInt32(file, h + 16), raw = BitConverter.ToInt32(file, h + 20);
                if (size > 0) Buffer.BlockCopy(file, raw, image, BitConverter.ToInt32(file, h + 12), Math.Min(size, file.Length - raw));
            }
            return image;
        }
    }
}
