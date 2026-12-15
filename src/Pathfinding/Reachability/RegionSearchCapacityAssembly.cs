using System;
using Iced.Intel;
using RedBird.X64.Extensions;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Pathfinding
{
    // E2610/E2F60 have a 200-int FIFO before their admitted-record array.
    // Each admitted connection is visited once and can append two regions per phase.
    // Keep the native admission, its order, counters and existing caller synchronization.
    // Large queries use 400 ints on this invocation's stack, resetting between phases.
    // No managed call, shared scratch, allocator, table snapshot or new lock is involved.
    internal static class RegionSearchCapacityAssembly
    {
        internal const int MainRva = 0xE2741, GroundRva = 0xE3066, Length = 14;
        internal const int MainExit = 0xE2B74, GroundExit = 0xE3276;
        internal static readonly byte[] MainBytes = Internal.NativeInlineStub.Hex("4533F64863F34589B424C0000000");
        internal static readonly byte[] GroundBytes = Internal.NativeInlineStub.Hex("4863F385DB0F8E030200004533D2");
        private const int QueueBytes = 400 * sizeof(int);

        internal static void Emit(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong module, bool main)
        {
            var native = a.CreateLabel();
            a.cmp(ebx, main ? 50 : 100);
            a.jle(native);

            // Nonvolatiles already saved by Vanilla may be used until its common exit.
            // Ground's R13/R14 were restored before this site, so retain them explicitly.
            a.mov(esi, ebx);
            if (main)
                a.lea(rbx, __[rbp + 0x230]);
            else
            {
                a.lea(rbx, __[rsp + 0x320]);
                a.push(r13);
                a.push(r14);
                a.mov(r12, r15);
                a.mov(r13d, edi);
            }
            a.sub(rsp, QueueBytes);
            a.xor(r14d, r14d);
            if (main) a.mov(__dword_ptr[r12 + 0xC0], r14d);

            var phase = a.CreateLabel();
            var clear = a.CreateLabel();
            var pivot = a.CreateLabel();
            var scan = a.CreateLabel();
            var next = a.CreateLabel();
            var matchB = a.CreateLabel();
            var matchC = a.CreateLabel();
            var connected = a.CreateLabel();
            var one = a.CreateLabel();
            var exhausted = a.CreateLabel();
            var found = a.CreateLabel();
            var finish = a.CreateLabel();
            var miss = a.CreateLabel();

            a.Label(ref phase);
            a.xor(eax, eax);       // FIFO tail
            a.xor(r15d, r15d);     // FIFO head
            a.xor(r10d, r10d);
            a.Label(ref clear);
            a.mov(__dword_ptr[rbx + r10 * 8 + 4], 0);
            a.inc(r10d);
            a.cmp(r10d, esi);
            a.jl(clear);
            a.mov(edi, r13d);      // reverse search starts at destination

            a.Label(ref pivot);
            a.xor(r10d, r10d);
            a.Label(ref scan);
            a.cmp(__dword_ptr[rbx + r10 * 8 + 4], 1);
            a.je(next);
            a.movsxd(r11, __dword_ptr[rbx + r10 * 8]);
            a.imul(r11, r11, 0x204);
            a.add(r11, r12);
            if (main)
            {
                var include = a.CreateLabel();
                a.test(r14d, r14d);
                a.jne(include);
                a.cmp(__dword_ptr[r11 + 0x2028], 1);
                a.je(next);
                a.Label(ref include);
            }
            a.mov(ecx, __dword_ptr[r11 + 0x2058]);
            a.mov(edx, __dword_ptr[r11 + 0x205C]);
            a.mov(r9d, __dword_ptr[r11 + 0x220C]);
            a.cmp(ecx, edi);
            a.jne(matchB);
            a.mov(ecx, edx);
            a.mov(edx, r9d);
            a.test(r9d, r9d);
            a.setg(r9b);
            a.movzx(r9d, r9b);
            a.jmp(connected);

            a.Label(ref matchB);
            a.cmp(edx, edi);
            a.jne(matchC);
            a.mov(edx, r9d);
            a.test(r9d, r9d);
            a.setg(r9b);
            a.movzx(r9d, r9b);
            a.jmp(connected);

            a.Label(ref matchC);
            a.cmp(r9d, edi);
            a.jne(next);
            a.mov(r9d, 1);

            a.Label(ref connected);
            // Vanilla tests both other endpoints even when C<=0 is not enqueued.
            a.cmp(ecx, r8d);
            a.je(found);
            a.cmp(edx, r8d);
            a.je(found);
            a.mov(__dword_ptr[rbx + r10 * 8 + 4], 1);
            a.mov(__dword_ptr[rsp + rax * 4], ecx);
            a.inc(eax);
            a.test(r9d, r9d);
            a.je(one);
            a.mov(__dword_ptr[rsp + rax * 4], edx);
            a.inc(eax);
            a.Label(ref one);
            a.nop();

            a.Label(ref next);
            a.inc(r10d);
            a.cmp(r10d, esi);
            a.jl(scan);
            a.cmp(r15d, eax);
            a.jge(exhausted);
            a.mov(edi, __dword_ptr[rsp + r15 * 4]);
            a.inc(r15d);
            a.jmp(pivot);

            a.Label(ref exhausted);
            if (main)
            {
                a.test(r14d, r14d);
                a.jne(miss);
                a.mov(r14d, 1);
                a.mov(__dword_ptr[r12 + 0xC0], r14d);
                a.jmp(phase);
            }
            if (main) a.Label(ref miss);
            a.xor(eax, eax);
            if (main)
            {
                a.mov(r11, module + 0x60AD6F8);
                a.mov(__dword_ptr[r11], eax);
            }
            a.jmp(finish);

            a.Label(ref found);
            if (main)
            {
                var regular = a.CreateLabel();
                a.test(r14d, r14d);
                a.je(regular);
                a.mov(r11, module + 0x60AD6F8);
                a.mov(__dword_ptr[r11], 1);
                a.Label(ref regular);
            }
            a.mov(eax, edi);

            a.Label(ref finish);
            a.add(rsp, QueueBytes);
            if (!main)
            {
                a.pop(r14);
                a.pop(r13);
            }
            a.AddUnrestrictedJmp(module + (uint)(main ? MainExit : GroundExit));

            a.Label(ref native);
            foreach (var instruction in original) a.AddInstruction(instruction);
            a.AddUnrestrictedJmp(back);
        }
    }
}
