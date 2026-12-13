using APIShared.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace APISharedTests
{
    [TestClass]
    public class NestedModInstallationTests
    {
        private const string Guid = "WindowsMemoryDiagnostics_Serp";
        private const string Name = "Windows Memory Diagnostics";
        private const string Manifest = "{\"GUID\":\"windowsmemorydiagnostics_serp\",\"NetworkMode\":0}";
        private string fixture;
        private string root;

        [TestInitialize]
        public void CreateLayout()
        {
            fixture = Path.Combine(Path.GetTempPath(), "apishared-mods-" + System.Guid.NewGuid().ToString("N"));
            root = Path.Combine(fixture, "BepInEx", "plugins");
            Directory.CreateDirectory(root);
        }

        [TestCleanup]
        public void RemoveLayout() => Directory.Delete(fixture, recursive: true);

        [TestMethod]
        public void FindsTheNestedManifestOnceEvenWithSeveralLoadedDlls()
        {
            string directory = WriteMod(Path.Combine(root, "plugins", Guid), Manifest);
            string dll = Path.Combine(directory, "bin", "Diagnostics.dll");
            var findings = NestedModInstallation.Find(root, new[] {
                (Guid, Name, dll), (Guid, Name, Path.Combine(directory, "Another.dll"))
            }, Array.Empty<string>());
            Assert.AreEqual(1, findings.Count);
            Assert.AreEqual((Guid, Name, directory), findings[0]);
        }

        [TestMethod]
        public void DirectModAccountsForDllsInItsSubfoldersAndRegisteredNestedModsAreIgnored()
        {
            string direct = WriteMod(Path.Combine(root, Guid), Manifest);
            string copy = WriteMod(Path.Combine(direct, "bin", "copy"), Manifest);
            string nested = WriteMod(Path.Combine(root, "plugins", Guid), Manifest);
            var plugins = new[] {
                (Guid, Name, Path.Combine(direct, "Diagnostics.dll")),
                (Guid, Name, Path.Combine(copy, "Diagnostics.dll")),
            };
            Assert.IsEmpty(NestedModInstallation.Find(root, plugins, Array.Empty<string>()));
            Assert.IsEmpty(NestedModInstallation.Find(root,
                new[] { (Guid, Name, Path.Combine(nested, "Diagnostics.dll")) }, new[] { Guid.ToLowerInvariant() }));
        }

        [TestMethod]
        public void UnprovenAndOutsideLayoutsAreIgnored()
        {
            string invalid = WriteMod(Path.Combine(root, "plugins", "invalid"), "{");
            string foreign = WriteMod(Path.Combine(root, "plugins", "foreign"), "{\"GUID\":\"other\"}");
            string outside = WriteMod(Path.Combine(root + "-other", "plugins", Guid), Manifest);
            var plugins = new[] {
                (Guid, Name, Path.Combine(root, "plugins", "unknown", "Diagnostics.dll")),
                (Guid, Name, Path.Combine(invalid, "Diagnostics.dll")),
                (Guid, Name, Path.Combine(foreign, "Diagnostics.dll")),
                (Guid, Name, Path.Combine(outside, "Diagnostics.dll")),
            };
            Assert.IsEmpty(NestedModInstallation.Find(root, plugins, Array.Empty<string>()));
        }

        private static string WriteMod(string directory, string manifest)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "info.json"), manifest);
            return directory;
        }
    }
}
