using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Tests
{
    [TestClass]
    public sealed class SystemMemoryTests
    {
        [TestMethod]
        public void LinuxAvailableMemoryAndCommitHaveIndependentSemantics()
        {
            const string sample = "MemFree: 1 kB\nMemAvailable: 48000 kB\nCommitted_AS: 40000 kB\nCommitLimit: 65536 kB\n";
            Assert.IsTrue(SystemMemory.TryReadLinux(new StringReader(sample), false, out ulong physical, out ulong? commit));
            Assert.AreEqual(48000UL * 1024, physical);
            Assert.IsNull(commit);

            Assert.IsTrue(SystemMemory.TryReadLinux(new StringReader(sample), true, out physical, out commit));
            Assert.AreEqual(48000UL * 1024, physical);
            Assert.AreEqual((65536UL - 40000UL) * 1024, commit.GetValueOrDefault());
            Assert.IsTrue(SystemMemory.TryReadLinux(new StringReader(sample.Replace("40000", "70000")), true, out _, out commit));
            Assert.AreEqual(0UL, commit.Value);
        }

        [TestMethod]
        public void LinuxMissingOrMalformedCountersAreUnavailable()
        {
            Assert.IsFalse(SystemMemory.TryReadLinux(new StringReader("MemFree: 4 kB"), false, out _, out _));
            Assert.IsFalse(SystemMemory.TryReadLinux(new StringReader("MemAvailable: 18446744073709551615 kB"), false, out _, out _));
            Assert.IsTrue(SystemMemory.TryReadLinux(new StringReader("MemAvailable: 1 kB\nCommitLimit: 4 kB"), true, out _, out ulong? commit));
            Assert.IsNull(commit);
        }

        [TestMethod]
        public void NativeSnapshotWorksWithoutGameInitialization()
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
            Assert.IsTrue(SystemMemory.TryGetAvailableBytes(out _, out ulong? commit));
            if (OperatingSystem.IsWindows()) Assert.IsTrue(commit.HasValue);
        }
    }
}
