using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.Units;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RedBird.X64.Assembly;
using static Iced.Intel.AssemblerRegisters;

namespace APISharedTests
{
    [TestClass]
    public sealed class UnitVariantRangeTests
    {
        private const ulong Module = 0x7FF600000000;

        [TestMethod]
        public void AttackRangeIsValidatedAndCountsAsAValue()
        {
            Assert.IsFalse(new UnitVariantValues { AttackRange = 0 }.Validate(out _));
            Assert.IsFalse(new UnitVariantValues { AttackRange = UnitVariantValues.MaximumAttackRange + 1 }.Validate(out _));
            var row = new UnitVariantValues { AttackRange = 70 };
            Assert.IsTrue(row.Validate(out _));
            Assert.IsFalse(row.IsEmpty);
            Assert.AreEqual(70, row.Copy().AttackRange);
        }

        [TestMethod]
        public void TableRebuildKeepsCurrentMembersAndClearsTheRest()
        {
            WithTable(16, (table, memory) =>
            {
                table.Begin();
                Assert.IsTrue(table.Set(3, 77, 70));
                Assert.IsTrue(table.Set(5, 78, 40));
                table.End();
                Assert.AreEqual(2, table.ActiveCount);
                Assert.IsTrue(table.TryRead(3, 77, out int range)); Assert.AreEqual(70, range);
                Assert.IsFalse(table.TryRead(3, 99, out _), "a reused slot with another GlobalId keeps the carrier range");
                Assert.AreEqual(UnitVariantSlotTable.Pack(70, 77), Marshal.ReadInt64(memory, 3 * UnitVariantSlotTable.EntrySize));
                Assert.AreEqual(70, Marshal.ReadInt32(memory, 3 * UnitVariantSlotTable.EntrySize), "range in the low dword");
                Assert.AreEqual(77, Marshal.ReadInt32(memory, 3 * UnitVariantSlotTable.EntrySize + 4), "GlobalId in the high dword");

                table.Begin();
                table.Set(5, 78, 45);
                table.End();
                Assert.AreEqual(1, table.ActiveCount);
                Assert.AreEqual(0L, Marshal.ReadInt64(memory, 3 * UnitVariantSlotTable.EntrySize));
                Assert.IsTrue(table.TryRead(5, 78, out range)); Assert.AreEqual(45, range);

                table.Clear();
                Assert.AreEqual(0, table.ActiveCount);
                Assert.IsFalse(table.TryRead(5, 78, out _));
            });
        }

        [TestMethod]
        public void TableRefusesSlotsTheStubsWouldNotRead()
        {
            WithTable(8, (table, memory) =>
            {
                table.Begin();
                Assert.IsFalse(table.Set(0, 1, 50));
                Assert.IsFalse(table.Set(8, 1, 50));
                Assert.IsFalse(table.Set(2, 0, 50));
                Assert.IsFalse(table.Set(2, 1, 0));
                table.End();
                Assert.AreEqual(0, table.ActiveCount);
                Assert.IsFalse(table.TryRead(0, 0, out _), "an empty entry never overrides a unit with GlobalId 0");
            });
        }

        [TestMethod]
        public void StubsAssembleOverTheAuditedSpans()
        {
            const ulong table = 0x2A0000000, stub = Module + NativeInlineStub.PreflightStubOffset;
            ulong manager = Module + UnitVariantRangeNative.ManagerRva;
            ulong globalIds = manager + UnitVariantRangeNative.ManagerGlobalIdOffset;
            byte[] search = NativeInlineStub.ExpectedStub(Module + UnitVariantRangeNative.SearchRva, UnitVariantRangeNative.SearchBytes,
                UnitVariantRangeNative.SearchLength, (a, o, b) => UnitVariantRangeNative.GenerateSearch(a, o, b, Module, table), stub, "span");
            byte[] entry = NativeInlineStub.ExpectedStub(Module + UnitVariantRangeNative.EntryRva, UnitVariantRangeNative.EntryBytes,
                UnitVariantRangeNative.EntryLength, (a, o, b) => UnitVariantRangeNative.GenerateEntry(a, o, b, Module, manager), stub, "span");
            byte[] reach = NativeInlineStub.ExpectedStub(Module + UnitVariantRangeNative.ReachRva, UnitVariantRangeNative.ReachBytes,
                UnitVariantRangeNative.ReachLength, (a, o, b) => UnitVariantRangeNative.GenerateReach(a, o, b, Module, table, globalIds), stub, "span");

            // The relocated LEA of the entry span still yields the image base for rdi.
            var lea = Find(entry, stub, Mnemonic.Lea);
            Assert.AreEqual(Register.RDI, lea.Op0Register);
            Assert.AreEqual(Module, lea.IPRelativeMemoryAddress);
            // Unit id goes to the r9 home slot, never to the Extender's [rsp+0x18].
            var store = Find(entry, stub, Mnemonic.Mov, i => i.Op0Kind == OpKind.Memory && i.MemoryBase == Register.RSP);
            Assert.AreEqual((ulong)UnitVariantRangeNative.StoredUnitSlot, store.MemoryDisplacement64);
            Assert.AreEqual(Register.EAX, store.Op1Register);
            // Search: eax is replaced before the original imul squares it.
            Assert.AreEqual(Mnemonic.Push, Find(search, stub, Mnemonic.Push).Mnemonic);
            Assert.IsTrue(IndexOf(search, stub, Mnemonic.Imul) > IndexOf(search, stub, Mnemonic.Pop));
            byte[] flight = NativeInlineStub.ExpectedStub(Module + UnitVariantRangeNative.FlightRva, UnitVariantRangeNative.FlightBytes,
                UnitVariantRangeNative.FlightLength, (a, o, b) => UnitVariantRangeNative.GenerateFlight(a, o, b, Module, table, globalIds,
                    new UnitVariantRangeNative.FlightHelpers(0x2B0000000, 0x2C0000000, 0x2D0000000)), stub, "span");
            // Flight: the original per-type store comes first, the launch store last.
            Assert.AreEqual(0, IndexOf(flight, stub, Mnemonic.Mov, i => i.Op1Kind == OpKind.Memory && i.MemoryDisplacement64 == 0x2DAEA0));
            Assert.IsTrue(IndexOf(flight, stub, Mnemonic.Mov, i => i.Op0Kind == OpKind.Memory && i.MemoryDisplacement64 == (ulong)UnitVariantRangeNative.LaunchOffset) > 0);
            // The variant branch tests the final distance and restores the original leaf's rdi.
            int restore = IndexOf(reach, stub, Mnemonic.Mov, i => i.Op0Register == Register.RDI);
            int compare = IndexOf(reach, stub, Mnemonic.Cmp, i => i.Op0Register == Register.EDX && i.Op1Register == Register.ECX);
            Assert.IsTrue(restore > IndexOf(reach, stub, Mnemonic.Sub, i => i.Op0Register == Register.EDX));
            Assert.IsTrue(compare > restore);
            Assert.IsTrue(IndexOf(reach, stub, Mnemonic.Setle, i => i.Op0Register == Register.AL) > compare);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NativeHelper(int a, int b, int c, int d);

        // Executes the two flight helpers the projectile stub calls and compares them with the managed reference,
        // which mirrors the Extender's NativeProjectileRangeSolverEx; the results feed the simulation, so they must be
        // bit-exact on every peer.
        [TestMethod]
        public void FlightHelpersMatchTheReferenceFormula()
        {
            using (var scale = ExecutableFunction.Create(UnitVariantRangeNative.GenerateScale))
            using (var solve = ExecutableFunction.Create(UnitVariantRangeNative.GenerateSolve))
            {
                var scaled = Marshal.GetDelegateForFunctionPointer<NativeHelper>(scale.EntryPoint);
                var solved = Marshal.GetDelegateForFunctionPointer<NativeHelper>(solve.EntryPoint);
                Assert.AreEqual(125, scaled(125, 54, 54, 0), "the carrier's own range keeps the table launch");
                Assert.AreEqual(UnitVariantRangeNative.ScaledLaunch(125, 10, 54), scaled(125, 10, 54, 0));
                Assert.AreEqual(125, scaled(125, 10, 54, 0), "never slower than the carrier (125 * sqrt(10/54) = 53.8 would fall short)");
                Assert.AreEqual(UnitVariantRangeNative.MaximumLaunch, scaled(0xFFFF, 200, 1, 0));
                foreach (int launch in new[] { 1, 10, 81, 125, 170, 400 })
                    foreach (int range in new[] { 1, 7, 22, 54, 85, 200 })
                        foreach (int native in new[] { 11, 22, 54, 85 })
                            Assert.AreEqual(UnitVariantRangeNative.ScaledLaunch(launch, range, native), scaled(launch, range, native, 0));
                // Flat 54-tile shot (world units are tile*8, the formula uses max(|dx|,|dy|)*8): 125 is not enough.
                Assert.AreEqual(132, solved(54 * 8, 0, 0, 125));
                Assert.AreEqual(125, solved(10 * 8, 3 * 8, 0, 125), "near targets keep the launch value");
                var random = new Random(7);
                for (int i = 0; i < 4000; i++)
                {
                    int dx = random.Next(-3200, 3201), dy = random.Next(-3200, 3201), h = random.Next(-400, 401), launch = random.Next(0, 400);
                    Assert.AreEqual(UnitVariantRangeNative.SolvedLaunch(dx, dy, h, launch), solved(dx, dy, h, launch), dx + "," + dy + "," + h + "," + launch);
                }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FlightHarness(IntPtr image, long projectileOffset, IntPtr projectiles, long projectileType);

        // Runs the generated projectile-init stub over fake tables: a ballistic projectile from a table unit gets the
        // scaled and solved launch, every other case keeps the native value; registers the init uses afterwards survive.
        [TestMethod]
        public unsafe void FlightStubRewritesOnlyBallisticVariantLaunches()
        {
            const int imageSize = 0x2DB100, unitId = 5, projectileId = 3, arrow = 1, catapult = 3;
            IntPtr image = Marshal.AllocHGlobal(imageSize), units = Marshal.AllocHGlobal((unitId + 2) * UnitVariantRangeNative.UnitStride);
            IntPtr projectiles = Marshal.AllocHGlobal(0xE8 * 8), slots = Marshal.AllocHGlobal(16 * UnitVariantSlotTable.EntrySize), counter = Marshal.AllocHGlobal(8);
            try
            {
                byte* b = (byte*)image;
                for (int i = 0; i < imageSize; i++) b[i] = 0;
                ((int*)(b + UnitVariantRangeNative.ProjectileClassRva))[arrow] = 0;
                ((int*)(b + UnitVariantRangeNative.ProjectileClassRva))[catapult] = 1;
                ((ushort*)(b + UnitVariantRangeNative.LaunchRva))[arrow * 2] = 125;
                ((ushort*)(b + UnitVariantRangeNative.LaunchRva))[catapult * 2] = 30;
                ((int*)(b + UnitVariantRangeNative.RangeTableRva))[arrow] = 54;
                ((int*)(b + UnitVariantRangeNative.RangeTableRva))[catapult] = 85;
                ((int*)(b + 0x2DAEA0))[arrow] = 0x3E19999A;
                Marshal.WriteInt32(units, unitId * UnitVariantRangeNative.UnitStride, 4242);
                Marshal.WriteInt32(units, (unitId + 1) * UnitVariantRangeNative.UnitStride, 4300);
                Marshal.WriteInt64(counter, 0);
                var table = new UnitVariantSlotTable(slots, 16);
                for (int i = 0; i < 16; i++) Marshal.WriteInt64(slots, i * 8, 0);
                table.Begin(); table.Set(unitId, 4242, 100); table.End();
                byte* p = (byte*)projectiles + projectileId * 0xE8;
                void Projectile(int source, ushort launch)
                {
                    for (int i = 0; i < 0xE8; i++) p[i] = 0;
                    *(short*)(p + UnitVariantRangeNative.SourceUnitOffset) = (short)source;
                    *(ushort*)(p + UnitVariantRangeNative.LaunchOffset) = launch;
                    *(short*)(p + UnitVariantRangeNative.SourceXOffset) = 100 * 8 + 4; *(short*)(p + UnitVariantRangeNative.SourceYOffset) = 100 * 8 + 4;
                    *(short*)(p + UnitVariantRangeNative.TargetXOffset) = 190 * 8 + 4; *(short*)(p + UnitVariantRangeNative.TargetYOffset) = 120 * 8 + 4;
                    *(int*)(p + UnitVariantRangeNative.HeightDeltaOffset) = -12;
                }
                var helpers = default(UnitVariantRangeNative.FlightHelpers);
                using (var scale = ExecutableFunction.Create(UnitVariantRangeNative.GenerateScale))
                using (var solve = ExecutableFunction.Create(UnitVariantRangeNative.GenerateSolve))
                {
                    helpers = new UnitVariantRangeNative.FlightHelpers((ulong)scale.EntryPoint.ToInt64(), (ulong)solve.EntryPoint.ToInt64(), (ulong)counter.ToInt64());
                    var original = NativeInlineStub.Decode(UnitVariantRangeNative.FlightBytes, UnitVariantRangeNative.FlightRva, "span");
                    using (var stub = ExecutableFunction.Create(a =>
                    {
                        // Returns a bit per register the rest of the init needs that did not survive (rcx, rdx, r9, r11, rbx).
                        var l1 = a.CreateLabel(); var l2 = a.CreateLabel(); var l3 = a.CreateLabel(); var l4 = a.CreateLabel(); var l5 = a.CreateLabel();
                        a.push(rbx); a.push(rcx); a.push(rdx); a.push(r8); a.push(r9);
                        a.mov(r11, rcx); a.mov(rcx, r9); a.mov(r9, r8);
                        a.mov(rbx, 0x1122334455667788UL);
                        UnitVariantRangeNative.GenerateFlight(a, original, UnitVariantRangeNative.FlightRva + UnitVariantRangeNative.FlightLength, 0,
                            (ulong)slots.ToInt64(), (ulong)units.ToInt64(), helpers);
                        a.xor(eax, eax);
                        a.cmp(rcx, __qword_ptr[rsp]); a.je(l1); a.or(eax, 1); a.Label(ref l1);
                        a.cmp(r9, __qword_ptr[rsp + 8]); a.je(l2); a.or(eax, 2); a.Label(ref l2);
                        a.cmp(rdx, __qword_ptr[rsp + 0x10]); a.je(l3); a.or(eax, 4); a.Label(ref l3);
                        a.cmp(r11, __qword_ptr[rsp + 0x18]); a.je(l4); a.or(eax, 8); a.Label(ref l4);
                        a.mov(r10, 0x1122334455667788UL); a.cmp(rbx, r10); a.je(l5); a.or(eax, 16); a.Label(ref l5);
                        a.add(rsp, 0x20); a.pop(rbx); a.ret();
                    }))
                    {
                        var run = Marshal.GetDelegateForFunctionPointer<FlightHarness>(stub.EntryPoint);
                        int expected = UnitVariantRangeNative.SolvedLaunch(90 * 8, 20 * 8, -12, UnitVariantRangeNative.ScaledLaunch(125, 100, 54));
                        Projectile(unitId, 125);
                        Assert.AreEqual(0, run(image, projectileId * 0xE8, projectiles, arrow), "registers the init still reads");
                        Assert.AreEqual(expected, *(ushort*)(p + UnitVariantRangeNative.LaunchOffset), "variant arrow");
                        Assert.AreEqual(0x3E19999A, *(int*)(p + 0xAC), "the original per-type value is still written");
                        Assert.AreEqual(1L, Marshal.ReadInt64(counter));
                        Projectile(unitId, 30);
                        run(image, projectileId * 0xE8, projectiles, catapult);
                        Assert.AreEqual(30, *(ushort*)(p + UnitVariantRangeNative.LaunchOffset), "fixed-angle classes keep their values");
                        Projectile(unitId + 1, 125);
                        run(image, projectileId * 0xE8, projectiles, arrow);
                        Assert.AreEqual(125, *(ushort*)(p + UnitVariantRangeNative.LaunchOffset), "a unit without table entry keeps the native launch");
                        Marshal.WriteInt32(units, unitId * UnitVariantRangeNative.UnitStride, 4243);
                        Projectile(unitId, 125);
                        run(image, projectileId * 0xE8, projectiles, arrow);
                        Assert.AreEqual(125, *(ushort*)(p + UnitVariantRangeNative.LaunchOffset), "a reused slot keeps the native launch");
                        Assert.AreEqual(1L, Marshal.ReadInt64(counter));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(image); Marshal.FreeHGlobal(units); Marshal.FreeHGlobal(projectiles);
                Marshal.FreeHGlobal(slots); Marshal.FreeHGlobal(counter);
            }
        }

        [TestMethod]
        public void ChangedSpansAreRefused()
        {
            byte[] changed = (byte[])UnitVariantRangeNative.SearchBytes.Clone();
            changed[0] = 0x90; changed[1] = 0x90; changed[2] = 0x90;
            Assert.ThrowsExactly<InvalidOperationException>(() => NativeInlineStub.ExpectedStub(Module + UnitVariantRangeNative.SearchRva, changed,
                UnitVariantRangeNative.SearchLength, (a, o, b) => UnitVariantRangeNative.GenerateSearch(a, o, b, Module, 0x1000), Module + 0x20000000, "span"));
            Assert.ThrowsExactly<InvalidOperationException>(() => NativeInlineStub.ExpectedStub(Module + 0x1000, UnitVariantRangeNative.EntryBytes,
                UnitVariantRangeNative.EntryLength, (a, o, b) => UnitVariantRangeNative.GenerateEntry(a, o, b, Module, 0x1000), Module + 0x20000000, "span"),
                "a span at another address is refused");
        }

        private static void WithTable(int slots, Action<UnitVariantSlotTable, IntPtr> body)
        {
            IntPtr memory = Marshal.AllocHGlobal(slots * UnitVariantSlotTable.EntrySize);
            try
            {
                for (int i = 0; i < slots; i++) Marshal.WriteInt64(memory, i * UnitVariantSlotTable.EntrySize, 0L);
                body(new UnitVariantSlotTable(memory, slots), memory);
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        private static Instruction[] Decode(byte[] code, ulong address)
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(code)); decoder.IP = address;
            var list = new System.Collections.Generic.List<Instruction>();
            while (decoder.IP < address + (ulong)code.Length) { decoder.Decode(out var instruction); list.Add(instruction); }
            return list.ToArray();
        }

        private static int IndexOf(byte[] code, ulong address, Mnemonic mnemonic, Func<Instruction, bool> filter = null)
        {
            var instructions = Decode(code, address);
            for (int i = 0; i < instructions.Length; i++)
                if (instructions[i].Mnemonic == mnemonic && (filter == null || filter(instructions[i]))) return i;
            return -1;
        }

        private static Instruction Find(byte[] code, ulong address, Mnemonic mnemonic, Func<Instruction, bool> filter = null)
        {
            int index = IndexOf(code, address, mnemonic, filter);
            Assert.IsTrue(index >= 0, mnemonic + " not found");
            return Decode(code, address)[index];
        }
    }
}
