using System;
using System.Collections.Generic;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;
using D = APIShared.Economy.FoodRationsNativeDefinition;

namespace APIShared.Economy
{
    // Generators of the three ration stubs. They depend on Iced and the definition only, so the native
    // test program executes exactly this code against a rebuilt player state.
    // The data block is described by FoodRationsLayout.
    internal static class FoodRationsNativeAssembly
    {
        internal const int MaximumFoods = FoodRationsLayout.MaximumFoods;
        internal const int NativeFoods = FoodRationsLayout.NativeFoods;
        internal const int RotationSlots = FoodRationsLayout.RotationSlots;
        internal const int FoodStride = FoodRationsLayout.FoodStride;
        internal const int Edible = FoodRationsLayout.Edible, Debt = FoodRationsLayout.Debt, Eaten = FoodRationsLayout.Eaten;
        internal const int VarietyEaten = FoodRationsLayout.VarietyEaten, StoredTypes = FoodRationsLayout.StoredTypes,
            LastBonus = FoodRationsLayout.LastBonus, NativeEaten = FoodRationsLayout.NativeEaten, Position = FoodRationsLayout.Position;
        internal const int DataSize = FoodRationsLayout.DataSize;
        // 0xCED1F multiplies 0x209C by at most 15000 in 32 bits; the total with registered foods stays below 2^31 / 15000.
        internal const int MaximumCountedStock = 100000;

        internal sealed class Targets
        {
            public ulong GameState;        // G
            public ulong BuildingManager;  // M, first argument of 0xC60F0 and 0xB7D80
            public ulong BuildingLoop;     // 0xC60F0
            public ulong NextManager;      // RCX of the unchanged call after the totals span
            public ulong Subtract;         // 0xB7D80 (an Extender detour stays effective: called through the live entry)
            public ulong Continuation;     // 0xCEECC
            public ulong Data;

            internal void Validate()
            {
                if (GameState == 0 || BuildingManager == 0 || BuildingLoop == 0 || NextManager == 0 || Subtract == 0 ||
                    Continuation == 0 || Data == 0)
                    throw new InvalidOperationException("Ration stub targets are incomplete.");
            }
        }

        // Every stub embeds absolute addresses only, so its bytes do not depend on where the hook
        // backend places it.

        internal static void EmitTypes(Assembler a, Targets t)
        {
            t.Validate();
            // Types: complete replacement of 0xCB9D0 (RCX = G). As the original: active players only,
            // 0x20A0 = native stocks above zero + registered foods with edible units. The original
            // changes RAX and RDX only; R8 and R9 are saved here.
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
        }

        internal static void EmitEat(Assembler a, Targets t)
        {
            t.Validate();
            // Eat: entered by a jump at 0xCEE38 inside 0xCEBF0. RBX = P(p) + 0x1D4, EDI = player, RSP
            // 16-aligned, [RSP+0x20] = fifth argument slot. Free: RAX, RCX, RDX, R8-R11. Demand, ration
            // level and the AI factor are already applied; this block only chooses and removes one unit.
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
                // The rotation runs over twelve positions: 0-3 are the native foods, 4-11 the registered
                // slots. The native cursor field keeps its original range 0-3; while the last unit came
                // from a registered slot it holds 3 (apples) and Position[p] holds slot + 1, so a game
                // without the service continues at bread.
                Label next = a.CreateLabel(), cursorValid = a.CreateLabel(), nativeTurn = a.CreateLabel(), inRange = a.CreateLabel(),
                      registered = a.CreateLabel(), native = a.CreateLabel(), fail = a.CreateLabel(), done = a.CreateLabel();
                a.Label(ref next);
                a.mov(eax, __dword_ptr[rbx + (D.CursorField - D.RbxBias)]);
                a.cmp(eax, NativeFoods - 1);
                a.jbe(cursorValid);        // unsigned: a negative or too large cursor restarts at bread
                a.mov(eax, RotationSlots - 1);
                a.Label(ref cursorValid);
                a.mov(r11d, __dword_ptr[r10 + rdx * 4 + Position]);
                a.dec(r11d);
                a.cmp(r11d, MaximumFoods - 1);
                a.ja(nativeTurn);          // unsigned: 0 and anything out of range mean "native cursor"
                a.lea(eax, __[r11 + NativeFoods]);
                a.Label(ref nativeTurn);
                a.inc(eax);
                a.cmp(eax, RotationSlots - 1);
                a.jbe(inRange);
                a.xor(eax, eax);
                a.Label(ref inRange);
                a.cmp(eax, NativeFoods);
                a.jae(registered);
                a.mov(__dword_ptr[rbx + (D.CursorField - D.RbxBias)], eax);
                a.mov(__dword_ptr[r10 + rdx * 4 + Position], 0);
                a.cmp(__dword_ptr[rbx + rax * 4 + (D.StockBread - D.RbxBias)], 0);
                a.jg(native);
                a.Label(ref fail);
                a.dec(ecx);
                a.jnz(next);
                a.jmp(done);               // nothing edible: remove nothing

                a.Label(ref registered);
                a.mov(__dword_ptr[rbx + (D.CursorField - D.RbxBias)], NativeFoods - 1);
                a.lea(r11d, __[rax - (NativeFoods - 1)]);
                a.mov(__dword_ptr[r10 + rdx * 4 + Position], r11d);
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

        }

        // Totals: entered by a jump at 0xCE1AD inside 0xCDE60, where the original code is about to
        // CALL (RSP 16-aligned, the caller's shadow space is free). Runs the native building loop first,
        // then adds each active player's edible registered units to 0x209C before the AI, the month
        // estimate and the HUD read it, loads the displaced second LEA's manager and returns to the
        // unchanged CALL at <back>. RAX is dead there: the callee overwrites it.
        internal static void EmitTotals(Assembler a, ulong back, Targets t)
        {
            t.Validate();
            if (back == 0) throw new InvalidOperationException("Ration totals stub needs its return address.");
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
            a.mov(rcx, t.NextManager);
            a.mov(rax, back);
            a.jmp(rax);
        }

        /// <summary>Assembles one stub at <paramref name="address"/>; used by the native tests.</summary>
        internal static byte[] Assemble(Action<Assembler> emit, ulong address)
        {
            var a = new Assembler(64);
            emit(a);
            var writer = new ListWriter();
            a.Assemble(writer, address);
            return writer.Bytes.ToArray();
        }

        private sealed class ListWriter : CodeWriter
        {
            public readonly List<byte> Bytes = new List<byte>();
            public override void WriteByte(byte value) => Bytes.Add(value);
        }
    }
}
