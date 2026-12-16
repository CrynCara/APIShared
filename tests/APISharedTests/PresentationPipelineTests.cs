using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using APIShared.Presentation;
using HarmonyLib;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    [DoNotParallelize]
    public sealed class PresentationPipelineTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

        [TestMethod]
        public void ClockCreditsElapsedTimeAndExpiresExcessWithoutReplay()
        {
            var clock = new TickCredit();
            Assert.AreEqual(1, clock.Take(0, 1000, 1000, 100, 0));
            Assert.AreEqual(4, clock.Take(4, 1000, 1000, 100, 1));
            Assert.AreEqual(1, clock.Take(1004, 1000, 1000, 100, 99));
            Assert.AreEqual(0, clock.Take(1004, 1000, 1000, 100, 0));
            Assert.AreEqual(1, clock.Take(1005, 1000, 1000, 100, 0));
            Assert.AreEqual(1, clock.Take(1035, 1000, 300, 100, 0));
            clock.Reset();
            Assert.AreEqual(1, clock.Take(5000, 1000, 300, 100, 0));
        }

        [TestMethod]
        public void InstalledDirectorEditsPreserveTimerNetworkCallWorkerCheckpointAndRelease()
        {
            var scheduler = typeof(SinglePlayerTickScheduling);
            var queue = AccessTools.DeclaredField(typeof(Director), "FramesToProcess");
            scheduler.GetField("queueField", PrivateStatic).SetValue(null, queue);
            scheduler.GetField("inEngineField", PrivateStatic).SetValue(null, AccessTools.DeclaredField(typeof(Director), "InEngine"));
            var transform = scheduler.GetMethod("EditClock", PrivateStatic);
            foreach (string name in new[] { "MyFixedUpdate", "forceEarlyEngine", "startSimThread", "stopSimThread", "runSimTickTest", "Update" })
            {
                var target = AccessTools.DeclaredMethod(typeof(Director), name);
                var original = PatchProcessor.GetOriginalInstructions(target);
                var result = ((IEnumerable<CodeInstruction>)transform.Invoke(null, new object[] { original, target })).ToList();
                Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.DeclaringType == scheduler), name);
                Assert.IsFalse(result.Any(i => i.opcode == OpCodes.Stfld && Equals(i.operand, queue)), name);
                if (name == "MyFixedUpdate")
                {
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "UpdateMultiplayer"));
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "Change"));
                }
                if (name == "runSimTickTest")
                {
                    int load = result.FindIndex(i => i.LoadsField(queue));
                    Assert.IsTrue(load > 0 && result[load - 1].opcode == OpCodes.Ldarg_0);
                    Assert.IsTrue(result[load + 1].opcode == OpCodes.Ldc_I4_0 && result[load + 2].opcode == OpCodes.Ble);
                    var claim = result.FindIndex(i => i.operand is MethodInfo m && m.Name == "ClaimTick");
                    Assert.AreEqual(result[load + 2].operand, result[claim + 1].operand);
                }
                if (name == "Update")
                {
                    Assert.IsTrue(result.Any(i => i.operand is MethodInfo m && m.Name == "returnBuffer"));
                    var compare = result.FindIndex(i => i.operand is MethodInfo m && m.Name == "RenderLimit");
                    Assert.IsTrue(compare > 0 && (result[compare + 1].opcode == OpCodes.Bge_S || result[compare + 1].opcode == OpCodes.Bge));
                    var changed = original.Select(i => new CodeInstruction(i)).ToList();
                    changed.Insert(0, new CodeInstruction(OpCodes.Ldc_I4_3));
                    var failure = Assert.ThrowsExactly<TargetInvocationException>(() =>
                        transform.Invoke(null, new object[] { changed, target }));
                    Assert.IsInstanceOfType<InvalidOperationException>(failure.InnerException);
                }
            }
        }

        [TestMethod]
        public void HighSpeedAdmissionAndSafeSaveSerializeQueueWrites()
        {
            var scheduler = typeof(SinglePlayerTickScheduling);
            var director = (Director)FormatterServices.GetUninitializedObject(typeof(Director));
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true };
            AccessTools.DeclaredField(typeof(MemoryBuffers), "bufferPool").SetValue(memory, new List<MemoryBuffers.MemBuffer> { slot });
            MemoryBuffers previous = MemoryBuffers.instance;
            var queue = AccessTools.FieldRefAccess<Director, int>("FramesToProcess");
            var inEngine = AccessTools.FieldRefAccess<Director, bool>("InEngine");
            var settings = new SinglePlayerTickRegistration();
            settings.Configure(true, 100, true);
            try
            {
                MemoryBuffers.instance = memory;
                AccessTools.DeclaredField(typeof(Director), "engineRunning").SetValue(director, true);
                AccessTools.DeclaredField(typeof(Director), "engineFrameTime").SetValue(director, 1.0 / 300);
                Set("queue", queue);
                Set("inEngine", inEngine);
                Set("running", AccessTools.FieldRefAccess<Director, bool>("engineRunning"));
                Set("frameTime", AccessTools.FieldRefAccess<Director, double>("engineFrameTime"));
                Set("pool", AccessTools.FieldRefAccess<MemoryBuffers, List<MemoryBuffers.MemBuffer>>("bufferPool"));
                Set("owner", settings);
                Set("clockMask", 63);
                Set("installed", true);
                queue(director) = 2;
                Assert.AreEqual(false, Invoke("ClaimTick", director));
                Assert.AreEqual(2, queue(director));
                slot.locked = false;
                Assert.AreEqual(true, Invoke("ClaimTick", director));
                Assert.AreEqual(1, queue(director));
                Assert.IsTrue(inEngine(director));
                object[] save = { director, false };
                Invoke("BeginSave", save);
                Assert.AreEqual(true, save[1]);
                Assert.AreEqual(0, queue(director));
                Invoke("CreditTick", director);
                Invoke("ForceTick", director);
                Assert.AreEqual(false, Invoke("ClaimTick", director));
                Assert.AreEqual(0, queue(director));
                Assert.IsTrue(inEngine(director));
                var error = new InvalidOperationException("save failed");
                Assert.AreSame(error, Invoke("EndSave", true, error));
                Invoke("CreditTick", director);
                Assert.AreEqual(1, queue(director));

                settings.Configure(true, 100, true, clockCredit: false);
                int consumed = 0;
                Parallel.Invoke(
                    () => { for (int i = 0; i < 500; i++) Invoke("CreditTick", director); },
                    () => { for (int i = 0; i < 500; i++) Invoke("CreditTick", director); },
                    () => { for (int i = 0; i < 500; i++) if ((bool)Invoke("ClaimTick", director)) consumed++; });
                Assert.AreEqual(1001, consumed + queue(director));
                AccessTools.DeclaredField(typeof(Director), "multiplayerGame").SetValue(director, true);
                Assert.IsFalse(SinglePlayerTickScheduling.IsAccelerated(director));
            }
            finally
            {
                Invoke("EndWorker", director, null);
                Set("installed", false);
                Set("owner", null);
                Set("clockMask", 0);
                Set("clockDirector", null);
                Set("saveDirector", null);
                Set("saveDepth", 0);
                MemoryBuffers.instance = previous;
            }

            void Set(string name, object value) => scheduler.GetField(name, PrivateStatic).SetValue(null, value);
            object Invoke(string name, params object[] arguments) => scheduler.GetMethod(name, PrivateStatic).Invoke(null, arguments);
        }

        [TestMethod]
        public void RadarCadenceRedrawsForNewLayoutOrSessionEvenInsideInterval()
        {
            Assert.IsFalse(RadarPresentation.ShouldDraw(50, 49, 1000, 48, 0, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 50, 1000, 49, 0, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 49, 1000, 48, 0, true));
            Assert.IsTrue(RadarPresentation.ShouldDraw(50, 1050, 1000, 50, 1040, false));
            Assert.IsTrue(RadarPresentation.ShouldDraw(0, 49, 1000, 48, 48, false));
        }

        [TestMethod]
        public void WorkerYieldsOnlyWhileUnityHasFallenBehind()
        {
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 96, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 51, 0, 15));
            Assert.IsTrue(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 90, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 0, 0, 15));
            Assert.IsFalse(SinglePlayerTickScheduling.ShouldYield(100, 1000, 50, 0, 0));
        }

        [TestMethod]
        public void DirectorUpdateReturnsClaimedReaderWhenDrawingThrows()
        {
            Type scheduler = typeof(SinglePlayerTickScheduling);
            var installed = scheduler.GetField("installed", PrivateStatic);
            var memory = (MemoryBuffers)FormatterServices.GetUninitializedObject(typeof(MemoryBuffers));
            var slot = new MemoryBuffers.MemBuffer { locked = true, processed = true };
            object[] state = { null };
            var error = new InvalidOperationException("render failed");
            try
            {
                installed.SetValue(null, true);
                scheduler.GetMethod("BeginUpdate", PrivateStatic).Invoke(null, state);
                scheduler.GetMethod("AfterClaimRead", PrivateStatic).Invoke(null, new object[] { memory, slot });
                var result = scheduler.GetMethod("EndUpdate", PrivateStatic).Invoke(null, new[] { state[0], error });
                Assert.AreSame(error, result);
                Assert.IsFalse(slot.locked);
                Assert.IsFalse(slot.gotData);
                Assert.IsTrue(slot.processed);
            }
            finally { installed.SetValue(null, false); }
        }

        [TestMethod]
        public unsafe void RadarUploadRetainsExactPixelsAndSamplesAfterSlotReuse()
        {
            Type radar = typeof(RadarPresentation);
            byte[] rented = { 12, 34, 56, 78 };
            byte[] next = { 90, 91, 92, 93 };
            var sample = new RadarProjectionSamples(97, 8, 1, 2, 3, 4, 5);
            var memory = new MemoryBuffers.MemBuffer { beingFilled = true, radarMap = rented };
            try
            {
                Set("ready", true);
                fixed (byte* address = rented)
                {
                    Set("resultAddress", (IntPtr)address);
                    Set("resultEpoch", 0);
                    Set("result", sample);
                    Set("drew", true);
                    Invoke("StampBuffer", memory);
                }
                object[] process = { null, rented, rented, null, true };
                Invoke("AfterProcess", process);
                byte[] staged = (byte[])process[2];
                Assert.AreNotSame(rented, staged);
                rented[0] = 0;
                Assert.AreEqual((byte)12, staged[0]);
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));

                memory.radarMap = next;
                fixed (byte* address = next)
                {
                    Set("resultAddress", (IntPtr)address);
                    Set("resultEpoch", 0);
                    Set("drew", false);
                    Invoke("StampBuffer", memory);
                }
                process = new object[] { null, next, next, staged, true };
                Invoke("AfterProcess", process);
                Assert.AreSame(staged, process[2]);
                Invoke("AfterUpload", staged, false, null);
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));
                Invoke("AfterUpload", staged, true, null);
                Assert.IsTrue(RadarPresentation.TryGetDisplayedProjection(out var uploaded));
                Assert.AreEqual(97L, uploaded.Sequence);
                Assert.AreEqual(5, uploaded.OddRowCenter);
                Invoke("ResetEpoch");
                Assert.IsFalse(RadarPresentation.TryGetDisplayedProjection(out _));
            }
            finally
            {
                Set("ready", false);
                Set("staged", null);
                Set("pending", default(RadarProjectionSamples));
                Set("displayed", default(RadarProjectionSamples));
                Set("epoch", 0);
                ClearResult();
            }

            void Set(string name, object value) => radar.GetField(name, PrivateStatic).SetValue(null, value);
            object Invoke(string name, params object[] arguments) => radar.GetMethod(name, PrivateStatic).Invoke(null, arguments);
            void ClearResult() => Invoke("ResetResult");
        }
    }
}
