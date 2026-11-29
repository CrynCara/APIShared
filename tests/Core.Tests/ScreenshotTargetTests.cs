using APIShared.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public class ScreenshotTargetTests
{
    private string directory = string.Empty;

    [TestInitialize]
    public void CreateDirectory()
    {
        directory = Path.Combine(Path.GetTempPath(), "apishared-screenshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    [TestCleanup]
    public void DeleteDirectory()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [TestMethod]
    public void NewPngInAnExistingWritableDirectoryIsAcceptedWithoutLeftovers()
    {
        string path = Path.Combine(directory, "Shot.PNG");
        Assert.IsTrue(ScreenshotTarget.TryPrepare(path, out string full, out string reason), reason);
        Assert.AreEqual(string.Empty, reason);
        Assert.AreEqual(Path.GetFullPath(path), full);
        Assert.AreEqual(0, Directory.GetFileSystemEntries(directory).Length, "The test write leaves nothing behind.");
        Assert.IsFalse(File.Exists(path), "Validation alone does not create the screenshot.");
    }

    [TestMethod]
    public void UnwritableDirectoryIsRefusedWithoutAnException()
    {
        string path = Path.Combine(directory, "shot.png");
        foreach (Exception failure in new Exception[] { new UnauthorizedAccessException("denied"), new IOException("read-only medium") })
        {
            Assert.IsFalse(ScreenshotTarget.TryPrepare(path, _ => throw failure, out string full, out string reason));
            Assert.IsNull(full);
            StringAssert.Contains(reason, "not writable");
            StringAssert.Contains(reason, failure.Message);
        }
    }

    [TestMethod]
    public void UnexpectedProbeFailuresAreRefusedButNotReportedAsUnwritable()
    {
        string path = Path.Combine(directory, "shot.png");
        Assert.IsFalse(ScreenshotTarget.TryPrepare(path, _ => throw new InvalidOperationException("bug"),
            out string full, out string reason));
        Assert.IsNull(full);
        StringAssert.Contains(reason, "InvalidOperationException: bug");
        Assert.IsFalse(reason.Contains("not writable"), reason);
    }

    [TestMethod]
    public void DeviceAndExtendedLengthPrefixesAreRefused()
    {
        int probes = 0;
        foreach (string prefix in new[] { @"\\.\", @"\\?\", "//./", "//?/", @"\\?\UNC\" })
        {
            string path = prefix + Path.Combine(directory, "shot.png");
            Assert.IsFalse(ScreenshotTarget.TryPrepare(path, _ => probes++,
                out string full, out string reason), path);
            Assert.IsNull(full);
            StringAssert.Contains(reason, "Device and extended-length");
        }
        Assert.AreEqual(0, probes, "No test write for a refused prefix.");
    }

    [TestMethod]
    public void MissingDirectoryIsRefused()
    {
        string path = Path.Combine(directory, "missing", "shot.png");
        Assert.IsFalse(ScreenshotTarget.TryPrepare(path, out _, out string reason));
        StringAssert.Contains(reason, "does not exist");
        Assert.IsFalse(Directory.Exists(Path.Combine(directory, "missing")), "Directories are never created.");
    }

    [TestMethod]
    public void ExistingFileOrDirectoryIsNeverOverwritten()
    {
        string file = Path.Combine(directory, "old.png");
        File.WriteAllText(file, "keep");
        Assert.IsFalse(ScreenshotTarget.TryPrepare(file, out _, out string reason));
        StringAssert.Contains(reason, "already exists");
        Assert.AreEqual("keep", File.ReadAllText(file));
        string folder = Path.Combine(directory, "folder.png");
        Directory.CreateDirectory(folder);
        Assert.IsFalse(ScreenshotTarget.TryPrepare(folder, out _, out reason));
        StringAssert.Contains(reason, "already exists");
    }

    [TestMethod]
    public void RelativeEmptyAndNonPngPathsAreRefused()
    {
        int probes = 0;
        foreach (string path in new[] { null!, "", "   ", "shot.png", "sub\\shot.png", "\\shot.png", "C:shot.png" })
        {
            Assert.IsFalse(ScreenshotTarget.TryPrepare(path, _ => probes++, out string full, out string reason), path);
            Assert.IsNull(full);
            Assert.IsFalse(string.IsNullOrEmpty(reason));
        }
        Assert.AreEqual(0, probes, "No test write without a valid path.");
        Assert.IsFalse(ScreenshotTarget.TryPrepare(Path.Combine(directory, "shot.jpg"), out _, out string extension));
        StringAssert.Contains(extension, ".png");
    }
}
