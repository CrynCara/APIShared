using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using RedBird.Core.Memory;
using RedBird.Core.Memory.Managed;
using SHCDESE.API;
using SHCDESE.Interop;
using APIShared.Audio;
using APIShared;
using BepInEx.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    // Production hooks (SoundRuntime.CreateHooks: real bridges, demand bytes, OnWrapper/OnEmit and
    // RedBird trampolines) on private copies of the real wrapper and emitter. A native loop calls the
    // copied wrapper, so each sample has one managed->native transition for 20000 wrapper calls.
    // Desktop CLR on the test host, not Unity Mono: transition costs differ in game.
    [TestClass]
    [DoNotParallelize]
    public sealed unsafe class AudioBridgeBenchmarkTests
    {
        public TestContext TestContext { get; set; }
        private static readonly List<object> roots = new List<object>();
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Loop(int count);
        private const int Calls = 20000, Rounds = 31;

        [TestMethod]
        public void DormantAndObservedWrapperCostOnCopiedNativeCode()
        {
            string game = APISharedTests.InstalledTestEnvironment.GameDirectory();
            var files = new InstalledAudioFiles(game); files.Validate();
            byte[] image = File.ReadAllBytes(files.Native);
            IntPtr vanilla = Page(image, out IntPtr vanillaManager);
            var vanillaLoop = LoopOver(vanilla, out _);
            // Unattributed origin: the loop's return PC maps to a small non-catalog RVA, which the
            // native return filter keeps out of managed code. Catalog origin: it maps to 0x1700D2
            // (Arabian draw, effect 180, flag 0) with current unit 0, the rejected-attribution path
            // minus UnitAccess work.
            var plainLoop = Install(image, null, out IntPtr plainManager);
            var catalogLoop = Install(image, 0x1700D2, out IntPtr catalogManager);

            var status = typeof(SoundRuntime).GetField("playbackStatus", BindingFlags.Static | BindingFlags.NonPublic); var old = status.GetValue(null);
            bool wasReady = SoundContextPolicy.Active; SoundRegistration source = null, playback = null, selected = null;
            var process = Process.GetCurrentProcess(); var priority = process.PriorityClass; var threadPriority = System.Threading.Thread.CurrentThread.Priority;
            try
            {
                Assert.AreEqual(0, SoundEvents.Demand.ActiveCount); Assert.AreEqual(0, SoundSourceEvents.Demand.ActiveCount);
                status.SetValue(null, "Ready"); SoundContextPolicy.SetReady(true);
                string owner = "bridge.bench." + Guid.NewGuid();
                Assert.IsTrue(SoundSourceEvents.TryRegister(owner, "source", (ref SoundSourceArgs a) => { }, out source, out _));
                Assert.IsTrue(SoundEvents.TryRegister(owner, "playback", a => { }, null, out playback, out _));
                // A playback registration selecting another source (Unit75.Source03): the 0x1700D2 origin
                // is a catalog source without demand and must stay native.
                Assert.IsTrue(SoundSourceSelection.TryCreate(new[] { "Unit75.Source03" }, null, out var other, out string reason), reason);
                Assert.IsTrue(SoundEvents.TryRegister(owner, "selected", a => { }, null, other, out selected, out _));
                void Only(SoundRegistration on) { foreach (var handle in new[] { source, playback, selected }) if (handle != on) handle.SetEnabled(false); on?.SetEnabled(true); }
                var modes = new (string Name, Action Apply, Loop Loop, IntPtr Manager)[] {
                    ("vanilla-unhooked", () => Only(null), vanillaLoop, vanillaManager),
                    ("dormant", () => Only(null), plainLoop, plainManager),
                    ("source-demand-unattributed", () => Only(source), plainLoop, plainManager),
                    ("playback-demand-unattributed", () => Only(playback), plainLoop, plainManager),
                    ("playback-demand-catalog-rejected", () => Only(playback), catalogLoop, catalogManager),
                    ("selected-playback-catalog-unselected", () => Only(selected), catalogLoop, catalogManager),
                };
                var samples = modes.Select(_ => new List<double>()).ToArray(); var bytes = new long[modes.Length];
                var wrapperBytes = new byte[modes.Length]; var emitterBytes = new byte[modes.Length];
                // Raised priority reduces scheduler noise on a shared machine; restored below.
                process.PriorityClass = ProcessPriorityClass.High; System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Highest;
                for (int round = -2; round < Rounds; round++)
                    for (int index = 0; index < modes.Length; index++)
                    {
                        // Alternate the mode order each round so drift affects every mode alike.
                        int mode = (round & 1) == 0 ? index : modes.Length - 1 - index;
                        modes[mode].Apply();
                        wrapperBytes[mode] = SoundNativeDemand.WrapperValue; emitterBytes[mode] = SoundNativeDemand.EmitterValue;
                        double ns = Sample(modes[mode].Loop, modes[mode].Manager, out long allocated);
                        if (round < 0) continue;
                        samples[mode].Add(ns); bytes[mode] += allocated;
                    }
                process.PriorityClass = priority; System.Threading.Thread.CurrentThread.Priority = threadPriority;
                for (int mode = 0; mode < modes.Length; mode++)
                {
                    var sorted = samples[mode].OrderBy(value => value).ToArray();
                    Assert.AreEqual(0L, bytes[mode], modes[mode].Name + " allocates.");
                    TestContext.WriteLine("AUDIO_BRIDGE_BENCH mode={0},wrapperByte={1},emitterByte={2},bytesPerCall={3:F1},nsPerCallMin={4:F2},nsPerCallMedian={5:F2},samples={6}x{7}",
                        modes[mode].Name, wrapperBytes[mode], emitterBytes[mode], bytes[mode] / (double)(Rounds * Calls), sorted[0], sorted[sorted.Length / 2], Rounds, Calls);
                }
                Assert.AreEqual(0, (int)wrapperBytes[1]); Assert.AreEqual(0, (int)emitterBytes[1]);
                Assert.AreEqual(1, (int)wrapperBytes[2]); Assert.AreEqual(0, (int)emitterBytes[2]);
                Assert.AreEqual(1, (int)wrapperBytes[3]); Assert.AreEqual(1, (int)emitterBytes[3]);
                Assert.AreEqual(1, (int)wrapperBytes[5]); Assert.AreEqual(1, (int)emitterBytes[5]);
            }
            finally
            {
                process.PriorityClass = priority; System.Threading.Thread.CurrentThread.Priority = threadPriority;
                source?.SetEnabled(false); playback?.SetEnabled(false); selected?.SetEnabled(false); status.SetValue(null, old); SoundContextPolicy.SetReady(wasReady);
            }
        }

        // These bounded functional cases reuse the benchmark's copied wrapper/emitter,
        // real bridges and OnWrapper/OnEmit. They force private-runtime readiness;
        // actual startup hashing, Unity Mono and audible acceptance stay separate.
        [TestMethod]
        public void MeleePainCopiedNativePathMarksOnlyAdmittedPlayback()
        {
            byte[] image = PainImage();
            WithPainPlayback(registration => {
                foreach (int origin in new[] { 0x196E17, 0x196F68 })
                {
                    Assert.IsTrue(SoundSources.TryGet(origin, out var source));
                    var fixture = InstallPain(image, origin, true, false);
                    int sound = source.Effects[0];
                    registration.SetEnabled(false);
                    short[] ordinary = CapturePain(fixture, sound, 0, IntPtr.Zero);
                    registration.SetEnabled(true);
                    AssertPain(CapturePain(fixture, sound, 0, IntPtr.Zero), ordinary, sound, SoundSituation.MeleePain, source.Key);
                    AssertOrdinary(CapturePain(fixture, 1, 0, IntPtr.Zero), 1);
                    registration.SetEnabled(false);
                    AssertOrdinary(CapturePain(fixture, sound, 0, IntPtr.Zero), sound);
                    registration.SetEnabled(true);
                }
                AssertOrdinary(CapturePain(InstallPain(image, 0x196E17, false, false), 120, 0, IntPtr.Zero), 120);
                AssertOrdinary(CapturePain(InstallPain(image, 0x196E17, true, false, true), 120, 0, IntPtr.Zero), 120);
                AssertOrdinary(CapturePain(InstallPain(image, 0x196E18, true, false), 120, 0, IntPtr.Zero), 120);
            });
        }

        [TestMethod]
        public void ProjectilePainCopiedNativePathChecksRealLookupAndCallerFrame()
        {
            byte[] image = PainImage();
            using (var world = new PainWorld())
            {
                WithPainPlayback(registration => {
                    const int sound = 120;
                    var fixture = InstallPain(image, 0x193851, false, true);
                    registration.SetEnabled(false);
                    short[] ordinary = CapturePain(fixture, sound, 1, world.Manager);
                    registration.SetEnabled(true);
                    AssertPain(CapturePain(fixture, sound, 1, world.Manager), ordinary, sound, SoundSituation.ProjectilePain, "ProjectilePain");
                    // Traverse actual frame reads, public UnitAccess/SE lookup and the
                    // same-manager join. No liveness/lookup predicate is doubled.
                    world.Unit->r_CurrentHealth = 0;
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    world.Reset(); world.Unit->r_IsKilledByProjectile = 1;
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    world.Reset(); world.Unit->r_GlobalId = 0;
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    world.Reset(); world.Unit->r_CurrentTilePositionY = 24;
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    world.Reset();
                    foreach (long slot in new long[] { 0, -1, 2 }) AssertOrdinary(CapturePain(fixture, sound, slot, world.Manager), sound);
                    AssertOrdinary(CapturePain(fixture, sound, 1, IntPtr.Zero), sound);
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager + 1), sound);
                    world.SetArrayAvailable(false);
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    world.SetArrayAvailable(true);
                    AssertOrdinary(CapturePain(fixture, 155, 1, world.Manager), 155);
                    // A positive control after the rejections catches sticky scope failure.
                    AssertPain(CapturePain(fixture, sound, 1, world.Manager), ordinary, sound, SoundSituation.ProjectilePain, "ProjectilePain");
                    registration.SetEnabled(false);
                    AssertOrdinary(CapturePain(fixture, sound, 1, world.Manager), sound);
                    registration.SetEnabled(true);
                    AssertOrdinary(CapturePain(InstallPain(image, 0x193851, false, false), sound, 1, world.Manager), sound);
                    AssertOrdinary(CapturePain(InstallPain(image, 0x193851, false, true, true), sound, 1, world.Manager), sound);
                });
            }
        }

        private static byte[] PainImage()
        {
            var files = new InstalledAudioFiles(InstalledTestEnvironment.GameDirectory());
            files.Validate(); return File.ReadAllBytes(files.Native);
        }
        private static void WithPainPlayback(Action<SoundRegistration> exercise)
        {
            var status = typeof(SoundRuntime).GetField("playbackStatus", BindingFlags.Static | BindingFlags.NonPublic);
            object previous = status.GetValue(null); bool wasReady = SoundContextPolicy.Active;
            SoundRegistration registration = null;
            try
            {
                Assert.AreEqual(0, SoundEvents.Demand.ActiveCount); Assert.AreEqual(0, SoundSourceEvents.Demand.ActiveCount);
                Assert.AreEqual(0, SoundNativeDemand.ArmedValue);
                status.SetValue(null, "Ready"); SoundContextPolicy.SetReady(true);
                Assert.IsTrue(SoundSourceSelection.TryCreate(null, new[] { SoundSituation.MeleePain, SoundSituation.ProjectilePain }, out var selection, out string reason), reason);
                Assert.IsTrue(SoundEvents.TryRegister("bridge.pain." + Guid.NewGuid(), "playback", a => { }, null, selection, out registration, out reason), reason);
                exercise(registration);
            }
            finally { registration?.SetEnabled(false); status.SetValue(null, previous); SoundContextPolicy.SetReady(wasReady); }
        }
        private static void AssertOrdinary(short[] record, int sound)
        {
            Assert.AreEqual((short)sound, record[3], "Forward the original sound unchanged.");
            Assert.AreEqual((short)-1, record[11], "A rejected call must retain its native unmarked record.");
            Assert.AreEqual(SoundSituation.Unknown, SoundContextPolicy.Read(record, 0, sound, 1, 0).Situation);
        }
        private static void AssertPain(short[] record, short[] ordinary, int sound, SoundSituation situation, string key)
        {
            for (int word = 0; word < record.Length; word++)
                if (word != 11) Assert.AreEqual(ordinary[word], record[word], "Only marker word 11 may change: " + word);
            Assert.AreNotEqual((short)-1, record[11]);
            var context = SoundContextPolicy.Read(record, 0, sound, 1, 0);
            Assert.AreEqual(situation, context.Situation); Assert.AreEqual(key, context.SourceKey);
            Assert.AreEqual(SituationEvidence.NativeAudited, context.SituationEvidence); Assert.IsNull(context.UnitType);
        }
        private static short[] CapturePain(PainFixture fixture, int sound, long victim, IntPtr manager)
        {
            Marshal.WriteInt32(fixture.Manager, 8, 0); IntPtr buffer = Marshal.ReadIntPtr(fixture.Manager);
            new Span<byte>(buffer.ToPointer(), SoundContextPolicy.RecordWords * sizeof(short)).Clear();
            fixture.Call(sound, victim, manager, 17, 23);
            Assert.AreEqual(1, Marshal.ReadInt32(fixture.Manager, 8), "Append exactly one native record for both accepted and rejected calls.");
            Assert.AreEqual(0, SoundNativeDemand.ArmedValue, "The actual marker scope must always disarm.");
            var record = new short[SoundContextPolicy.RecordWords]; Marshal.Copy(buffer, record, 0, record.Length); return record;
        }
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void PainCall(int sound, long victim, IntPtr manager, int x, int y);
        private sealed class PainFixture { internal IntPtr Manager; internal PainCall Call; }
        private static PainFixture InstallPain(byte[] image, int origin, bool meleeReady, bool projectileReady, bool flagged = false)
        {
            IntPtr page = Page(image, out IntPtr manager);
            var runtime = new SoundRuntime(new ManualLogSource("audio-pain-fixture"), new NativeOwnershipRegistry());
            var code = RedBird.X64.Assembly.ExecutableFunction.Create(asm => {
                // Save fifth incoming argument before allocating the frame. Three pushes
                // plus 0x80 locals keep Win64 CALL alignment and all spills in bounds.
                asm.mov(eax, __dword_ptr[rsp + 0x28]);
                asm.push(rbx); asm.push(rbp); asm.push(rdi); asm.sub(rsp, 0x80);
                asm.mov(ebx, ecx); asm.mov(rbp, rdx); asm.mov(rdi, r8);
                asm.mov(ecx, 123); asm.mov(edx, r9d); asm.mov(r8d, eax); asm.mov(r9d, ebx);
                asm.xor(r10, r10);
                for (int offset = 0x20; offset < 0x80; offset += 8) asm.mov(__qword_ptr[rsp + offset], r10);
                // Wrapper-entry RSP is one return word below this frame. Production
                // frame+0x30/+0x78 must therefore read exactly these two caller slots.
                asm.mov(__qword_ptr[rsp + 0x28], rbp); asm.mov(__qword_ptr[rsp + 0x70], rdi);
                asm.mov(rax, unchecked((ulong)(page + (flagged ? 64 : 0)).ToInt64())); asm.call(rax);
                asm.add(rsp, 0x80); asm.pop(rdi); asm.pop(rbp); asm.pop(rbx); asm.ret();
            });
            var decoder = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(ReadCode(code.EntryPoint, 256)));
            decoder.IP = unchecked((ulong)code.EntryPoint.ToInt64()); Iced.Intel.Instruction call;
            do { call = decoder.Decode(); Assert.AreNotEqual(Iced.Intel.Code.INVALID, call.Code); } while (call.Mnemonic != Iced.Intel.Mnemonic.Call);
            typeof(SoundRuntime).GetField("moduleBase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, call.NextIP - (ulong)origin);
            typeof(SoundRuntime).GetField("meleePainReady", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, meleeReady);
            typeof(SoundRuntime).GetField("projectilePainReady", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, projectileReady);
            ulong wrapper = unchecked((ulong)page.ToInt64());
            runtime.CreateHooks(wrapper, wrapper + 64, wrapper + 256, suspendThreads: false);
            runtime.ValidateHooks(wrapper, wrapper + 64, wrapper + 256);
            runtime.WrapperHook.Enable(); runtime.FlagWrapperHook.Enable(); runtime.EmitHook.Enable();
            runtime.ValidateHooks(wrapper, wrapper + 64, wrapper + 256);
            var result = new PainFixture { Manager = manager, Call = Marshal.GetDelegateForFunctionPointer<PainCall>(code.EntryPoint) };
            // Published hooks/private pages follow the existing fixture's process
            // lifetime; every registration is disabled in the surrounding finally.
            roots.Add(runtime); roots.Add(code); roots.Add(result.Call); return result;
        }
        private sealed class PainWorld : IDisposable
        {
            private static readonly FieldInfo singleton = typeof(GameUnitManagerAPI).GetField("_lazy", BindingFlags.Static | BindingFlags.NonPublic);
            private readonly object previous = singleton.GetValue(null); // Never evaluate the real Lazy.
            private readonly GameUnitManagerAPI api;
            internal readonly IntPtr Manager = Marshal.AllocHGlobal(0x65C + 2 * sizeof(GameUnit));
            internal GameUnit* Unit => (GameUnit*)((byte*)Manager + 0x65C + 0x490);
            internal PainWorld()
            {
                try
                {
                    Assert.AreEqual(0x490, sizeof(GameUnit), "Require the real supported SE layout.");
                    new Span<byte>(Manager.ToPointer(), 0x65C + 2 * sizeof(GameUnit)).Clear();
                    api = (GameUnitManagerAPI)FormatterServices.GetUninitializedObject(typeof(GameUnitManagerAPI));
                    typeof(GameUnitManagerAPI).GetField("_unitManager", BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(api, Pointer.Box(Manager.ToPointer(), typeof(GameUnitManager*)));
                    SetArrayAvailable(true); Reset();
                    // Existing BuildingRepair fixture pattern. Unsupported CLR readonly
                    // replacement must fail, never fall back to the real constructor.
                    singleton.SetValue(null, new Lazy<GameUnitManagerAPI>(() => api)); Assert.AreSame(api, GameUnitManagerAPI.Instance);
                }
                catch { singleton.SetValue(null, previous); Marshal.FreeHGlobal(Manager); throw; }
            }
            internal void SetArrayAvailable(bool available) => typeof(GameUnitManagerAPI).GetField("_unitArray", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(api, new SimpleNativeArray<GameUnit>(available ? (byte*)Unit : null, 1));
            internal void Reset()
            {
                *Unit = default; Unit->r_CurrentHealth = 1; Unit->r_GlobalId = 7; Unit->r_IsKilledByProjectile = 0;
                Unit->r_CurrentTilePositionX = 17; Unit->r_CurrentTilePositionY = 23;
            }
            public void Dispose()
            {
                singleton.SetValue(null, previous); Assert.AreSame(previous, singleton.GetValue(null), "Restore the original Lazy before freeing fixture memory.");
                Marshal.FreeHGlobal(Manager);
            }
        }

        // One SoundRuntime with production hooks on its own copied page; returns the loop over it.
        private static Loop Install(byte[] image, int? catalogReturnRva, out IntPtr manager)
        {
            IntPtr page = Page(image, out manager);
            var runtime = new SoundRuntime(new ManualLogSource("audio-bench"), new NativeOwnershipRegistry());
            ulong wrapper = unchecked((ulong)page.ToInt64()), flag = wrapper + 64, emit = wrapper + 256;
            // The loop's return PC defines the simulated module base; CreateHooks builds the native
            // return filter from it, so it must be known before the hooks are created.
            var loop = LoopOver(page, out IntPtr entry);
            var decoder = Iced.Intel.Decoder.Create(64, new Iced.Intel.ByteArrayCodeReader(ReadCode(entry, 64)));
            decoder.IP = unchecked((ulong)entry.ToInt64());
            Iced.Intel.Instruction call;
            do call = decoder.Decode(); while (call.Mnemonic != Iced.Intel.Mnemonic.Call);
            ulong moduleBase = catalogReturnRva.HasValue ? call.NextIP - (ulong)catalogReturnRva.Value : call.NextIP - 0x10000;
            typeof(SoundRuntime).GetField("moduleBase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, moduleBase);
            runtime.CreateHooks(wrapper, flag, emit, suspendThreads: false);
            runtime.ValidateHooks(wrapper, flag, emit);
            runtime.WrapperHook.Enable(); runtime.FlagWrapperHook.Enable(); runtime.EmitHook.Enable();
            runtime.ValidateHooks(wrapper, flag, emit);
            roots.Add(runtime);
            typeof(SoundRuntime).GetField("killReady", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, true);
            IntPtr unit = Marshal.AllocHGlobal(8); Marshal.WriteInt64(unit, 0); roots.Add(unit);
            typeof(SoundRuntime).GetField("currentUnit", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(runtime, Pointer.Box(unit.ToPointer(), typeof(int*)));
            return loop;
        }
        private static byte[] ReadCode(IntPtr pointer, int length) { var bytes = new byte[length]; Marshal.Copy(pointer, bytes, 0, length); return bytes; }

        private static double Sample(Loop loop, IntPtr manager, out long bytes)
        {
            Marshal.WriteInt32(manager, 8, 0);
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            loop(Calls);
            long elapsed = Stopwatch.GetTimestamp() - start; bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            IntPtr records = Marshal.ReadIntPtr(manager);
            Assert.AreEqual(Calls, Marshal.ReadInt32(manager, 8), "Each wrapper call appends exactly one record.");
            Assert.AreEqual((short)180, Marshal.ReadInt16(records, (Calls - 1) * 42 + 6));
            return elapsed * (1e9 / Stopwatch.Frequency) / Calls;
        }

        // Copies of wrapper 0x2960 (+0), flagged wrapper 0x2990 (+64) and emitter 0x1A41E0 (+256) with
        // their manager LEA and emitter CALL relocated into the page; manager at +1024.
        private static IntPtr Page(byte[] image, out IntPtr manager)
        {
            IntPtr page = VirtualAlloc(IntPtr.Zero, new UIntPtr(4096), 0x3000, 0x40);
            Assert.AreNotEqual(IntPtr.Zero, page);
            Marshal.Copy(image, Offset(image, NativeContract.WrapperRva), page, 40);
            Marshal.Copy(image, Offset(image, NativeContract.FlagWrapperRva), page + 64, 40);
            Marshal.Copy(image, Offset(image, NativeContract.EmitRva), page + 256, 137);
            foreach (int at in new[] { 0, 64 }) { Marshal.WriteInt32(page, at + 21, 1024 - (at + 25)); Marshal.WriteInt32(page, at + 31, 256 - (at + 35)); }
            IntPtr records = Marshal.AllocHGlobal(42 * (Calls + 64));
            manager = page + 1024; Marshal.WriteIntPtr(manager, records); Marshal.WriteInt32(manager, 8, 0);
            roots.Add(page); roots.Add(records);
            return page;
        }
        private static Loop LoopOver(IntPtr target, out IntPtr entry)
        {
            var code = RedBird.X64.Assembly.ExecutableFunction.Create(asm => {
                var next = asm.CreateLabel();
                asm.push(rbx); asm.push(rbp); asm.sub(rsp, 0x28);
                asm.mov(ebx, ecx);
                asm.Label(ref next);
                asm.mov(ecx, 123); asm.mov(edx, -17); asm.mov(r8d, 300); asm.mov(r9d, 180);
                asm.mov(rax, unchecked((ulong)target.ToInt64()));
                asm.call(rax);
                asm.dec(ebx); asm.jne(next);
                asm.add(rsp, 0x28); asm.pop(rbp); asm.pop(rbx); asm.ret();
            });
            var loop = Marshal.GetDelegateForFunctionPointer<Loop>(code.EntryPoint);
            roots.Add(code); roots.Add(loop); entry = code.EntryPoint;
            return loop;
        }
        private static int Offset(byte[] image, int rva)
        {
            int pe = BitConverter.ToInt32(image, 0x3C), count = BitConverter.ToUInt16(image, pe + 6), optional = BitConverter.ToUInt16(image, pe + 20);
            for (int i = 0; i < count; i++) { int h = pe + 24 + optional + i * 40, start = BitConverter.ToInt32(image, h + 12), size = BitConverter.ToInt32(image, h + 16);
                if (rva >= start && rva < start + size) return BitConverter.ToInt32(image, h + 20) + rva - start; }
            throw new InvalidOperationException("Unmapped test RVA");
        }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protection);
    }
}
