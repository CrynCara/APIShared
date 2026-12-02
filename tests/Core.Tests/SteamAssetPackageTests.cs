using System.IO.Compression;
using APIShared.Steam;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public sealed class SteamAssetPackageTests
{
    private string root = null!;
    private string Loose => Path.Combine(root, "SteamAssets", "PayloadGuid");
    private const string PayloadFields = "\"GUID\":\"PayloadGuid\",\"Version\":\"1.0\",\"SteamAppDependencies\":[2140020,2140020,42]";

    [TestInitialize] public void Initialize() => root = Directory.CreateTempSubdirectory("ApiSteamAssets-").FullName;

    [TestCleanup]
    public void Cleanup()
    {
        Assert.IsTrue(Path.GetFullPath(root).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
        Directory.Delete(root, true);
    }

    [TestMethod]
    public void WrappedLooseAssetsRequireEveryDistinctApp()
    {
        WriteWrapper("SteamAssets/PayloadGuid");
        WriteLoose(PayloadFields);
        var package = SteamAssetPackage.Read(root, _ => Assert.Fail());
        Assert.AreEqual("PayloadGuid", package.Guid);
        Assert.AreEqual(Loose, package.Path);

        var checkedIds = new List<uint>();
        Assert.AreEqual(SteamAppAccess.NotAvailable, package.CheckAccess(id =>
        {
            checkedIds.Add(id);
            return id == 42 ? SteamAppAccess.NotAvailable : SteamAppAccess.Available;
        }, out uint failed));
        Assert.AreEqual(42u, failed);
        CollectionAssert.AreEqual(new uint[] { 2140020, 42 }, checkedIds);
        Assert.AreEqual(SteamAppAccess.SteamUnavailable, package.CheckAccess(_ => SteamAppAccess.SteamUnavailable, out failed));
        Assert.AreEqual(2140020u, failed);
        Assert.AreEqual(SteamAppAccess.Available, package.CheckAccess(_ => SteamAppAccess.Available, out failed));
        Assert.AreEqual(0u, failed);
    }

    [TestMethod]
    public void DirectManifestIsNeverRegisteredByTheLoader()
    {
        string info = Path.Combine(root, "info.json");
        string warning = null;
        File.WriteAllText(info, "{\"GUID\":\"PayloadGuid\"}");
        Assert.IsNull(SteamAssetPackage.Read(root, _ => Assert.Fail()));
        File.WriteAllText(info, "{" + PayloadFields + "}");
        Assert.IsNull(SteamAssetPackage.Read(root, path => warning = path));
        Assert.AreEqual(root, warning);
    }

    [TestMethod]
    public void OnlyExtenderWinnersParticipateInPayloadDuplicateCheck()
    {
        SteamAssetPackage Candidate(string name, string guid, string version)
        {
            string wrapper = Path.Combine(root, name);
            string payload = Path.Combine(wrapper, "SteamAssets", "PayloadGuid");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(wrapper, "info.json"),
                $"{{\"GUID\":\"{guid}\",\"Version\":\"{version}\",\"APISharedSteamAssets\":\"SteamAssets/PayloadGuid\"}}");
            File.WriteAllText(Path.Combine(payload, "info.json"), "{" + PayloadFields + "}");
            return SteamAssetPackage.Read(wrapper, _ => Assert.Fail());
        }

        var old = Candidate("old", "WrapperGuid", "1.0");
        var current = Candidate("current", "WrapperGuid", "2.0");
        var competing = Candidate("competing", "DifferentWrapperGuid", "1.0");
        var inactive = new List<SteamAssetPackage>();
        var ambiguous = new List<string>();
        var selected = SteamAssetPackage.SelectRegistered(new[] { old, current, competing },
            guid => guid == current.WrapperGuid ? current.WrapperPath : null, inactive.Add, ambiguous.Add);
        CollectionAssert.AreEqual(new[] { current }, selected);
        CollectionAssert.AreEqual(new[] { old, competing }, inactive);
        Assert.AreEqual(0, ambiguous.Count);

        inactive.Clear();
        selected = SteamAssetPackage.SelectRegistered(new[] { old, current, competing },
            guid => guid == current.WrapperGuid ? current.WrapperPath : competing.WrapperPath, inactive.Add, ambiguous.Add);
        Assert.AreEqual(0, selected.Count);
        CollectionAssert.AreEqual(new[] { old }, inactive);
        CollectionAssert.AreEqual(new[] { "PayloadGuid" }, ambiguous);
    }

    [TestMethod]
    [DataRow("\"SteamAppDependencies\":null")]
    [DataRow("\"SteamAppDependencies\":[]")]
    [DataRow("\"SteamAppDependencies\":[0]")]
    [DataRow("\"SteamAppDependencies\":[1.0]")]
    [DataRow("\"SteamAppDependencies\":[4294967296]")]
    [DataRow("\"SteamAppDependencies\":[\"2140020\"]")]
    [DataRow("\"SteamAppDependencies\":[42],\"SteamAppDependencies\":[42]")]
    [DataRow("\"SteamAppDependencies\":[42],\"NetworkMode\":1")]
    [DataRow("\"SteamAppDependencies\":[42],\"Manifest\":1")]
    public void MalformedAppListsAndNonClientAssetsAreRejected(string fields)
    {
        WriteWrapper("SteamAssets/PayloadGuid");
        WriteLoose("\"GUID\":\"PayloadGuid\",\"Version\":\"1.0\"," + fields);
        Assert.ThrowsExactly<InvalidDataException>(() => SteamAssetPackage.Read(root, _ => Assert.Fail()));
    }

    [TestMethod]
    public void DeclaredPayloadMayNotEscapeAndWrapperMayNotContainRootOverrides()
    {
        WriteWrapper("SteamAssets/../PayloadGuid");
        WriteLoose(PayloadFields);
        Assert.ThrowsExactly<InvalidDataException>(() => SteamAssetPackage.Read(root, _ => Assert.Fail()));
        WriteWrapper("SteamAssets/PayloadGuid");
        Directory.CreateDirectory(Path.Combine(root, "Override"));
        Assert.ThrowsExactly<InvalidDataException>(() => SteamAssetPackage.Read(root, _ => Assert.Fail()));
    }

    [TestMethod]
    public void LooseDllPayloadIsRejected()
    {
        WriteWrapper("SteamAssets/PayloadGuid");
        WriteLoose(PayloadFields);
        File.WriteAllText(Path.Combine(Loose, "probe.DLL"), "not a supported payload");
        Assert.ThrowsExactly<InvalidDataException>(() => SteamAssetPackage.Read(root, _ => Assert.Fail()));
    }

    [TestMethod]
    public void WrappedArchiveReadsOnlyTheRootManifestAndRejectsUnsafeEntries()
    {
        WriteWrapper("SteamAssets/PayloadGuid.semod");
        Directory.CreateDirectory(Path.GetDirectoryName(Loose)!);
        string path = Loose + ".semod";
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("info.json").Open()))
            writer.Write("{" + PayloadFields + "}");
        Assert.AreEqual(path, SteamAssetPackage.Read(root, _ => Assert.Fail()).Path);

        foreach (string entry in new[] { "INFO.JSON", "hidden/test.dll", "../outside.txt" })
        {
            using (var stream = File.Open(path, FileMode.Open))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update))
                archive.CreateEntry(entry);
            Assert.ThrowsExactly<InvalidDataException>(() => SteamAssetPackage.Read(root, _ => Assert.Fail()));
            using (var stream = File.Open(path, FileMode.Open))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update))
                archive.GetEntry(entry)!.Delete();
        }
    }

    private void WriteWrapper(string path) => File.WriteAllText(Path.Combine(root, "info.json"),
        "{\"GUID\":\"WrapperGuid\",\"Version\":\"1.0\",\"APISharedSteamAssets\":\"" + path + "\"}");

    private void WriteLoose(string fields)
    {
        Directory.CreateDirectory(Loose);
        File.WriteAllText(Path.Combine(Loose, "info.json"), "{" + fields + "}");
    }
}
