using APIShared;
using BepInEx.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace APISharedTests
{
    [TestClass]
    public class StartupFixSettingsTests
    {
        [TestMethod]
        public void DefaultIsProtectedAndUiChoiceOnlyChangesTheNextStartup()
        {
            WithSettings(path => {
                var config = new ConfigFile(path, false) { SaveOnConfigSet = false };
                config.Bind("Unrelated", "Value", "keep-me");
                var current = new StartupFixSettings(config);
                Assert.IsTrue(current.RegionSearchProtectionAtStartup);
                Assert.IsTrue(current.RegionSearchProtection);
                Assert.IsFalse(current.RestartPending);
                int installed = 0, skipped = 0;
                current.RegionSearchProtection = false;
                current.InstallRegionSearchProtection(() => installed++, () => skipped++);
                Assert.AreEqual(1, installed, "a saved edit must not change this process's installer decision");
                Assert.AreEqual(0, skipped);
                Assert.IsTrue(current.RestartPending);
                var next = new StartupFixSettings(new ConfigFile(path, false));
                Assert.IsFalse(next.RegionSearchProtectionAtStartup);
                Assert.IsFalse(next.RestartPending);
                Assert.AreEqual("keep-me", new ConfigFile(path, false).Bind("Unrelated", "Value", "lost").Value);
            });
        }

        [TestMethod]
        public void DisabledStartupNeverEntersInstallerEvenAfterReenableUntilRestart()
        {
            WithSettings(path => {
                new StartupFixSettings(new ConfigFile(path, false)).RegionSearchProtection = false;
                var current = new StartupFixSettings(new ConfigFile(path, false));
                current.InstallRegionSearchProtection(() => Assert.Fail("disabled startup entered the native installer"), () => { });
                current.RegionSearchProtection = true;
                Assert.IsTrue(current.RestartPending);
                current.InstallRegionSearchProtection(() => Assert.Fail("reenabling a preference changed the running native state"), () => { });
                var next = new StartupFixSettings(new ConfigFile(path, false));
                int installed = 0;
                next.InstallRegionSearchProtection(() => installed++, () => Assert.Fail("restart ignored the saved choice"));
                Assert.AreEqual(1, installed);
                Assert.IsFalse(next.RestartPending);
                next.RegionSearchProtection = false;
                next.RegionSearchProtection = true;
                Assert.IsFalse(next.RestartPending, "restoring the startup choice clears the restart notice");
            });
        }

        private static void WithSettings(Action<string> test)
        {
            string root = Path.GetFullPath(Path.GetTempPath());
            string folder = Path.Combine(root, "APIShared-native-fixes-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try { test(Path.Combine(folder, "settings.cfg")); }
            finally
            {
                if (!string.Equals(Path.GetDirectoryName(folder).TrimEnd(Path.DirectorySeparatorChar),
                        root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unsafe fixture cleanup path.");
                Directory.Delete(folder, true);
            }
        }
    }
}
