using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.WorldMutations;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Extensions;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed class TerrainCellEditBrokerTests
    {
        private static readonly List<object> Roots = new List<object>();

        private static TerrainCellEditRegistry Registry(List<bool> demand = null, List<string> failures = null,
            Func<int, int, int> readX = null) =>
            new TerrainCellEditRegistry(() => { }, value => demand?.Add(value),
                (registration, error) => failures?.Add(registration.Key.Id + ":" + error.Message),
                readX ?? ((tile, y) => tile - y * 1000));

        [TestMethod]
        public void PhasesRunTheirOwnObserversInOrderAndActivationControlsDemand()
        {
            var trace = new List<string>();
            var demand = new List<bool>();
            var registry = Registry(demand);
            Assert.IsFalse(registry.TryRegister("a", "none", 0, null, null, out _, out string reason));
            StringAssert.Contains(reason, "at least one callback");
            Assert.IsFalse(registry.TryRegister(" ", "id", 0, (in TerrainCellEdit _) => { }, null, out _, out _));
            Assert.IsTrue(registry.TryRegister("z", "late", 5,
                (in TerrainCellEdit e) => trace.Add("z-before " + e.Kind + " " + e.TileId + " " + e.X + "," + e.Y),
                (in TerrainCellEdit e) => trace.Add("z-after"), out var late, out reason));
            Assert.AreEqual(string.Empty, reason);
            Assert.IsTrue(registry.TryRegister("a", "early", 1, null,
                (in TerrainCellEdit e) => trace.Add("a-after " + e.Kind), out var early, out _));
            Assert.IsTrue(registry.TryRegister("a", "second", 1,
                (in TerrainCellEdit e) => trace.Add("a2-before"), null, out var second, out _));
            Assert.IsFalse(registry.TryRegister("a", "early", 9, (in TerrainCellEdit _) => { }, null, out _, out _));

            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.BeforeWrite, 7042, 7);
            Assert.AreEqual(0, trace.Count, "Disabled observers ran.");

            late.SetEnabled(true); early.SetEnabled(true); second.SetEnabled(true);
            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.BeforeWrite, 7042, 7);
            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, 7042, 7);
            registry.Invoke((int)TerrainCellEditKind.Clear, TerrainCellEditRegistry.AfterObservedWrite, 12, 0);
            CollectionAssert.AreEqual(new[] {
                "a2-before", "z-before Paint 7042 42,7",
                "a-after Paint", "z-after",
                "a-after Clear", "z-after" }, trace);

            late.Dispose(); late.SetEnabled(true); early.SetEnabled(false); second.Dispose();
            trace.Clear();
            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, 1, 0);
            Assert.AreEqual(0, trace.Count);
            CollectionAssert.AreEqual(new[] { true, false }, demand);
        }

        [TestMethod]
        public void ObserverFailuresAreIsolatedAndNestedEditsAreNotObservedAgain()
        {
            var trace = new List<string>();
            var failures = new List<string>();
            TerrainCellEditRegistry registry = null;
            registry = Registry(failures: failures, readX: (tile, y) => throw new InvalidOperationException("no tiles"));
            Assert.IsTrue(registry.TryRegister("a", "throws", 0, null, (in TerrainCellEdit e) =>
            {
                trace.Add("throws x=" + e.X);
                throw new ApplicationException("observer");
            }, out var throws, out _));
            Assert.IsTrue(registry.TryRegister("b", "nested", 1, null, (in TerrainCellEdit e) =>
            {
                trace.Add("nested " + e.TileId);
                registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, e.TileId + 1, e.Y);
            }, out var nested, out _));
            throws.SetEnabled(true); nested.SetEnabled(true);
            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, 10, 2);
            registry.Invoke((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, 20, 2);
            CollectionAssert.AreEqual(new[] { "throws x=-1", "nested 10", "throws x=-1", "nested 20" }, trace);
            Assert.AreEqual(2L, registry.CallbackFailures);
            CollectionAssert.AreEqual(new[] { "throws:observer" }, failures, "Each registration reports its first failure only.");
        }

        [TestMethod]
        public void WarmedDispatchDoesNotAllocate()
        {
            var registry = Registry();
            int seen = 0;
            Assert.IsTrue(registry.TryRegister("a", "count", 0, (in TerrainCellEdit e) => seen += e.TileId & 1,
                (in TerrainCellEdit e) => seen += e.Y & 1, out var handle, out _));
            foreach (bool enabled in new[] { false, true })
            {
                handle.SetEnabled(enabled);
                for (int i = 0; i < 2000; i++) registry.Invoke(1, i & 1, i, 3);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20000; i++) registry.Invoke(1, i & 1, i, 3);
                Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before, "Dispatcher allocations with enabled=" + enabled);
            }
            Assert.IsTrue(seen > 0);
        }

        [TestMethod]
        public void AuditedSpansDecodeToTheDocumentedInstructions()
        {
            Assert.AreEqual(17, TerrainCellEditNative.Paint.Length);
            Assert.AreEqual(18, TerrainCellEditNative.Clear.Length);
            Assert.AreEqual(0x7083F, TerrainCellEditNative.Paint.ContinuationRva);
            Assert.AreEqual(0x7B002, TerrainCellEditNative.Clear.ContinuationRva);
            var paint = NativeInlineStub.Decode(TerrainCellEditNative.Paint.Bytes, 0x7082E, "paint");
            CollectionAssert.AreEqual(new[] { Mnemonic.And, Mnemonic.Cmp, Mnemonic.Je, Mnemonic.And },
                Array.ConvertAll(paint, i => i.Mnemonic));
            Assert.AreEqual(0x7083FUL, paint[2].NearBranchTarget);
            var clear = NativeInlineStub.Decode(TerrainCellEditNative.Clear.Bytes, 0x7AFF0, "clear");
            CollectionAssert.AreEqual(new[] { Mnemonic.Lea, Mnemonic.Mov, Mnemonic.Mov }, Array.ConvertAll(clear, i => i.Mnemonic));
            Assert.IsTrue(clear[0].IsIPRelativeMemoryOperand);
            var spans = TerrainCellEditNative.Spans();
            Assert.AreEqual(4, spans.Length);
        }

        // ---- Native execution of the generated stubs in private executable memory ----

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Entry();

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocation, uint protection);

        private const ulong Sentinel = 0x5A5A0000A5A50000UL;
        // Result slots written by the epilogue.
        private const int RAX = 0, RCX = 1, RDX = 2, R8 = 3, R9 = 4, R10 = 5, R11 = 6, RBX = 7, RBP = 8, R12 = 9,
            R14 = 10, R15 = 11, RDI = 12, FLAGS = 13, Slots = 14;

        private sealed class Fixture
        {
            internal readonly IntPtr Memory = VirtualAlloc(IntPtr.Zero, new UIntPtr(0x10000), 0x3000, 0x40);
            internal ulong Base => unchecked((ulong)Memory.ToInt64());
            internal ulong Main => Base + 0x1000;
            internal ulong FakeEntry => Base + 0x3000;
            internal ulong Results => Base + 0x8000;
            internal ulong Cell => Base + 0x9000;
            internal ulong Demand => Base + 0x9100;
            internal ulong ClearByte => Base + 0x9200;
            internal readonly List<(int Kind, int Phase, int Tile, int Y)> Calls = new List<(int, int, int, int)>();
            internal readonly TerrainCellEditNative.NativeCell Callback;
            internal Fixture() { Callback = (kind, phase, tile, y) => Calls.Add((kind, phase, tile, y)); Roots.Add(Callback); }
            internal ulong CallbackAddress => unchecked((ulong)Marshal.GetFunctionPointerForDelegate(Callback).ToInt64());
            internal ulong Read(int slot) => unchecked((ulong)Marshal.ReadInt64(new IntPtr((long)(Results + (ulong)slot * 8))));
        }

        private static void Write(ulong address, byte[] code) => Marshal.Copy(code, 0, new IntPtr(unchecked((long)address)), code.Length);

        // Runs one site's generated stub with the given native register values and returns the epilogue snapshot.
        private static ulong[] Run(Fixture f, TerrainCellEditNative.Site site, bool active, int tile, int y, int operation)
        {
            Marshal.WriteInt32(new IntPtr((long)f.Demand), active ? 1 : 0);
            Marshal.WriteInt32(new IntPtr((long)f.Cell), -1);
            Marshal.WriteByte(new IntPtr((long)f.ClearByte), 0xAB);
            ulong back = f.FakeEntry + (uint)site.Length;

            var epilogue = new Assembler(64);
            epilogue.push(rax); epilogue.mov(rax, f.Results);
            epilogue.mov(__qword_ptr[rax + RCX * 8], rcx); epilogue.mov(__qword_ptr[rax + RDX * 8], rdx);
            epilogue.mov(__qword_ptr[rax + R8 * 8], r8); epilogue.mov(__qword_ptr[rax + R9 * 8], r9);
            epilogue.mov(__qword_ptr[rax + R10 * 8], r10); epilogue.mov(__qword_ptr[rax + R11 * 8], r11);
            epilogue.mov(__qword_ptr[rax + RBX * 8], rbx); epilogue.mov(__qword_ptr[rax + RBP * 8], rbp);
            epilogue.mov(__qword_ptr[rax + R12 * 8], r12); epilogue.mov(__qword_ptr[rax + R14 * 8], r14);
            epilogue.mov(__qword_ptr[rax + R15 * 8], r15); epilogue.mov(__qword_ptr[rax + RDI * 8], rdi);
            epilogue.pushfq(); epilogue.pop(rcx); epilogue.mov(__qword_ptr[rax + FLAGS * 8], rcx);
            epilogue.pop(rcx); epilogue.mov(__qword_ptr[rax + RAX * 8], rcx);
            epilogue.pop(r15); epilogue.pop(r14); epilogue.pop(r13); epilogue.pop(r12);
            epilogue.pop(rsi); epilogue.pop(rdi); epilogue.pop(rbp); epilogue.pop(rbx);
            epilogue.ret();
            Write(back, NativeInlineStub.Assemble(epilogue, back));

            var main = new Assembler(64);
            main.push(rbx); main.push(rbp); main.push(rdi); main.push(rsi);
            main.push(r12); main.push(r13); main.push(r14); main.push(r15);
            main.mov(ebx, tile); main.mov(ebp, tile); main.mov(r12d, y); main.mov(r15d, operation);
            main.mov(r14, f.Cell);
            main.mov(rdi, f.ClearByte - 0xE1AFE0UL - (ulong)tile);
            main.mov(rax, Sentinel + 1); main.mov(rcx, Sentinel + 2); main.mov(r8, Sentinel + 3);
            main.mov(r9, Sentinel + 4); main.mov(r10, Sentinel + 5); main.mov(r11, Sentinel + 6);
            // The clear site reads Y from EDX.
            main.mov(edx, y);
            main.xor(esi, esi); // A known flags state before the stub.
            var original = NativeInlineStub.Decode(site.Bytes, f.FakeEntry, "fixture boundary");
            TerrainCellEditAssembly.Generate(main, original, back, site, f.Demand, f.CallbackAddress);
            main.AddUnrestrictedJmp(back);
            Write(f.Main, NativeInlineStub.Assemble(main, f.Main));

            var entry = Marshal.GetDelegateForFunctionPointer<Entry>(new IntPtr((long)f.Main));
            Roots.Add(entry);
            entry();
            var snapshot = new ulong[Slots];
            for (int i = 0; i < Slots; i++) snapshot[i] = f.Read(i);
            return snapshot;
        }

        [TestMethod]
        public void PaintStubObservesBothPhasesOnEveryPathAndPreservesTheNativeResult()
        {
            if (IntPtr.Size != 8) Assert.Inconclusive("Requires x64.");
            var f = new Fixture();
            Assert.AreNotEqual(IntPtr.Zero, f.Memory);
            foreach (int operation in new[] { 1, 2 })
            {
                f.Calls.Clear();
                ulong[] dormant = Run(f, TerrainCellEditNative.Paint, false, 7042, 9, operation);
                int dormantCell = Marshal.ReadInt32(new IntPtr((long)f.Cell));
                Assert.AreEqual(0, f.Calls.Count, "The dormant stub called managed code.");
                ulong[] active = Run(f, TerrainCellEditNative.Paint, true, 7042, 9, operation);
                int activeCell = Marshal.ReadInt32(new IntPtr((long)f.Cell));
                Assert.AreEqual(operation == 2 ? 0x1FC5FF3E : 0x1FC5FF36, dormantCell, "Displaced flag writes differ from Vanilla.");
                Assert.AreEqual(dormantCell, activeCell);
                CollectionAssert.AreEqual(dormant, active, "Registers or flags differ with active demand (operation=" + operation + ").");
                CollectionAssert.AreEqual(new[] {
                    ((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.BeforeWrite, 7042, 9),
                    ((int)TerrainCellEditKind.Paint, TerrainCellEditRegistry.AfterObservedWrite, 7042, 9) }, f.Calls,
                    "Both phases must run, including the je path (operation=" + operation + ").");
                Assert.AreEqual(Sentinel + 2, active[RCX]); Assert.AreEqual((ulong)9, active[RDX] & 0xFFFFFFFF);
                Assert.AreEqual(Sentinel + 3, active[R8]); Assert.AreEqual(Sentinel + 6, active[R11]);
            }
        }

        [TestMethod]
        public void ClearStubPreservesTheTileRefreshArgumentsAndRelocatesTheRipOperand()
        {
            if (IntPtr.Size != 8) Assert.Inconclusive("Requires x64.");
            var f = new Fixture();
            ulong[] dormant = Run(f, TerrainCellEditNative.Clear, false, 801, 4, 0);
            Assert.AreEqual(0, f.Calls.Count);
            Assert.AreEqual((byte)0, Marshal.ReadByte(new IntPtr((long)f.ClearByte)));
            ulong[] active = Run(f, TerrainCellEditNative.Clear, true, 801, 4, 0);
            Assert.AreEqual((byte)0, Marshal.ReadByte(new IntPtr((long)f.ClearByte)));
            CollectionAssert.AreEqual(dormant, active, "Registers or flags differ with active demand.");
            Assert.AreEqual(f.FakeEntry + 7 + 0x6032669UL, active[RCX], "The RIP-relative lea must keep its absolute target.");
            Assert.AreEqual(801UL, active[R8] & 0xFFFFFFFF, "mov r8d,ebp must survive for the tile-refresh call.");
            Assert.AreEqual(4UL, active[RDX] & 0xFFFFFFFF);
            CollectionAssert.AreEqual(new[] {
                ((int)TerrainCellEditKind.Clear, TerrainCellEditRegistry.BeforeWrite, 801, 4),
                ((int)TerrainCellEditKind.Clear, TerrainCellEditRegistry.AfterObservedWrite, 801, 4) }, f.Calls);
        }
    }
}
