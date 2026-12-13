using System;
using APIShared;
using Microsoft.VisualStudio.TestTools.UnitTesting;

// The deadlock safety net reaches RedBird internals by reflection. A RedBird update that renames or
// reshapes ThreadPatchScope+WindowsThreadMethods would silently drop it at runtime (only a Warning);
// this fails at build time instead, and proves the harmless warm-up calls really are harmless here.
[TestClass]
[DoNotParallelize]
public sealed class RedBirdThreadPatchPrelinkTests
{
    [TestMethod]
    public void InstalledRedBirdImportsAreBoundAndWarmed()
    {
        AppDomain.CurrentDomain.SetData(RedBirdThreadPatchPrelink.ProcessSlot, null);
        Assert.IsTrue(RedBirdThreadPatchPrelink.EnsureBound(null),
            "Every WindowsThreadMethods import must prelink and its warm-up call must return.");
        Assert.AreEqual(true, AppDomain.CurrentDomain.GetData(RedBirdThreadPatchPrelink.ProcessSlot),
            "The result is shared with the mods' source copy through the process slot.");
        Assert.IsTrue(RedBirdThreadPatchPrelink.EnsureBound(null), "A repeated call reuses the process result.");
    }
}
