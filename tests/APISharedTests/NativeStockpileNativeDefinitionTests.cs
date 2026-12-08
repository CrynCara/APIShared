using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using APIShared.Compatibility;
using APIShared.Economy;
using APIShared.NativeSites;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    // Pins the BD490 arrival-check binding of whole-sector stockpile claims against the installed
    // native file (read only, never loaded). This is static qualification: it does not install the
    // detour or prove the nine carrier paths re-search in game.
    [TestClass]
    public sealed class NativeStockpileNativeDefinitionTests
    {
        private static byte[] InstalledImage()
        {
            string game = InstalledTestEnvironment.GameDirectory();
            byte[] file = File.ReadAllBytes(Path.Combine(game, "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll"));
            using (var hash = SHA256.Create())
                Assert.AreEqual(NativeStorageNativeDefinition.NativeHash, BitConverter.ToString(hash.ComputeHash(file)).Replace("-", ""),
                    "The stockpile arrival binding supports the one audited native file.");
            var pe = new FixesWheatAnalysis.PeImage(file);
            int end = NativeStockpileNativeDefinition.ArrivalCallerRvas.Max() + NativeStockpileNativeDefinition.CallLength;
            var image = new byte[end];
            Copy(pe, image, NativeStockpileNativeDefinition.ArrivalRva, NativeStockpileNativeDefinition.ArrivalLength);
            foreach (int caller in NativeStockpileNativeDefinition.ArrivalCallerRvas)
                Copy(pe, image, caller, NativeStockpileNativeDefinition.CallLength);
            return image;
        }

        private static void Copy(FixesWheatAnalysis.PeImage pe, byte[] image, int rva, int length)
        {
            Assert.IsTrue(pe.IsExecutable((uint)rva, length), "Stockpile binding must lie in executable file data.");
            Array.Copy(pe.Read((uint)rva, length), 0, image, rva, length);
        }

        [TestMethod]
        public void InstalledImageMatchesTheArrivalBindingAndItsNineCallers()
        {
            byte[] image = InstalledImage();
            NativeStockpileNativeDefinition.ValidatePristine(image);
            Assert.AreEqual(9, NativeStockpileNativeDefinition.ArrivalCallerRvas.Distinct().Count());
            // The displaced window ends on an instruction boundary: MOV [RSP+8],RBX; MOVSXD R11,R8D.
            CollectionAssert.AreEqual(new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x4D, 0x63, 0xD8 },
                image.Skip(NativeStockpileNativeDefinition.ArrivalRva).Take(NativeStockpileNativeDefinition.ArrivalDisplacedLength).ToArray());
        }

        [TestMethod]
        public void ChangedEntryFunctionOrCallerFailsThePristineGateWithItsRva()
        {
            byte[] image = InstalledImage();
            image[NativeStockpileNativeDefinition.ArrivalRva + 2] ^= 1;
            Assert.AreEqual("Native stockpile pristine bytes differ at RVA 0xBD490.",
                Assert.ThrowsExactly<InvalidOperationException>(() => NativeStockpileNativeDefinition.ValidatePristine(image)).Message);
            image[NativeStockpileNativeDefinition.ArrivalRva + 2] ^= 1;
            foreach (int caller in NativeStockpileNativeDefinition.ArrivalCallerRvas)
            foreach (int offset in new[] { 0, 1, 4 })
            {
                image[caller + offset] ^= 1;
                Assert.AreEqual("Native stockpile caller differs at RVA 0x" + caller.ToString("X") + ".",
                    Assert.ThrowsExactly<InvalidOperationException>(() => NativeStockpileNativeDefinition.ValidatePristine(image)).Message);
                image[caller + offset] ^= 1;
            }
            NativeStockpileNativeDefinition.ValidatePristine(image);
            Assert.ThrowsExactly<InvalidOperationException>(() => NativeStockpileNativeDefinition.ValidatePristine(new byte[0x100]));
        }

        [TestMethod]
        public void ArrivalAnswersNoRoomOnlyForAnActiveClaimedSector()
        {
            Assert.AreEqual(17, NativeStockpileNativeDefinition.FilterArrival(17, false, true), "dormant: native result");
            Assert.AreEqual(17, NativeStockpileNativeDefinition.FilterArrival(17, true, false), "unclaimed: native result");
            Assert.AreEqual(0, NativeStockpileNativeDefinition.FilterArrival(17, true, true), "claimed: native no-room answer");
            Assert.AreEqual(0, NativeStockpileNativeDefinition.FilterArrival(0, true, false), "a native refusal is never raised");
        }

        [TestMethod]
        public void SitesWriteOnlyTheDisplacedEntryAndObserveTheRest()
        {
            NativeSiteSpan[] spans = NativeStockpileNativeDefinition.Spans();
            Assert.AreEqual(1, spans.Count(span => span.Mode == NativeSiteMode.Exclusive));
            NativeSiteSpan writer = spans.Single(span => span.Mode == NativeSiteMode.Exclusive);
            Assert.AreEqual((0xBD490, 8), (writer.Rva, writer.Length));
            Assert.IsTrue(spans.Any(span => span.Mode == NativeSiteMode.Observe && span.Rva == 0xBD498 && span.Length == 91));
            foreach (int caller in NativeStockpileNativeDefinition.ArrivalCallerRvas)
                Assert.IsTrue(spans.Any(span => span.Mode == NativeSiteMode.Observe && span.Rva == caller && span.Length == 5));
        }
    }
}
