using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using APIShared.Compatibility;
using APIShared.Internal;
using APIShared.Units.AiMilitary;
using APIShared.Units.AiMilitary.Native;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static APIShared.Units.AiMilitary.MeleeAttackPointEvaluation;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed unsafe class MeleeAttackPointTests
    {
        [TestMethod]
        public void ASearchMustBeFreshAndTheFirstPairControlsTheDecision()
        {
            int* rows = stackalloc int[Capacity * 3];
            var contents = new Span<int>(rows, Capacity * 3);
            contents.Clear();
            var context = (IntPtr)rows;
            var empty = Read(context, 0);
            Assert.AreEqual(MeleeAttackPointResult.NoAttackPoint, Classify(empty));
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(empty, completed: false));

            rows[1] = 102;
            var emptyWithStaleFirstBuilding = Read(context, 0);
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(emptyWithStaleFirstBuilding));
            Assert.IsFalse(empty.SameRecords(emptyWithStaleFirstBuilding));
            rows[1] = 0;

            // The terminal row keeps its old attack tile and score. Only approach zero terminates.
            rows[0] = 101;
            rows[3] = 103; rows[4] = 104;
            rows[7] = 107; rows[8] = 850;
            var firstGateFailed = Read(context, 0);
            Assert.AreEqual(2, firstGateFailed.TerminatorAt);
            Assert.AreEqual(MeleeAttackPointResult.NoAttackPoint, Classify(firstGateFailed));
            rows[0] = 1001;
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(Read(context, 0)));
            rows[0] = 101;

            rows[1] = 102;
            var valid = Read(context, 0);
            Assert.IsTrue(valid.SameRecords(Read(context, 0)));
            Assert.AreEqual(MeleeAttackPointResult.AttackPoint, Classify(valid));
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(valid, pairMatches: false));
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(valid, correctIdentity: false));
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(valid, nativeResult: 0));
            rows[2] = UnreachableScore;
            Assert.IsFalse(valid.SameRecords(Read(context, 0)));
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(Read(context, 0)));

            for (int row = 0; row < Capacity; row++) rows[row * 3] = 101;
            Assert.AreEqual(MeleeAttackPointResult.Unknown, Classify(Read(context, 0)));
        }

        private static MeleeAttackPointResult Classify(AttackCandidateSnapshot snapshot, bool completed = true,
            bool pairMatches = true, bool correctIdentity = true, long nativeResult = 1) =>
            Evaluate(snapshot, pairMatches && completed, nativeResult, correctIdentity, 12, 1000,
                tile => tile == 102 ? 12 : 0, (approach, building) => approach == 101 && building == 102);

        [TestMethod]
        public void InstalledBuildingOrderKeepsTheExactObservationSpanAndItsIncomingEdges()
        {
            const int orderStart = 0x11E960, orderEnd = 0x121D4C;
            int spanStart = MeleeAttackPointNative.SiteRva, spanEnd = spanStart + MeleeAttackPointNative.SpanLength;
            byte[] file = File.ReadAllBytes(Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll"));
            using (var hash = SHA256.Create())
                Assert.AreEqual(APIShared.ApiSharedRuntime.SupportedHash,
                    BitConverter.ToString(hash.ComputeHash(file)).Replace("-", ""));
            var image = new FixesWheatAnalysis.PeImage(file);
            Assert.IsTrue(image.IsExecutable(orderStart, orderEnd - orderStart));
            CollectionAssert.AreEqual(MeleeAttackPointNative.ExpectedBytes,
                image.Read((uint)spanStart, MeleeAttackPointNative.SpanLength));
            var instructions = NativeInlineStub.Decode(image.Read(orderStart, orderEnd - orderStart),
                orderStart, "BUILDING_ORDER_DECODING");
            foreach (var instruction in instructions)
            {
                if (instruction.Op0Kind != OpKind.NearBranch64) continue;
                ulong target = instruction.NearBranch64;
                Assert.IsFalse(target > (ulong)spanStart && target < (ulong)spanEnd,
                    "No original direct branch may enter the overwritten span.");
            }
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public void EmittedStubRunsLiveFilterExactlyOnceAndPreservesBothContinuations(bool demand, bool usable)
        {
            IntPtr memory = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x40);
            Assert.AreNotEqual(IntPtr.Zero, memory);
            try
            {
                ulong start = unchecked((ulong)memory.ToInt64()), field = start + 0x700;
                ulong filterCalls = start + 0x704, demandAddress = start + 0x708;
                int observations = 0, observedTribe = 0, observedBuilding = 0, observedField = -1;
                IntPtr observedContext = IntPtr.Zero;
                Observer callback = (tribe, building, context) => {
                    observations++;
                    observedTribe = tribe; observedBuilding = building; observedContext = context;
                    observedField = Marshal.ReadInt32(new IntPtr(unchecked((long)field)));
                };
                Marshal.WriteInt32(new IntPtr(unchecked((long)demandAddress)), demand ? 1 : 0);

                var native = new Assembler(64);
                native.mov(rax, field);
                native.mov(__dword_ptr[rax], usable ? 101 : 0);
                native.inc(__dword_ptr[rax + 4]);
                native.mov(eax, 42);
                native.ret();
                Write(native, start + 0x600);

                ulong fakeBase = 0x180000000;
                var actualSpan = NativeInlineStub.Decode(MeleeAttackPointNative.ExpectedBytes,
                    fakeBase + MeleeAttackPointNative.SiteRva, "MELEE_ORIGINAL");
                MeleeAttackPointNative.ValidateOriginal(actualSpan, fakeBase,
                    fakeBase + MeleeAttackPointNative.SiteRva + MeleeAttackPointNative.SpanLength);

                var original = new Assembler(64);
                original.call(start + 0x600);
                original.AddInstruction(Instruction.Create(Code.Cmp_rm32_r32,
                    new MemoryOperand(Register.RIP, Register.None, 1, unchecked((long)field), 8, false, Register.None),
                    Register.ESI));
                original.je(start + 0x800);
                var bytes = NativeInlineStub.Assemble(original, start + 0x500);
                var instructions = NativeInlineStub.Decode(bytes, start + 0x500, "MELEE_FIXTURE");

                var program = new Assembler(64);
                program.push(rsi); program.push(rdi); program.push(r14); program.sub(rsp, 0x20);
                program.xor(esi, esi); program.mov(edi, 4390); program.mov(r14d, 808);
                MeleeAttackPointNative.Emit(program, instructions,
                    unchecked((ulong)Marshal.GetFunctionPointerForDelegate(callback).ToInt64()), start + 0x750, demandAddress);
                program.add(eax, 100);
                Return(program);
                Write(program, start);
                var zero = new Assembler(64);
                Return(zero);
                Write(zero, start + 0x800);

                int result = Marshal.GetDelegateForFunctionPointer<Execute>(memory)();
                GC.KeepAlive(callback);
                Assert.AreEqual(usable ? 142 : 42, result, "Both branches preserve the native filter's RAX.");
                Assert.AreEqual(1, Marshal.ReadInt32(new IntPtr(unchecked((long)filterCalls))));
                Assert.AreEqual(demand ? 1 : 0, observations);
                if (demand)
                {
                    Assert.AreEqual(4390, observedTribe);
                    Assert.AreEqual(808, observedBuilding);
                    Assert.AreEqual(new IntPtr(unchecked((long)start + 0x750)), observedContext);
                    Assert.AreEqual(usable ? 101 : 0, observedField, "Observe after the native filter.");
                }
            }
            finally { VirtualFree(memory, UIntPtr.Zero, 0x8000); }
        }

        private static void Return(Assembler assembler)
        {
            assembler.add(rsp, 0x20); assembler.pop(r14); assembler.pop(rdi); assembler.pop(rsi); assembler.ret();
        }

        private static void Write(Assembler assembler, ulong address)
        {
            byte[] bytes = NativeInlineStub.Assemble(assembler, address);
            Marshal.Copy(bytes, 0, new IntPtr(unchecked((long)address)), bytes.Length);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void Observer(int tribe, int building, IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int Execute();
        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")]
        private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);
    }
}
