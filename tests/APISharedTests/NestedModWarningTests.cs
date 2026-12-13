using APIShared.ScriptExtenderFixes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public class NestedModWarningTests
    {
        [TestMethod]
        public void CaptureWaitsForTheChainloaderToFinishAndRunsOnce()
        {
            var startup = new NestedModWarningStartup();
            Assert.IsFalse(startup.TryBegin("BepInEx", "Chainloader started"));
            Assert.IsFalse(startup.TryBegin("Another plugin", "Chainloader startup complete"));
            Assert.IsFalse(startup.TryPresent(menuReady: true, dialogOpen: false));
            Assert.IsTrue(startup.TryBegin("BepInEx", "Chainloader startup complete"));
            Assert.IsFalse(startup.TryBegin("BepInEx", "Chainloader startup complete"));
        }

        [TestMethod]
        public void MenuAndConfirmationAvailabilityGateOnePopupAcrossRepeatedMenuLoads()
        {
            var startup = new NestedModWarningStartup();
            Assert.IsTrue(startup.TryBegin("BepInEx", "Chainloader startup complete"));
            Assert.IsFalse(startup.TryPresent(menuReady: false, dialogOpen: false));
            Assert.IsFalse(startup.TryPresent(menuReady: true, dialogOpen: true));
            Assert.IsTrue(startup.TryPresent(menuReady: true, dialogOpen: false));
            Assert.IsFalse(startup.TryPresent(menuReady: true, dialogOpen: false));
        }
    }
}
