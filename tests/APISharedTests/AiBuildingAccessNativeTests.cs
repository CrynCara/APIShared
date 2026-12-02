using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using APIShared;
using APIShared.Buildings;
using APIShared.Compatibility;
using APIShared.Internal;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Hooks;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class AiBuildingAccessNativeTests
    {
        private const int BuildRva = 0xC3BF0;
        private const int BuildContinue = 0xC3BFE;
        private const int SweepRva = 0xC8FB6;
        private const int SweepContinue = 0xC8FC6;
        private const int SweepNext = 0xC9044;

        [TestMethod]
        public void AuditedImagePinsBothCompleteFunctionsAndTheOriginalExemptions()
        {
            var pe = ReadInstalledImage();
            var image = new byte[0x2E4FE0 + (int)eStructs.STRUCT_MAX * sizeof(int)];
            CopyFunction(pe, image, BuildRva, 133);
            CopyFunction(pe, image, 0xC8F50, 291);
            CopyFunction(pe, image, 0x2E4FE0, (int)eStructs.STRUCT_MAX * sizeof(int));
            AiBuildingAccessNativeRuntime.ValidatePristine(image);

            var original = new[]
            {
                (eStructs.STRUCT_STABLES, 0),
                (eStructs.STRUCT_HOVEL, 1),
                (eStructs.STRUCT_TRADEPOST, 1),
                (eStructs.STRUCT_GALLOWS, 1),
                (eStructs.STRUCT_MAYPOLE, 1),
                (eStructs.STRUCT_GARDEN, 1)
            };
            foreach (var (type, exemption) in original)
                Assert.AreEqual(exemption, BitConverter.ToInt32(pe.Read(0x2E4FE0u + (uint)type * 4, 4), 0), type.ToString());
            image[SweepNext] ^= 0x01;
            Assert.ThrowsExactly<InvalidOperationException>(() => AiBuildingAccessNativeRuntime.ValidatePristine(image));
        }

        [TestMethod]
        public void InstalledBackendRunsBothProductionStubsAndTheirVanillaContinuations()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8)
                Assert.Inconclusive("The RedBird fixture requires Windows x64.");
            using (var fixture = new Fixture(ReadInstalledImage()))
            {
                var stable = eStructs.STRUCT_STABLES;
                var market = eStructs.STRUCT_TRADEPOST;
                var gallows = eStructs.STRUCT_GALLOWS;
                fixture.SetTypes(false, stable, gallows);
                Assert.AreEqual(42, fixture.CheckBuild((int)stable), "Dormant takes the original build continuation.");
                Assert.AreEqual(43, fixture.CheckSweep(stable, grouped: false), "Dormant checks the stable entrance.");
                Assert.AreEqual(44, fixture.CheckSweep(market, grouped: false), "Vanilla already skips markets in the sweep.");

                fixture.SetTypes(true, stable, gallows, eStructs.STRUCT_DANCING_BEAR);
                Assert.AreEqual(1, fixture.CheckBuild((int)stable));
                Assert.AreEqual(1, fixture.CheckBuild((int)eStructs.STRUCT_DANCING_BEAR), "High bitmap word.");
                Assert.AreEqual(42, fixture.CheckBuild((int)market), "Other types still use the original build continuation.");
                Assert.AreEqual(42, fixture.CheckBuild(-1), "Negative type never accesses the mask.");
                Assert.AreEqual(42, fixture.CheckBuild(128), "Out-of-range type never accesses the mask.");
                Assert.AreEqual(44, fixture.CheckSweep(stable, grouped: false));
                Assert.AreEqual(44, fixture.CheckSweep(eStructs.STRUCT_DANCING_BEAR, grouped: false), "High bitmap word.");
                Assert.AreEqual(43, fixture.CheckSweep(stable, grouped: true), "Keep the original grouped-record decision.");
                Assert.AreEqual(43, fixture.CheckSweep(eStructs.STRUCT_WOODCUTTERS_HUT, grouped: false), "Unlisted buildings still check entry.");

                fixture.SetTypes(false);
                Assert.AreEqual(42, fixture.CheckBuild((int)stable));
                Assert.AreEqual(43, fixture.CheckSweep(stable, grouped: false));
            }
        }

        private static FixesWheatAnalysis.PeImage ReadInstalledImage()
        {
            byte[] file = File.ReadAllBytes(Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll"));
            using (var hash = SHA256.Create())
                Assert.AreEqual(ApiSharedRuntime.SupportedHash, BitConverter.ToString(hash.ComputeHash(file)).Replace("-", ""));
            return new FixesWheatAnalysis.PeImage(file);
        }

        private static void CopyFunction(FixesWheatAnalysis.PeImage pe, byte[] image, int rva, int count) =>
            Array.Copy(pe.Read((uint)rva, count), 0, image, rva, count);

        // The real copied spans are installed with the game's backend. Continuations are
        // synthetic ABI witnesses and never execute a game search or touch a game process.
        private sealed class Fixture : IDisposable
        {
            private const int AllocationSize = 0xD0000;
            private const int Record = 0x1000, VanillaTable = 0x2000, State = 0x3000, SweepWrapper = 0x4000;
            private IntPtr memory;
            private readonly X64InlineHook build, sweep;
            private readonly BuildCall buildCall;
            private readonly SweepCall sweepCall;
            private ulong Image => unchecked((ulong)memory.ToInt64());

            internal Fixture(FixesWheatAnalysis.PeImage pe)
            {
                memory = VirtualAlloc(IntPtr.Zero, (UIntPtr)AllocationSize, 0x3000, 0x40);
                if (memory == IntPtr.Zero) throw new InvalidOperationException("Could not allocate the native test fixture.");
                try
                {
                    Copy(BuildRva, pe.Read(BuildRva, 133));
                    Copy(0xC8F50, pe.Read(0xC8F50, 291));
                    build = new X64InlineHook(Image + BuildRva, 14);
                    sweep = new X64InlineHook(Image + SweepRva, 16);
                    Assert.AreEqual(14, build.DisplacedByteCount);
                    Assert.AreEqual(16, sweep.DisplacedByteCount);
                    Assert.IsFalse(build.IsInstalled);
                    Assert.IsFalse(sweep.IsInstalled);
                    build.Generate((asm, _, _) => AiBuildingAccessNativeRuntime.EmitBuild(asm, Image, Image + State));
                    sweep.Generate((asm, _, _) => AiBuildingAccessNativeRuntime.EmitSweep(asm, Image, Image + State));

                    // The build prologue must reproduce its stack reservation, signed RAX
                    // and relocated R10 image base before continuing Vanilla.
                    Write(BuildContinue, a =>
                    {
                        Label bad = a.CreateLabel();
                        Label exit = a.CreateLabel();
                        a.mov(r11, Image);
                        a.cmp(r10, r11);
                        a.jne(bad);
                        a.cmp(eax, r8d);
                        a.jne(bad);
                        a.mov(eax, 42);
                        a.jmp(exit);
                        a.Label(ref bad);
                        a.mov(eax, -42);
                        a.Label(ref exit);
                        a.add(rsp, 0x38);
                        a.ret();
                    });
                    Write(SweepContinue, a => EmitSweepReturn(a, 43));
                    Write(SweepNext, a => EmitSweepReturn(a, 44));
                    Write(SweepWrapper, a =>
                    {
                        a.push(rbx);
                        a.push(r12);
                        a.mov(rbx, rcx);
                        a.mov(r12, rdx);
                        a.jmp(Image + SweepRva);
                    });
                    Marshal.WriteInt32(memory + VanillaTable, (int)eStructs.STRUCT_TRADEPOST * sizeof(int), 1);
                    build.Enable();
                    sweep.Enable();
                    Assert.IsTrue(NativeInlineStub.JumpMatches(memory + BuildRva, build.StubAddress));
                    Assert.IsTrue(NativeInlineStub.JumpMatches(memory + SweepRva, sweep.StubAddress));
                    Assert.IsTrue(NativeInlineStub.PaddingMatches(memory + SweepRva, 16));
                    Assert.IsTrue(FlushInstructionCache(GetCurrentProcess(), memory, (UIntPtr)AllocationSize));
                    buildCall = Marshal.GetDelegateForFunctionPointer<BuildCall>(memory + BuildRva);
                    sweepCall = Marshal.GetDelegateForFunctionPointer<SweepCall>(memory + SweepWrapper);
                }
                catch { Dispose(); throw; }
            }

            internal int CheckBuild(int type) => buildCall(IntPtr.Zero, 1, type, 0, 0);

            internal int CheckSweep(eStructs type, bool grouped)
            {
                Marshal.WriteInt16(memory + Record, 2, (short)type);
                Marshal.WriteInt32(memory + Record, 0x1D8, grouped ? 73 : 0);
                return sweepCall(memory + Record, memory + VanillaTable);
            }

            internal void SetTypes(bool enabled, params eStructs[] types)
            {
                var words = new ulong[2];
                foreach (eStructs type in types)
                    words[(int)type / 64] |= 1UL << ((int)type % 64);
                Marshal.WriteInt64(memory + State, 8, unchecked((long)words[0]));
                Marshal.WriteInt64(memory + State, 16, unchecked((long)words[1]));
                Marshal.WriteInt32(memory + State, enabled ? 1 : 0);
            }

            private static void EmitSweepReturn(Assembler a, int result)
            {
                a.mov(eax, result);
                a.pop(r12);
                a.pop(rbx);
                a.ret();
            }

            private void Write(int rva, Action<Assembler> generate)
            {
                var assembler = new Assembler(64);
                generate(assembler);
                Copy(rva, NativeInlineStub.Assemble(assembler, Image + (uint)rva));
            }

            private void Copy(int rva, byte[] bytes) => Marshal.Copy(bytes, 0, memory + rva, bytes.Length);

            public void Dispose()
            {
                if (memory == IntPtr.Zero) return;
                sweep?.Dispose();
                build?.Dispose();
                VirtualFree(memory, UIntPtr.Zero, 0x8000);
                memory = IntPtr.Zero;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int BuildCall(IntPtr manager, int owner, int type, int x, int y);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SweepCall(IntPtr record, IntPtr table);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);
    }
}
