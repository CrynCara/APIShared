using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using APIShared;
using APIShared.Internal;
using APIShared.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UnityEngine;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class AutomationSpriteProbeTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private sealed class NoMission : IMissionLifecycleCapability
        {
            public MissionContext Current => null;
            public bool TryRegisterObserver(string registrationId, Action<MissionLifecycleNotification> onStart,
                Action<MissionLifecycleNotification> onEnd, Action<MissionLifecycleNotification> onInitialization,
                out NativeCapabilityDiagnostic diagnostic) => throw new NotSupportedException();
        }

        // The read-only probes bind these private members of the installed game by name.
        [TestMethod]
        public void InstalledGameExposesTheReadSpriteAndRendererTables()
        {
            Assert.AreEqual(typeof(Sprite[][]), typeof(spriteLoader).GetField("gmSprites", Private)?.FieldType);
            Assert.AreEqual(typeof(Sprite[][]), typeof(spriteLoader).GetField("gmAltSprites", Private)?.FieldType);
            Assert.AreEqual(typeof(Dictionary<int, Chimp>), typeof(GameMap).GetField("chimps", Private)?.FieldType);
            Assert.AreEqual(typeof(SpriteRenderer), typeof(Chimp).GetField("sprRenderer")?.FieldType);
            Assert.AreEqual(typeof(Dictionary<string, string>), typeof(spriteLoader).GetField("spriteToFileMatch", Private)?.FieldType);
            Assert.AreEqual(typeof(bool), typeof(spriteLoader).GetField("spritesLoaded")?.FieldType);
        }

        // The test thread is not the validated Unity thread: every probe refuses without throwing.
        [TestMethod]
        public void ProbesOffTheUnityThreadRefuseWithoutThrowing()
        {
            var run = (AutomationRun)FormatterServices.GetUninitializedObject(typeof(AutomationRun));
            Assert.IsFalse(run.TryGetDrawnTileSprite(400, 400, out DrawnSpriteInfo info, out string reason));
            Assert.IsNull(info);
            StringAssert.Contains(reason, "Unity main thread");
            Assert.IsFalse(run.TryGetDrawnTileSprite(-1, 900, DrawnSpriteLayer.Chevron, out info, out reason));
            StringAssert.Contains(reason, "outside");
            Assert.IsFalse(run.TryGetDrawnUnitSprite(1, out info, out reason));
            StringAssert.Contains(reason, "Unity main thread");

            string path = Path.Combine(Path.GetTempPath(), "apishared-" + Guid.NewGuid().ToString("N") + ".png");
            Assert.IsFalse(run.TryCaptureScreenshot(path, out reason));
            StringAssert.Contains(reason, "Unity main thread");
            Assert.IsFalse(File.Exists(path));
        }

        // On the (simulated) Unity thread without a mission, the probes refuse before touching the map or the
        // screen, and invalid screenshot paths are refused before Unity is asked to write anything.
        [TestMethod]
        public void ProbesWithoutMissionAndInvalidScreenshotPathsRefuseOnTheUnityThread()
        {
            const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo contextField = typeof(UnityMainThreadDispatch).GetField("unityContext", statics);
            FieldInfo threadField = typeof(UnityMainThreadDispatch).GetField("unityThreadId", statics);
            object contextBefore = contextField.GetValue(null), threadBefore = threadField.GetValue(null);
            string directory = Path.Combine(Path.GetTempPath(), "apishared-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                contextField.SetValue(null, new SynchronizationContext());
                threadField.SetValue(null, Thread.CurrentThread.ManagedThreadId);
                Assert.IsTrue(UnityMainThreadDispatch.IsMainThread);
                var run = new AutomationRun(Guid.NewGuid(), new AutomationStep[0], new NoMission(), null,
                    new BepInEx.Logging.ManualLogSource("AutomationSpriteProbeFixture"), null, false);

                Assert.IsFalse(run.TryGetDrawnTileSprite(400, 400, out DrawnSpriteInfo info, out string reason));
                Assert.IsNull(info);
                Assert.AreEqual("No current mission.", reason);
                Assert.IsFalse(run.TryGetDrawnUnitSprite(3, out info, out reason));
                Assert.AreEqual("No current mission.", reason);

                foreach (string path in new[] { null, "shot.png", Path.Combine(directory, "missing", "shot.png"),
                    Path.Combine(directory, "shot.bmp") })
                {
                    Assert.IsFalse(run.TryCaptureScreenshot(path, out reason), path);
                    Assert.IsFalse(string.IsNullOrEmpty(reason));
                }
                Assert.AreEqual(0, Directory.GetFileSystemEntries(directory).Length);
            }
            finally
            {
                contextField.SetValue(null, contextBefore);
                threadField.SetValue(null, threadBefore);
                Directory.Delete(directory, true);
            }
        }
    }
}
