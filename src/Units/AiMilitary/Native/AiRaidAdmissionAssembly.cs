using System;
using Iced.Intel;
using RedBird.X64.Extensions;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units.AiMilitary.Native
{
    internal static partial class AiRaidAdmissionNative
    {
        internal const int ClassifyRva = 0x2B813, RecoverRva = 0x199D2A;
        internal static readonly byte[] ClassifyBytes = new byte[] { 0x83, 0xF8, 0x1C, 0x0F, 0x8D, 0xA4, 0, 0, 0, 0xBB, 0xB9, 0, 0, 0 };
        internal static readonly byte[] RecoverBytes = new byte[] { 0xB8, 0x6E, 0, 0, 0, 0xC6, 0x83, 0x86, 0x09, 0, 0, 0, 0x66, 0x89, 0x83, 0x18, 0x09, 0, 0 };
        internal const int RecruitRva = 0x40BF3;
        internal static readonly byte[] RecruitBytes = new byte[] { 0x85, 0xC0, 0x0F, 0x84, 0x6E, 0x01, 0, 0, 0x83, 0xFF, 0x1E, 0x75, 0x4B, 0x8B, 0xD7 };
        private const int ClassifyMiss = 0x2B8C0, VanillaTableLength = 28;
        private const int RecruitOtherType = 0x40C4B, RecruitNextUnit = 0x40CE4, RecruitEndPass = 0x40D69;
        private const int PlayerRecruitPass = 0x379DEC8, RaidPass = 1;
        private const int MeleeRaidSlot = (int)AITribeStorageRole16.HarassmentCombat4;
        private const int VanillaLastSlot = (int)AITribeStorageRole16.HarassmentCombat5;
        private const int Tunneler = (int)eChimps.CHIMP_TYPE_TUNNELER;
        private const int RaidRole = 2;
        private const int PlayerStride = 0x583C, TribeStride = 0x688, TribeCapacity = 4500;
        private const int PlayerRaidIds = 0x379F670, PlayerRaidGlobals = 0x379F8C8, TribeManager = 0x7CC6720;

        internal static void GenerateClassification(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state)
        {
            Label vanillaLast = a.CreateLabel();
            Label miss = a.CreateLabel();
            Label restoreMiss = a.CreateLabel();
            Label admit = a.CreateLabel();
            a.cmp(eax, VanillaTableLength);
            a.jl(vanillaLast);
            a.jg(miss);
            // R9D is the current type, R10 points to the signed pending type, and
            // R11 is the owner; the native slot allocator still consumes R11.
            a.pushfq();
            a.push(rax);
            a.mov(rax, state);
            a.cmp(__dword_ptr[rax], 0);
            a.je(restoreMiss);
            a.cmp(r9d, Tunneler);
            a.je(admit);
            a.cmp(__word_ptr[r10], Tunneler);
            a.je(admit);
            a.Label(ref restoreMiss);
            a.pop(rax);
            a.popfq();
            a.Label(ref miss);
            a.AddUnrestrictedJmp(image + ClassifyMiss);
            a.Label(ref admit);
            a.pop(rax);
            a.popfq();
            a.mov(ebx, MeleeRaidSlot);
            a.AddUnrestrictedJmp(back);
            a.Label(ref vanillaLast);
            a.mov(ebx, VanillaLastSlot);
            a.AddUnrestrictedJmp(back);
        }

        internal static void GenerateRecruitment(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state)
        {
            Label found = a.CreateLabel();
            Label endPass = a.CreateLabel();
            Label otherType = a.CreateLabel();
            // EAX is the recruitment building of the type in EDI, RSI the player's byte
            // offset. Vanilla ends the whole pass when the building is missing. Flags are
            // dead on every exit. The span's own branches are relocated by hand.
            a.test(eax, eax);
            a.jne(found);
            a.cmp(edi, Tunneler);
            a.jne(endPass);
            // Moat work can use a tunneler even while the player's ordinary pass is Raid.
            a.test(r12d, r12d);
            a.jne(endPass);
            a.mov(rax, state);
            a.cmp(__dword_ptr[rax], 0);
            a.mov(eax, 0);
            a.je(endPass);
            a.mov(rax, image + PlayerRecruitPass);
            a.cmp(__dword_ptr[rax + rsi], RaidPass);
            a.mov(eax, 0);
            a.jne(endPass);
            // The loop's own next-entry step; it reloads RDX and clears EBX.
            a.AddUnrestrictedJmp(image + RecruitNextUnit);
            a.Label(ref endPass);
            a.AddUnrestrictedJmp(image + RecruitEndPass);
            a.Label(ref found);
            a.cmp(edi, 0x1E);
            a.jne(otherType);
            a.mov(edx, edi);
            a.AddUnrestrictedJmp(back);
            a.Label(ref otherType);
            a.AddUnrestrictedJmp(image + RecruitOtherType);
        }

        internal static void GenerateRecovery(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state)
        {
            Label vanilla = a.CreateLabel();
            // At this point native has already proved a failed route and a structural
            // exit. On a tunneler 0x6E runs the tunnel state machine, not routine movement.
            a.pushfq();
            a.push(rax);
            a.push(r10);
            a.push(r11);
            a.mov(rax, state);
            a.cmp(__dword_ptr[rax], 0);
            a.je(vanilla);
            a.cmp(__word_ptr[rbx + 0x6E6], Tunneler);
            a.jne(vanilla);
            a.cmp(__word_ptr[rbx + 0xA82], RaidRole);
            a.jne(vanilla);
            a.movsx(r11d, __word_ptr[rbx + 0x6EE]);
            a.cmp(r11d, 1);
            a.jl(vanilla);
            a.cmp(r11d, 8);
            a.jg(vanilla);
            a.imul(r11, r11, PlayerStride);
            a.mov(r10, image + PlayerRaidIds + MeleeRaidSlot * 2);
            a.movzx(eax, __word_ptr[rbx + 0x930]);
            a.test(eax, eax);
            a.je(vanilla);
            a.cmp(eax, TribeCapacity);
            a.jge(vanilla);
            a.cmp(ax, __word_ptr[r10 + r11]);
            a.jne(vanilla);
            a.mov(r10, image + PlayerRaidGlobals + MeleeRaidSlot * 4);
            a.mov(r10d, __dword_ptr[r10 + r11]);
            a.test(r10d, r10d);
            a.je(vanilla);
            a.cmp(r10d, __dword_ptr[rbx + 0x93C]);
            a.jne(vanilla);
            a.imul(rax, rax, TribeStride);
            a.mov(r11, image + TribeManager);
            a.cmp(r10d, __dword_ptr[r11 + rax + 0x34]);
            a.jne(vanilla);
            RestoreRecoveryRegisters(a);
            a.AddUnrestrictedJmp(back);
            a.Label(ref vanilla);
            RestoreRecoveryRegisters(a);
            a.AddInstructions(original);
            a.AddUnrestrictedJmp(back);
        }

        private static void RestoreRecoveryRegisters(Assembler a)
        {
            a.pop(r11);
            a.pop(r10);
            a.pop(rax);
            a.popfq();
        }
    }
}
