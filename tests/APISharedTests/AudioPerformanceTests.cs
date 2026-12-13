using System;
using System.Diagnostics;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Utils;
using APIShared.Audio;
using APIShared.Events;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    [DoNotParallelize]
    public sealed class AudioPerformanceTests
    {
        public TestContext TestContext { get; set; }
        private static readonly SoundContext Context = new SoundContext(180, 1, 0, SoundPlaybackKind.Spatial, SoundSituation.ArabianIdleSwordDraw, 21, 42);
        private static readonly Func<int, bool> Valid = id => true;
        private static readonly Action<int, float, float> Original = (id, gain, pan) => { };
        private static readonly Action<SoundPreEventArgs> Pre = args => args.MultiplyVolume(1);
        private static readonly Action<SoundPostEventArgs> Post = args => { };
        private static readonly Func<bool> Disabled = () => false;
        [TestMethod]
        public void WarmDispatchAllocationAndTimingMatrix()
        {
            foreach (int count in new[] { 0, 1, 16 }) foreach (string mode in new[] { "Pre", "Post", "Mixed" }) {
                if (count == 0 && mode != "Pre") continue;
                Measure(count, mode, false);
            }
            Measure(16, "Mixed", true);
        }
        private static Action<SFXManager,int,float,float,bool,short[],int> fixturePlay;
        private static int originals;
        private static void RecordOriginal(SFXManager manager,int sound,float gain,float pan,bool unstoppable) { originals++; }
        private static void Forward(SFXManager manager,int sound,float gain,float pan,bool unstoppable,short[] buffer,int index)
            => fixturePlay(manager,sound,gain,pan,unstoppable,buffer,index);
        [TestMethod]
        public void ActualProductionGuardAndConfirmationAllocateNothingWhenDormant()
        {
            using(var inner=new DynamicMethodDefinition(typeof(SoundEvents).GetMethod("Play",BindingFlags.NonPublic|BindingFlags.Static)))
            using(var outer=new DynamicMethodDefinition(typeof(SoundIlContract).GetMethod("Play",BindingFlags.NonPublic|BindingFlags.Static))) {
                int replacements=0;
                foreach(var instruction in inner.Definition.Body.Instructions)
                    if(instruction.Operand is Mono.Cecil.MethodReference method && method.DeclaringType.FullName=="SFXManager" && method.Name=="playSound") {
                        instruction.OpCode=OpCodes.Call;instruction.Operand=inner.Definition.Module.ImportReference(typeof(AudioPerformanceTests).GetMethod(nameof(RecordOriginal),BindingFlags.NonPublic|BindingFlags.Static));replacements++;
                    }
                Assert.AreEqual(1,replacements);
                foreach(var instruction in outer.Definition.Body.Instructions)
                    if(instruction.Operand is Mono.Cecil.MethodReference method && method.DeclaringType.FullName==typeof(SoundEvents).FullName && method.Name=="Play")
                        instruction.Operand=outer.Definition.Module.ImportReference(typeof(AudioPerformanceTests).GetMethod(nameof(Forward),BindingFlags.NonPublic|BindingFlags.Static));
                fixturePlay=(Action<SFXManager,int,float,float,bool,short[],int>)inner.Generate().CreateDelegate(typeof(Action<SFXManager,int,float,float,bool,short[],int>));
                var play=(Action<SFXManager,int,float,float,bool,short[],int>)outer.Generate().CreateDelegate(typeof(Action<SFXManager,int,float,float,bool,short[],int>));
                Assert.AreEqual(0,SoundEvents.Demand.ActiveCount);
                MeasureProduction(play,"no active consumers");
                var status=typeof(SoundRuntime).GetField("playbackStatus",BindingFlags.Static|BindingFlags.NonPublic);var old=status.GetValue(null);
                try {
                    status.SetValue(null,"Ready");string owner="guard."+Guid.NewGuid();
                    for(int i=0;i<16;i++){Assert.IsTrue(SoundEvents.TryRegister(owner,i.ToString(),Pre,Post,out var handle,out _));handle.SetEnabled(false);}
                    MeasureProduction(play,"16 disabled consumers");
                } finally {status.SetValue(null,old);fixturePlay=null;}
            }
        }
        private void MeasureProduction(Action<SFXManager,int,float,float,bool,short[],int> play,string label)
        {
            const int iterations = 20000;
            PlayRepeatedly(play, 2000);

            int calls = originals;
            long bytes = ZeroAllocationWindow(() => PlayRepeatedly(play, iterations), out int attempts);
            Assert.AreEqual(iterations * attempts, originals - calls);
            Assert.AreEqual(0L, bytes, $"Dormant production path allocated in {attempts} consecutive windows ({label}).");

            long start = Stopwatch.GetTimestamp();
            PlayRepeatedly(play, iterations);
            long elapsed = Stopwatch.GetTimestamp() - start;
            TestContext.WriteLine("AUDIO_PRODUCTION_GUARD {0}: bytesPerCall=0,nsPerCall={1:F1}",
                label, elapsed * (1e9 / Stopwatch.Frequency) / iterations);
        }
        // GetAllocatedBytesForCurrentThread can jump once by less than one allocation context
        // (<8 KB) in the long-lived full-suite host (GC-timing dependent, seen only there).
        // Only such a sub-context delta is retried; 8 KB or more fails at once, so a per-call
        // object (~480 KB per window) or a growing collection still fails in the first window,
        // and one exact zero window of the full iteration count is still required.
        private const int AllocationAttempts = 3, AllocationContextBytes = 8192;
        private static long ZeroAllocationWindow(Action window, out int attempts)
        {
            for (attempts = 1; ; attempts++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                window();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (bytes == 0 || bytes >= AllocationContextBytes || attempts == AllocationAttempts) return bytes;
            }
        }
        private static void PlayRepeatedly(Action<SFXManager, int, float, float, bool, short[], int> play, int iterations)
        {
            for (int i = 0; i < iterations; i++)
                play(null, 180, 1, 0, false, null, 0);
        }

        [TestMethod]
        public void GeneratedProductionFastGuardContainsNoAllocationBeforeOriginalReturn()
        {
            using(var definition=new DynamicMethodDefinition(typeof(SoundEvents).GetMethod("Play",BindingFlags.NonPublic|BindingFlags.Static))) {
                bool found=false;
                foreach(var instruction in definition.Definition.Body.Instructions) {
                    if(instruction.OpCode==OpCodes.Newobj||instruction.OpCode==OpCodes.Newarr||instruction.OpCode==OpCodes.Box)Assert.Fail("Allocation precedes production fast return: "+instruction);
                    if(instruction.Operand is Mono.Cecil.MethodReference method && method.DeclaringType.FullName=="SFXManager" && method.Name=="playSound") {found=true;break;}
                }
                Assert.IsTrue(found);
            }
            using(var definition=new DynamicMethodDefinition(typeof(SoundIlContract).GetMethod("Play",BindingFlags.NonPublic|BindingFlags.Static)))
                foreach(var instruction in definition.Definition.Body.Instructions)
                    Assert.IsFalse(instruction.OpCode==OpCodes.Newobj||instruction.OpCode==OpCodes.Newarr||instruction.OpCode==OpCodes.Box,"Outer wrapper allocates.");
        }
        private void Measure(int count, string mode, bool disabled)
        {
            var registry = new InterceptionEvent<SoundPreEventArgs, SoundPostEventArgs>();
            for (int i=0;i<count;i++) registry.TryRegister("benchmark",i.ToString(),mode=="Post"?null:Pre,mode=="Pre"?null:Post,out _,isActive:disabled?Disabled:null);
            const int iterations=20000;
            DispatchRepeatedly(registry, 2000);
            var times = new long[5];
            long totalBytes = 0;

            // Keep the timer and its runtime initialization out of the allocation windows.
            bool dormant = count == 0 || disabled;
            for (int sample = 0; sample < times.Length; sample++)
            {
                long bytes;
                if (dormant)
                {
                    bytes = ZeroAllocationWindow(() => DispatchRepeatedly(registry, iterations), out int attempts);
                    Assert.AreEqual(0L, bytes, $"Dormant dispatch allocated after warm-up for {count} {mode} registrations, disabled={disabled}, sample={sample}, attempts={attempts}.");
                }
                else
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    DispatchRepeatedly(registry, iterations);
                    bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                }
                totalBytes += bytes;
            }

            for (int sample = 0; sample < times.Length; sample++)
            {
                long start = Stopwatch.GetTimestamp();
                DispatchRepeatedly(registry, iterations);
                times[sample] = Stopwatch.GetTimestamp() - start;
            }
            Array.Sort(times);
            TestContext.WriteLine("AUDIO_BENCH registrations={0},mode={1},disabled={2},bytesPerCall={3:F1},nsPerCall={4:F1}",
                count, mode, disabled, totalBytes / (double)(iterations * times.Length),
                times[times.Length / 2] * (1e9 / Stopwatch.Frequency) / iterations);
        }

        private static void DispatchRepeatedly(InterceptionEvent<SoundPreEventArgs, SoundPostEventArgs> registry,
            int iterations)
        {
            for (int i = 0; i < iterations; i++)
                SoundEvents.Dispatch(Context, false, Valid, Original, registry);
        }
    }
}
