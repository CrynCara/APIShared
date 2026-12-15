using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using APIShared.Units;
using Iced.Intel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass, DoNotParallelize]
    public sealed unsafe class UnitOrderTests
    {
        private const ulong Base = 0x180000000UL;
        private const int ChoreHandlerTableRva = 0x2C7A30;

        private static byte[] file;
        private static byte[] image;

        private static void Load()
        {
            if (image != null) return;
            file = File.ReadAllBytes(Path.Combine(InstalledTestEnvironment.GameDirectory(),
                "Stronghold Crusader Definitive Edition_Data", "Plugins", "x86_64", "CrusaderDE.dll"));
            int pe = BitConverter.ToInt32(file, 0x3C), optional = pe + 24;
            image = new byte[BitConverter.ToInt32(file, optional + 56)];
            int sections = optional + BitConverter.ToUInt16(file, pe + 20);
            for (int i = 0; i < BitConverter.ToUInt16(file, pe + 6); i++)
            {
                int at = sections + i * 40, va = BitConverter.ToInt32(file, at + 12),
                    raw = BitConverter.ToInt32(file, at + 16), pointer = BitConverter.ToInt32(file, at + 20);
                Buffer.BlockCopy(file, pointer, image, va, Math.Min(raw, image.Length - va));
            }
        }

        private static List<Instruction> Decode(int rva, int length)
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(image, rva, length));
            decoder.IP = Base + (uint)rva;
            var list = new List<Instruction>();
            while (decoder.IP < Base + (uint)(rva + length)) list.Add(decoder.Decode());
            return list;
        }

        private static int Handler(int chore) =>
            (int)(BitConverter.ToUInt64(image, ChoreHandlerTableRva + chore * 8) - Base);

        // Function extent from the image's .pdata; leaf functions without unwind data use the given bound.
        private static int Extent(int rva, int fallback)
        {
            int pe = BitConverter.ToInt32(file, 0x3C), optional = pe + 24;
            int pdata = BitConverter.ToInt32(file, optional + 112 + 3 * 8), length = BitConverter.ToInt32(file, optional + 116 + 3 * 8);
            for (int index = 0; index + 12 <= length; index += 12)
                if (BitConverter.ToInt32(image, pdata + index) == rva)
                    return BitConverter.ToInt32(image, pdata + index + 4) - rva;
            return fallback;
        }

        private static bool CallsOrJumps(int rva, int fallback, int target)
        {
            foreach (var instruction in Decode(rva, Extent(rva, fallback)))
                if ((instruction.Mnemonic == Mnemonic.Call || instruction.Mnemonic == Mnemonic.Jmp) &&
                    instruction.Op0Kind == OpKind.NearBranch64 && instruction.NearBranchTarget == Base + (uint)target)
                    return true;
            return false;
        }

        [TestMethod]
        public void ExecutorBodiesMatchTheInstalledImage()
        {
            Load();
            Assert.IsNull(UnitOrderNative.Validate(image), "audited executor bodies");
        }

        [TestMethod]
        public void ChoreHandlersCallTheBoundExecutors()
        {
            Load();
            // The Chore source player and unpacked fields reach exactly these executors in Vanilla.
            Assert.IsTrue(CallsOrJumps(Handler(15), 0x80, UnitOrderNative.ClearGroupRva), "Chore 15 -> clear group");
            Assert.IsTrue(CallsOrJumps(Handler(16), 0x100, UnitOrderNative.FormGroupRva), "Chore 16 -> form group");
            Assert.IsTrue(CallsOrJumps(Handler(17), 0x180, UnitOrderNative.MoveRva), "Chore 17 -> group move");
            Assert.IsTrue(CallsOrJumps(Handler(36), 0x180, UnitOrderNative.TargetedRva), "Chore 36 -> targeted order");
            // The Chore 16 queue side reserves its tribe through the same reservation function.
            Assert.IsTrue(CallsOrJumps(0x1914B0, 0x100, UnitOrderNative.ReserveGroupRva), "selection -> reserve tribe");
        }

        [TestMethod]
        public void TargetedExecutorIsTheTribeOrderThunk()
        {
            Load();
            var code = Decode(UnitOrderNative.TargetedRva, UnitOrderNative.TargetedLength);
            Assert.AreEqual(2, code.Count);
            Assert.AreEqual(Mnemonic.Lea, code[0].Mnemonic);
            Assert.AreEqual(Register.RCX, code[0].Op0Register);
            Assert.AreEqual(Base + UnitOrderNative.TribeManagerRva, code[0].IPRelativeMemoryAddress);
            Assert.AreEqual(Mnemonic.Jmp, code[1].Mnemonic);
            Assert.AreEqual(Base + UnitOrderNative.TargetedOrderRva, code[1].NearBranchTarget);
        }

        [TestMethod]
        public void ClickPathSendsLaddermenWithCommand24AndTheCursorTileId()
        {
            Load();
            // Input handler, cursor action 5: cmp eax,5 / lea r8d,[rax+13h] (24) / r9d = cursor raw tile ID
            // (mouse state +0x78 = rowStart[y] + x, written by 0x459D0) / call the Chore 36 queue function.
            var code = Decode(0x8FB9A, 0x1E);
            Assert.AreEqual(Mnemonic.Cmp, code[0].Mnemonic);
            Assert.AreEqual(5u, code[0].Immediate32);
            Assert.AreEqual(Base + 0x3A11E38UL, code[2].IPRelativeMemoryAddress, "cursor raw tile ID");
            Assert.AreEqual(Mnemonic.Jne, code[1].Mnemonic);
            Assert.AreEqual(Mnemonic.Lea, code[3].Mnemonic);
            Assert.AreEqual(Register.R8D, code[3].Op0Register);
            Assert.AreEqual((int)SHCDESE.Interop.Enums.TribeAICommand.AttachLadderToWall, 5 + (int)code[3].MemoryDisplacement64);
            Assert.AreEqual(Base + 0x199B70UL, code[6].NearBranchTarget, "Chore 36 queue function");
            // The queue function only stores the fields and queues Chore 36 (0x24).
            Assert.IsTrue(CallsOrJumps(0x199B70, 0x30, 0x23990));
        }

        [TestMethod]
        public void SelectUnitsMirrorsTheChore16Admission()
        {
            int size = 16 * 0x490 + 0x1000;
            IntPtr memory = Marshal.AllocHGlobal(size);
            try
            {
                byte* units = (byte*)memory;
                for (int i = 0; i < size; i++) units[i] = 0;
                *(int*)units = 10;
                Unit(units, 1, 2, 0, 3); Unit(units, 2, 2, 0, 4); Unit(units, 3, 1, 0, 3);
                Unit(units, 4, 2, 1, 3); Unit(units, 5, 2, 0, 3); Unit(units, 6, 2, 0, 3);
                var accepted = UnitOrders.SelectUnits(units, 3, new[] { 1, 2, 3, 4, 5, 5, 0, -1, 10, 11, 6 }, id => id != 6);
                CollectionAssert.AreEqual(new[] { 1, 5 }, accepted, "owner, state 2, free, alive, unique, in range");

                UnitOrders.WriteSelection(units, accepted);
                ushort* bits = (ushort*)(units + UnitOrderNative.SelectionBitfieldOffset);
                Assert.AreEqual((ushort)((1 << 1) | (1 << 5)), bits[0]);
                *(short*)(units + 1 * UnitOrderNative.UnitStride + UnitOrderNative.UnitTribeOffset) = 77;
                Assert.AreEqual(1, UnitOrders.CountMembers(units, accepted, 77));
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        [TestMethod]
        public void GroupReceiptDistinguishesVetoNativeAndModResults()
        {
            var order = new UnitOrders.Dispatch(7, true, default) { PublisherClaimed = true, PublisherResult = 0 };
            Assert.AreEqual(UnitOrderDisposition.Rejected, UnitOrders.ResolveDisposition(order, 0, out var raw));
            Assert.IsNull(raw);
            order.ObserveNative(0, default);
            order.PublisherResult = 1;
            Assert.AreEqual(UnitOrderDisposition.Handled, UnitOrders.ResolveDisposition(order, 1, out raw));
            Assert.AreEqual(0L, raw);
            order.ObserveNative(1, default);
            Assert.AreEqual(UnitOrderDisposition.NativeAccepted, UnitOrders.ResolveDisposition(order, 1, out raw));
            Assert.AreEqual(1L, raw);
            var unobserved = new UnitOrders.Dispatch(7, true, default) { EntryClaimed = true };
            Assert.AreEqual(UnitOrderDisposition.Unconfirmed, UnitOrders.ResolveDisposition(unobserved, 0, out raw));
            Assert.IsNull(raw);
        }

        private static void Unit(byte* units, int id, short state, short busy, short owner)
        {
            byte* unit = units + id * UnitOrderNative.UnitStride;
            *(short*)(unit + UnitOrderNative.UnitStateOffset) = state;
            *(short*)(unit + UnitOrderNative.UnitBusyOffset) = busy;
            *(short*)(unit + UnitOrderNative.UnitOwnerOffset) = owner;
        }
    }
}
