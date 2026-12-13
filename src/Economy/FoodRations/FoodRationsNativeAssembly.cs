using System;
using System.Collections.Generic;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using D = APIShared.Economy.FoodRationsNativeDefinition;

namespace APIShared.Economy
{
    // Machine code of the three ration stubs. Depends on Iced and the definition only, so the native
    // test program executes exactly these bytes against a rebuilt player state.
    //
    // Data block (own read/write memory, never freed; Int32 fields). Per-food tables hold sixteen
    // Int32 per food slot, indexed by player ID; per-player tables are indexed by player ID:
    //   Edible[slot][p]  units player p may eat in this step (stock minus debt; 0 = not a food now)
    //   Debt[slot][p]    units eaten but not yet withdrawn from the food's storage
    //   Eaten[slot][p]   units eaten since the mission started or loaded
    //   VarietyEaten[p]  food types at the last eat event, registered foods included (natively capped at 4)
    //   StoredTypes[p]   copy of 0x20A0 written by the tick callback
    //   LastBonus[p]     popularity last added for more than four types
    //   NativeEaten[p]   native units removed by the eat stub since the mission started or loaded
    // Only the simulation thread writes; other threads read single aligned Int32 values.
    internal static class FoodRationsNativeAssembly
    {
        internal const int MaximumFoods = 8;
        internal const int NativeFoods = 4;
        internal const int RotationSlots = NativeFoods + MaximumFoods;
        internal const int FoodStride = 0x40;
        internal const int Edible = 0x000, Debt = 0x200, Eaten = 0x400;
        internal const int VarietyEaten = 0x600, StoredTypes = 0x640, LastBonus = 0x680, NativeEaten = 0x6C0;
        internal const int DataSize = 0x700;
        // 0xCED1F multiplies 0x209C by at most 15000 in 32 bits; the total with registered foods stays below 2^31 / 15000.
        internal const int MaximumCountedStock = 100000;

        internal sealed class Targets
        {
            public ulong GameState;        // G
            public ulong BuildingManager;  // M, first argument of 0xC60F0 and 0xB7D80
            public ulong BuildingLoop;     // 0xC60F0
            public ulong Subtract;         // 0xB7D80 (an Extender detour stays effective: called through the live entry)
            public ulong Continuation;     // 0xCEECC
            public ulong Data;
        }

        internal sealed class Code
        {
            public byte[] Bytes;
            public ulong TypesEntry, EatEntry, TotalsEntry;
            public int CodeLength;                           // machine code; unwind data follows
            public int UnwindTableOffset, UnwindEntryCount;  // RUNTIME_FUNCTION[] relative to the code base
        }

        internal static Code Build(ulong codeBase, Targets t)
        {
            if (t == null || codeBase == 0 || t.GameState == 0 || t.BuildingManager == 0 || t.BuildingLoop == 0 ||
                t.Subtract == 0 || t.Continuation == 0 || t.Data == 0)
                throw new InvalidOperationException("Ration stub targets are incomplete.");
            var a = new Assembler(64);
            Label types = a.CreateLabel(), eat = a.CreateLabel(), totals = a.CreateLabel();

            // Types: complete replacement of 0xCB9D0 (RCX = G). As the original: active players only,
            // 0x20A0 = native stocks above zero + registered foods with edible units. The original
            // changes RAX and RDX only; R8 and R9 are saved here.
            a.Label(ref types);
            a.push(r8);
            a.push(r9);
            a.lea(r8, __[rcx + (D.RecordsFromG + D.Stride)]);
            a.mov(r9, t.Data);
            a.mov(edx, 1);
            {
                Label loop = a.CreateLabel(), next = a.CreateLabel();
                a.Label(ref loop);
                a.cmp(__dword_ptr[r8 + D.ActiveA], 0);
                a.jle(next);
                a.cmp(__dword_ptr[r8 + D.ActiveB], 0);
                a.jle(next);
                a.xor(eax, eax);
                for (int i = 0; i < NativeFoods; i++)
                {
                    Label skip = a.CreateLabel();
                    a.cmp(__dword_ptr[r8 + (D.StockBread + 4 * i)], 0);
                    a.jle(skip);
                    a.inc(eax);
                    a.Label(ref skip);
                }
                for (int slot = 0; slot < MaximumFoods; slot++)
                {
                    Label skip = a.CreateLabel();
                    a.cmp(__dword_ptr[r9 + rdx * 4 + (Edible + slot * FoodStride)], 0);
                    a.jle(skip);
                    a.inc(eax);
                    a.Label(ref skip);
                }
                a.mov(__dword_ptr[r8 + D.TypesField], eax);
                a.Label(ref next);
                a.add(r8, D.Stride);
                a.inc(edx);
                a.cmp(edx, 9);
                a.jl(loop);
            }
            a.pop(r9);
            a.pop(r8);
            a.ret();

            // Eat: entered by a jump at 0xCEE38 inside 0xCEBF0. RBX = P(p) + 0x1D4, EDI = player, RSP
            // 16-aligned, [RSP+0x20] = fifth argument slot. Free: RAX, RCX, RDX, R8-R11. Demand, ration
            // level and the AI factor are already applied; this block only chooses and removes one unit.
            a.Label(ref eat);
            a.mov(eax, __dword_ptr[rbx + (D.TypesField - D.RbxBias)]);
            a.mov(r10, t.Data);
            a.mov(edx, edi);
            a.mov(__dword_ptr[r10 + rdx * 4 + VarietyEaten], eax);
            {
                Label capped = a.CreateLabel();
                a.cmp(eax, NativeFoods);
                a.jle(capped);
                a.mov(eax, NativeFoods);   // the native field and its readers know at most four types
                a.Label(ref capped);
            }
            a.mov(__dword_ptr[rbx + (D.VarietyField - D.RbxBias)], eax);
            a.mov(__dword_ptr[rbx + (D.AccumulatorField - D.RbxBias)], 0);
            a.mov(ecx, RotationSlots);     // one pass over every slot at most: never an endless loop
            {
                Label next = a.CreateLabel(), inRange = a.CreateLabel(), registered = a.CreateLabel(),
                      native = a.CreateLabel(), fail = a.CreateLabel(), done = a.CreateLabel();
                a.Label(ref next);
                a.mov(eax, __dword_ptr[rbx + (D.CursorField - D.RbxBias)]);
                a.inc(eax);
                a.cmp(eax, RotationSlots - 1);
                a.jbe(inRange);            // unsigned: a negative or too large cursor restarts at bread
                a.xor(eax, eax);
                a.Label(ref inRange);
                a.mov(__dword_ptr[rbx + (D.CursorField - D.RbxBias)], eax);
                a.cmp(eax, NativeFoods);
                a.jae(registered);
                a.cmp(__dword_ptr[rbx + rax * 4 + (D.StockBread - D.RbxBias)], 0);
                a.jg(native);
                a.Label(ref fail);
                a.dec(ecx);
                a.jnz(next);
                a.jmp(done);               // nothing edible: remove nothing

                a.Label(ref registered);
                a.lea(r11d, __[rax - NativeFoods]);
                a.shl(r11d, 6);            // slot * FoodStride
                a.add(r11, r10);
                a.lea(r11, __[r11 + rdx * 4]);
                a.cmp(__dword_ptr[r11 + Edible], 0);
                a.jle(fail);
                a.dec(__dword_ptr[r11 + Edible]);
                a.inc(__dword_ptr[r11 + Debt]);
                a.inc(__dword_ptr[r11 + Eaten]);
                a.jmp(done);

                a.Label(ref native);       // as the original: 0xB7D80(M, player, 10 + cursor, 1, 0)
                a.inc(__dword_ptr[r10 + rdx * 4 + NativeEaten]);
                a.lea(r8d, __[rax + D.FirstNativeFood]);
                a.mov(r9d, 1);
                a.mov(__dword_ptr[rsp + 0x20], 0);
                a.mov(edx, edi);
                a.mov(rcx, t.BuildingManager);
                a.mov(rax, t.Subtract);
                a.call(rax);

                a.Label(ref done);
                a.mov(rax, t.Continuation);
                a.jmp(rax);
            }

            // Totals: replaces LEA RCX,[M]; CALL 0xC60F0 at 0xCE1AD and is entered by CALL RAX. Runs the
            // native building loop first, then adds each active player's edible registered units to 0x209C
            // before the AI, the month estimate and the HUD read it.
            a.Label(ref totals);
            a.sub(rsp, 0x28);
            a.mov(rcx, t.BuildingManager);
            a.mov(rax, t.BuildingLoop);
            a.call(rax);
            a.mov(rcx, t.GameState + D.RecordsFromG + D.Stride);
            a.mov(r9, t.Data);
            a.mov(edx, 1);
            {
                Label loop = a.CreateLabel(), next = a.CreateLabel(), add = a.CreateLabel();
                a.Label(ref loop);
                a.cmp(__dword_ptr[rcx + D.ActiveA], 0);
                a.jle(next);
                a.cmp(__dword_ptr[rcx + D.ActiveB], 0);
                a.jle(next);
                a.xor(eax, eax);
                for (int slot = 0; slot < MaximumFoods; slot++)
                {
                    Label skip = a.CreateLabel(), bounded = a.CreateLabel();
                    a.mov(r8d, __dword_ptr[r9 + rdx * 4 + (Edible + slot * FoodStride)]);
                    a.test(r8d, r8d);
                    a.jle(skip);
                    a.cmp(r8d, MaximumCountedStock);
                    a.jle(bounded);
                    a.mov(r8d, MaximumCountedStock);
                    a.Label(ref bounded);
                    a.add(eax, r8d);
                    a.Label(ref skip);
                }
                a.test(eax, eax);
                a.jle(next);
                a.mov(r8d, MaximumCountedStock);
                a.sub(r8d, __dword_ptr[rcx + D.StockTotal]);
                a.jle(next);
                a.cmp(eax, r8d);
                a.jle(add);
                a.mov(eax, r8d);
                a.Label(ref add);
                a.add(__dword_ptr[rcx + D.StockTotal], eax);
                a.Label(ref next);
                a.add(rcx, D.Stride);
                a.inc(edx);
                a.cmp(edx, 9);
                a.jl(loop);
            }
            a.add(rsp, 0x28);
            a.ret();

            var writer = new ListWriter();
            AssemblerResult result = a.Assemble(writer, codeBase, BlockEncoderOptions.ReturnNewInstructionOffsets);
            var code = new Code
            {
                TypesEntry = result.GetLabelRIP(types),
                EatEntry = result.GetLabelRIP(eat),
                TotalsEntry = result.GetLabelRIP(totals),
                CodeLength = writer.Bytes.Count
            };
            AppendUnwind(writer.Bytes, codeBase, code);
            code.Bytes = writer.Bytes.ToArray();
            return code;
        }

        // x64 UNWIND_INFO and a RUNTIME_FUNCTION table behind the code, for RtlAddFunctionTable with the
        // code base as BaseAddress, so SEH unwinding and crash dumps pass through the stubs:
        //   types   PUSH R8; PUSH R9   prolog 4: PUSH_NONVOL R9 @4, R8 @2
        //   eat     runs in the frame of 0xCEBF0; that function's unwind data flattened (prolog 0):
        //           chained 0xCEC23: SAVE_NONVOL R14@0x30, RDI@0x38, RSI@0x60, RBP@0x50;
        //           parent 0xCEBF0: ALLOC_SMALL 0x40, PUSH_NONVOL RBX
        //   totals  SUB RSP,0x28       prolog 4: ALLOC_SMALL 0x28
        internal static readonly byte[] TypesUnwind = { 0x01, 0x04, 0x02, 0x00, 0x04, 0x90, 0x02, 0x80 };
        internal static readonly byte[] EatUnwind =
        {
            0x01, 0x00, 0x0A, 0x00,
            0x00, 0xE4, 0x06, 0x00,
            0x00, 0x74, 0x07, 0x00,
            0x00, 0x64, 0x0C, 0x00,
            0x00, 0x54, 0x0A, 0x00,
            0x00, 0x72,
            0x00, 0x30
        };
        internal static readonly byte[] TotalsUnwind = { 0x01, 0x04, 0x01, 0x00, 0x04, 0x42, 0x00, 0x00 };

        private static void AppendUnwind(List<byte> bytes, ulong codeBase, Code code)
        {
            int types = (int)(code.TypesEntry - codeBase), eat = (int)(code.EatEntry - codeBase), totals = (int)(code.TotalsEntry - codeBase);
            if (!(types < eat && eat < totals && totals < code.CodeLength))
                throw new InvalidOperationException("Unexpected ration stub order.");
            while (bytes.Count % 4 != 0) bytes.Add(0xCC);
            int typesInfo = Put(bytes, TypesUnwind), eatInfo = Put(bytes, EatUnwind), totalsInfo = Put(bytes, TotalsUnwind);
            code.UnwindTableOffset = bytes.Count;
            code.UnwindEntryCount = 3;
            // (Begin, End, UnwindData) per entry, ascending by Begin.
            foreach (int value in new[] { types, eat, typesInfo, eat, totals, eatInfo, totals, code.CodeLength, totalsInfo })
                for (int i = 0; i < 4; i++) bytes.Add((byte)(value >> (8 * i)));
        }

        private static int Put(List<byte> bytes, byte[] info)
        {
            int at = bytes.Count;
            bytes.AddRange(info);
            while (bytes.Count % 4 != 0) bytes.Add(0);
            return at;
        }

        /// <summary>The bytes for 0xCEE38: an absolute jump into the eat stub, the rest INT3 (never executed).</summary>
        internal static byte[] EatSitePatch(ulong eatEntry, int length)
        {
            var patch = new byte[length];
            for (int i = 0; i < patch.Length; i++) patch[i] = 0xCC;
            Buffer.BlockCopy(AbsoluteBranch(eatEntry, true), 0, patch, 0, 12);
            return patch;
        }

        /// <summary>Twelve bytes: MOV RAX, imm64; JMP RAX or CALL RAX.</summary>
        internal static byte[] AbsoluteBranch(ulong target, bool jump)
        {
            var bytes = new byte[12];
            bytes[0] = 0x48; bytes[1] = 0xB8;
            for (int i = 0; i < 8; i++) bytes[2 + i] = (byte)(target >> (8 * i));
            bytes[10] = 0xFF; bytes[11] = jump ? (byte)0xE0 : (byte)0xD0;
            return bytes;
        }

        private sealed class ListWriter : CodeWriter
        {
            public readonly List<byte> Bytes = new List<byte>();
            public override void WriteByte(byte value) => Bytes.Add(value);
        }
    }
}
