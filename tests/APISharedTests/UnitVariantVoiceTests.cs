using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared;
using APIShared.Audio;
using APIShared.Units;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitVariantVoiceTests
    {
        private static UnitVoiceAttribution.Member M(int id, string owner = null, string variant = null) =>
            new UnitVoiceAttribution.Member(id, (uint)(1000 + id), owner, variant);

        [TestMethod]
        public void SelectionSpeaksForTheStrictMajorityGroup()
        {
            Assert.AreEqual(-1, UnitVoiceAttribution.PickMajority(new UnitVoiceAttribution.Member[0]));
            Assert.AreEqual(0, UnitVoiceAttribution.PickMajority(new[] { M(7, "mod", "mamluk") }));
            // Two of three are the variant: its lowest ID speaks.
            var members = new[] { M(9, "mod", "mamluk"), M(4), M(5, "mod", "mamluk") };
            Assert.AreEqual(2, UnitVoiceAttribution.PickMajority(members));
            // Carrier majority: a carrier unit speaks (no variant voice).
            Assert.AreEqual(1, UnitVoiceAttribution.PickMajority(new[] { M(9, "mod", "mamluk"), M(4), M(6) }));
            // Ties and three-way splits have no speaker.
            Assert.AreEqual(-1, UnitVoiceAttribution.PickMajority(new[] { M(9, "mod", "mamluk"), M(4) }));
            Assert.AreEqual(-1, UnitVoiceAttribution.PickMajority(new[] { M(1, "mod", "a"), M(2, "mod", "b"), M(3) }));
            // The same variant ID of another owner is another group.
            Assert.AreEqual(-1, UnitVoiceAttribution.PickMajority(new[] { M(1, "a", "x"), M(2, "b", "x") }));
        }

        [TestMethod]
        public void NativeBankMappingKeepsSituationAndPosition()
        {
            var cues = UnitVoiceCatalog.Cues;
            Func<UnitVoiceCue, bool> routable = c => UnitVoiceCatalog.SpeechFolder(c) != null;
            var archerSelections = cues.Where(c => c.VoiceBankKey == "archer" && c.Situation == UnitVoiceSituation.Selection).ToArray();
            var assassinSelections = cues.Where(c => c.VoiceBankKey == "assassin" && c.Situation == UnitVoiceSituation.Selection && routable(c)).ToArray();
            Assert.IsTrue(archerSelections.Length >= 2 && assassinSelections.Length >= 2);
            Assert.AreSame(assassinSelections[0], UnitVoiceAttribution.MapToBank(cues, archerSelections[0], "assassin", routable));
            Assert.AreSame(assassinSelections[1 % assassinSelections.Length], UnitVoiceAttribution.MapToBank(cues, archerSelections[1], "assassin", routable));
            // Own bank, unknown bank, unknown situation: no change.
            Assert.IsNull(UnitVoiceAttribution.MapToBank(cues, archerSelections[0], "archer", routable));
            Assert.IsNull(UnitVoiceAttribution.MapToBank(cues, archerSelections[0], "no-such-bank", routable));
            var unknown = cues.First(c => c.VoiceBankKey == "archer" && c.Situation == UnitVoiceSituation.Unknown);
            Assert.IsNull(UnitVoiceAttribution.MapToBank(cues, unknown, "assassin", routable));
            // The archer has no strong-attack cue to map from; a bank without the situation gives nothing.
            var strong = cues.First(c => c.VoiceBankKey == "assassin" && c.Situation == UnitVoiceSituation.AttackStrong);
            Assert.IsNull(UnitVoiceAttribution.MapToBank(cues, strong, "archer", routable));
        }

        [TestMethod]
        public void OwnerBankLinesRotateBySituationPosition()
        {
            var cues = UnitVoiceCatalog.Cues;
            var moves = cues.Where(c => c.VoiceBankKey == "pikeman" && c.Situation == UnitVoiceSituation.Move).ToArray();
            var lines = new[] { "a", "b" };
            Assert.AreEqual("a", UnitVoiceAttribution.PickLine(cues, moves[0], lines));
            Assert.AreEqual("b", UnitVoiceAttribution.PickLine(cues, moves[1], lines));
            Assert.AreEqual("a", UnitVoiceAttribution.PickLine(cues, moves[2], lines));
            Assert.IsNull(UnitVoiceAttribution.PickLine(cues, moves[0], (string[])null));
            Assert.IsNull(UnitVoiceAttribution.PickLine(cues, moves[0], new string[0]));
        }

        [TestMethod]
        public void VoiceBankValuesAreValidated()
        {
            Assert.IsTrue(new UnitVariantValues { VoiceBank = "assassin" }.Validate(out _));
            Assert.IsTrue(new UnitVariantValues { VoiceBank = "mod.guid:mamluk" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { VoiceBank = "no-such-bank" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { VoiceBank = ":x" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { VoiceBank = "mod:" }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { VoiceBank = " " }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { VoiceBank = "assassin" }.IsEmpty);
            Assert.AreEqual("assassin", new UnitVariantValues { VoiceBank = "assassin" }.Copy().VoiceBank);
        }

        [TestMethod]
        public void OwnerBanksRejectInvalidLines()
        {
            Assert.AreEqual("mod.guid:bank", UnitVoiceBanks.KeyOf("mod.guid", "bank"));
            Assert.ThrowsExactly<ArgumentException>(() => UnitVoiceBanks.KeyOf("a:b", "bank"));
            Assert.IsFalse(UnitVoiceBanks.TryRegister("mod.guid", "bank", null, out _));
            Assert.IsFalse(UnitVoiceBanks.TryRegister("mod.guid", "bank", new UnitVoiceBankLine[0], out _));
            Assert.IsFalse(UnitVoiceBanks.TryRegister("mod.guid", "bank", new[] { new UnitVoiceBankLine(UnitVoiceSituation.Selection, null) }, out _));
            Assert.IsFalse(UnitVoiceBanks.TryRegister("a:b", "bank", new UnitVoiceBankLine[0], out _));
            Assert.IsFalse(UnitVoiceBanks.TryRegister("mod.guid", " ", new UnitVoiceBankLine[0], out _));
            Assert.IsFalse(UnitVoiceBanks.IsRegistered("mod.guid:bank"));
        }

        [TestMethod]
        public void UnitAttributionNeedsIdAndGlobalId()
        {
            var cue = UnitVoiceCatalog.Cues.First(c => c.VoiceBankKey == "archer" && c.Situation == UnitVoiceSituation.Selection);
            var full = new UnitVoiceSource(1, null, 22, cue.VoiceBankKey, cue.Key, UnitVoiceSituation.Selection, UnitVoiceEvidence.NativeAudited, 3,
                "Troop.Dispatcher", 12, 345u, UnitVoiceEvidence.NativeAudited, "mod", "mamluk");
            Assert.AreEqual(12, full.UnitId); Assert.AreEqual(345u, full.UnitGlobalId);
            Assert.AreEqual(UnitVoiceEvidence.NativeAudited, full.UnitEvidence);
            Assert.AreEqual("mod", full.VariantOwner); Assert.AreEqual("mamluk", full.VariantId);
            var none = new UnitVoiceSource(1, null, 22, cue.VoiceBankKey, cue.Key, UnitVoiceSituation.Selection, UnitVoiceEvidence.NativeAudited, 3,
                "Troop.Dispatcher", 12, null, UnitVoiceEvidence.NativeAudited, "mod", "mamluk");
            Assert.IsNull(none.UnitId); Assert.IsNull(none.UnitGlobalId); Assert.AreEqual(UnitVoiceEvidence.Unknown, none.UnitEvidence);
            Assert.IsNull(none.VariantOwner);
            var legacy = new UnitVoiceSource(1, null, 22, cue.VoiceBankKey, cue.Key, UnitVoiceSituation.Selection, UnitVoiceEvidence.NativeAudited, 3, "Troop.Dispatcher");
            Assert.IsNull(legacy.UnitId);
        }

        [TestMethod]
        public void ParadeTargetRulesMatchTheAuditedCallers()
        {
            int manager = UnitVariantRecruitSpawnNative.BuildingManagerRva;
            Assert.IsTrue(UnitVariantSpawnRules.Accepts(manager, manager, 1, 0));
            Assert.IsTrue(UnitVariantSpawnRules.Accepts(manager, manager, 8, 6));
            Assert.IsFalse(UnitVariantSpawnRules.Accepts(manager + 8, manager, 1, 0));
            Assert.IsFalse(UnitVariantSpawnRules.Accepts(manager, manager, 0, 0));
            Assert.IsFalse(UnitVariantSpawnRules.Accepts(manager, manager, 9, 0));
            Assert.IsFalse(UnitVariantSpawnRules.Accepts(manager, manager, 1, 7));
            Assert.IsFalse(UnitVariantSpawnRules.Accepts(manager, manager, 1, -1));
            Assert.IsTrue(UnitVariantSpawnRules.ValidTile(1, 0x31F, 0x31F));
            Assert.IsFalse(UnitVariantSpawnRules.ValidTile(0, 5, 0x31F));
            Assert.IsFalse(UnitVariantSpawnRules.ValidTile(5, 0x320, 0x31F));
        }

        // The voice-type predicate, the ladder push and the European parade target match the installed CrusaderDE.dll.
        [TestMethod]
        public void InstalledImageMatchesTheAuditedVoiceAndParadeSites()
        {
            byte[] image = MapImage(File.ReadAllBytes(Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll")));
            byte[] At(int rva, int length) => image.Skip(rva).Take(length).ToArray();
            int Rip(int instruction, int length) => instruction + length + BitConverter.ToInt32(image, instruction + length - 4);
            // 0x11A1E0 mov ecx,[unit count]; 0x11A1EB mov r8d,[local player]; 0x11A1F2 lea rax,[unit 1 + 0x29C]; 0x11A21C cmp word [rax-0x26C],0.
            Assert.AreEqual(UnitVoiceNativeContract.UnitCountRva, Rip(0x11A1E0, 6));
            Assert.AreEqual(UnitVoiceNativeContract.NativePlayerRva, Rip(0x11A1EB, 7));
            Assert.AreEqual(UnitVoiceNativeContract.UnitCountRva + 0x65C + 0x490 + 0x29C, Rip(0x11A1F2, 7));
            CollectionAssert.AreEqual(new byte[] { 0x66, 0x83, 0xB8, 0x94, 0xFD, 0xFF, 0xFF, 0x00 }, At(0x11A21C, 8));
            Assert.AreEqual(0x29C - 0x26C, Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_UnitHover)).ToInt32());
            // 0x143B12 lea r8d,[r9+21h]; call 0x3BC0: the only dispatcher call with the ladder-push situation.
            CollectionAssert.AreEqual(new byte[] { 0x45, 0x8D, 0x41, UnitVoiceNativeContract.LadderPushSituation, 0xE8 }, At(0x143B12, 5));
            // Parade target entry, its caller's building manager and the native special-building answer (entrance centre).
            CollectionAssert.AreEqual(UnitVariantRecruitSpawnNative.Entry, At(UnitVariantRecruitSpawnNative.SpawnRva, UnitVariantRecruitSpawnNative.Entry.Length));
            Assert.AreEqual(UnitVariantRecruitSpawnNative.BuildingManagerRva, Rip(0x13F6C6, 7));
            Assert.AreEqual(0xE8, image[0x13F6D0]);
            Assert.AreEqual(UnitVariantRecruitSpawnNative.SpawnRva, 0x13F6D5 + BitConverter.ToInt32(image, 0x13F6D1));
            int buildingZero = UnitVariantRecruitSpawnNative.BuildingManagerRva + 0x5C;
            Assert.AreEqual(buildingZero + Marshal.OffsetOf(typeof(GameBuilding), nameof(GameBuilding.r_EnterCenterTilePositionX)).ToInt32(), BitConverter.ToInt32(image, 0xBED9F + 5));
            Assert.AreEqual(0x64CCCE4, buildingZero + Marshal.OffsetOf(typeof(GameBuilding), nameof(GameBuilding.r_GlobalId)).ToInt32());
            CollectionAssert.AreEqual(new byte[] { 0x41, 0x89, 0x87 }, At(0xBEDA8, 3));
            Assert.AreEqual(UnitVariantRecruitSpawnNative.TargetX, BitConverter.ToInt32(image, 0xBEDA8 + 3));
            Assert.AreEqual(UnitVariantRecruitSpawnNative.TargetY, BitConverter.ToInt32(image, 0xBEDB8 + 3));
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
