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

        // Troop variant admission table (UnitVariantBuildingAdmission), after the state word: per player 1..8 one row of
        // 52 slots, each { int carrier, int building }: defence list entries 0..7, raid list entries 8..15, moat_digger_type 16,
        // the siege single fields 17..25 by siege subrole (0xB moat troop at 17 .. 0x13 reserve at 25; the fixed-type subroles
        // 0xC, 0xE, 0xF stay empty), siege_wall_troops entries 26..49, bodyguard_type 50 and economy_protection_type 51.
        // A slot admits the entry the game has just read when its carrier equals the requested type and its building is nonzero.
        internal const int VariantTableOffset = 64, VariantSlots = 52, VariantSlotBytes = 8, VariantRaidSlot = 8, VariantListLength = 8;
        internal const int VariantMoatDiggerSlot = 16, VariantSiegeSlot = 17, VariantWallSlot = 26, VariantWallLength = 24;
        internal const int VariantBodyguardSlot = 50, VariantEconomyProtectionSlot = 51;
        internal const int VariantRowBytes = VariantSlots * VariantSlotBytes, VariantTableBytes = 8 * VariantRowBytes;
        // Source of the recruit the stubs let through, per player 1..8 after the table: { kind, type, moat flag, siege subrole }.
        // Written just before the native recruit call and taken (kind set to 0) by the recruit hook of that very call.
        internal const int ContextOffset = VariantTableOffset + VariantTableBytes, ContextBytes = 16, StateBytes = ContextOffset + 8 * ContextBytes;
        internal const int ContextRecruitment = 1, ContextBodyguard = 2, ContextEconomyProtection = 3;
        // Siege subroles of 0x40740's siege pass ([rsp+0x30], from 0x2CE40): 0xB first single field, 0x14 the wall list.
        internal const int SiegeFirstSingle = 0xB, SiegeLastSingle = 0x13, SiegeWall = 0x14, SiegeSubroleStack = 0x30;
        // List cursors relative to the player's recruitment pass (PB+0x30F8): defence PB+0x3100, raid PB+0x3104, wall PB+0x3108.
        private const int DefenceCursorFromPass = 8, RaidCursorFromPass = 0xC, WallCursorFromPass = 0x10, SiegePass = 2;

        internal static void GenerateRecruitment(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state)
        {
            Label found = a.CreateLabel();
            Label endPass = a.CreateLabel();
            Label otherType = a.CreateLabel();
            Label variantDefence = a.CreateLabel();
            Label variantRaid = a.CreateLabel();
            Label variantMoat = a.CreateLabel();
            Label variantWall = a.CreateLabel();
            Label variantSlot = a.CreateLabel();
            Label variantNone = a.CreateLabel();
            Label variantDone = a.CreateLabel();
            Label recorded = a.CreateLabel();
            // EAX is the recruitment building of the type in EDI, RSI the player's byte
            // offset. Vanilla ends the whole pass when the building is missing. Flags are
            // dead on every exit. The span's own branches are relocated by hand.
            a.test(eax, eax);
            a.jne(found);
            // A lord-file entry naming a troop variant with its own recruitment building. R14D is the player, R12D the moat
            // flag (moat work reads moat_digger_type). The defence, raid and wall cursors were advanced before the entry was
            // read, so the entry is cursor - 1; the siege pass keeps its subrole at [rsp+0x30]. RCX is restored; EAX becomes
            // the variant building, or 0 for the Vanilla path below.
            a.push(rcx);
            a.mov(ecx, r14d);
            a.sub(ecx, 1);
            a.cmp(ecx, 7);
            a.ja(variantNone);
            a.imul(ecx, ecx, VariantRowBytes);
            a.mov(rax, state + VariantTableOffset);
            a.add(rax, rcx);
            a.test(r12d, r12d);
            a.jne(variantMoat);
            a.mov(rcx, image + PlayerRecruitPass);
            a.add(rcx, rsi);
            a.cmp(__dword_ptr[rcx], 0);
            a.je(variantDefence);
            a.cmp(__dword_ptr[rcx], RaidPass);
            a.je(variantRaid);
            a.cmp(__dword_ptr[rcx], SiegePass);
            a.jne(variantNone);
            a.mov(ecx, __dword_ptr[rsp + SiegeSubroleStack + 8]);
            a.cmp(ecx, SiegeWall);
            a.je(variantWall);
            a.sub(ecx, SiegeFirstSingle);
            a.cmp(ecx, SiegeLastSingle - SiegeFirstSingle);
            a.ja(variantNone);
            a.add(ecx, VariantSiegeSlot);
            a.jmp(variantSlot);
            a.Label(ref variantWall);
            a.mov(rcx, image + PlayerRecruitPass);
            a.add(rcx, rsi);
            a.mov(ecx, __dword_ptr[rcx + WallCursorFromPass]);
            a.sub(ecx, 1);
            a.cmp(ecx, VariantWallLength - 1);
            a.ja(variantNone);
            a.add(ecx, VariantWallSlot);
            a.jmp(variantSlot);
            a.Label(ref variantMoat);
            a.mov(ecx, VariantMoatDiggerSlot);
            a.jmp(variantSlot);
            a.Label(ref variantRaid);
            a.mov(ecx, __dword_ptr[rcx + RaidCursorFromPass]);
            a.sub(ecx, 1);
            a.cmp(ecx, VariantListLength - 1);
            a.ja(variantNone);
            a.add(ecx, VariantRaidSlot);
            a.jmp(variantSlot);
            a.Label(ref variantDefence);
            a.mov(ecx, __dword_ptr[rcx + DefenceCursorFromPass]);
            a.sub(ecx, 1);
            a.cmp(ecx, VariantListLength - 1);
            a.ja(variantNone);
            a.Label(ref variantSlot);
            a.cmp(edi, __dword_ptr[rax + rcx * 8]);
            a.jne(variantNone);
            a.mov(eax, __dword_ptr[rax + rcx * 8 + 4]);
            a.pop(rcx);
            a.test(eax, eax);
            a.jne(found);
            a.jmp(variantDone);
            a.Label(ref variantNone);
            a.pop(rcx);
            a.xor(eax, eax);
            a.Label(ref variantDone);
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
            // Every recruit of this pass continues from here into the native recruit call: record its source for the recruit
            // hook (EAX, the building, stays; RCX and RDX are restored).
            a.push(rcx);
            a.push(rdx);
            a.mov(ecx, r14d);
            a.sub(ecx, 1);
            a.cmp(ecx, 7);
            a.ja(recorded);
            a.imul(ecx, ecx, ContextBytes);
            a.mov(rdx, state + ContextOffset);
            a.add(rdx, rcx);
            a.mov(ecx, __dword_ptr[rsp + SiegeSubroleStack + 16]);
            a.mov(__dword_ptr[rdx + 12], ecx);
            a.mov(__dword_ptr[rdx + 8], r12d);
            a.mov(__dword_ptr[rdx + 4], edi);
            a.mov(__dword_ptr[rdx], ContextRecruitment);
            a.Label(ref recorded);
            a.pop(rdx);
            a.pop(rcx);
            a.cmp(edi, 0x1E);
            a.jne(otherType);
            a.mov(edx, edi);
            a.AddUnrestrictedJmp(back);
            a.Label(ref otherType);
            a.AddUnrestrictedJmp(image + RecruitOtherType);
        }

        // Bodyguard (0x40230) and economy protection (0x40430) recruit their single lord-file troop after reading the type's
        // recruitment building at 0x402E5..0x4030B / 0x404F4..0x4051A (identical bytes): EBX type (engineer, ladderman and
        // tunneler skipped before, type 37 asks 0xBD320 and joins at the continuation), R9 the player's byte offset, R13 the
        // image + 0x366C210 base, EBP the player. 0x4030B / 0x4051A then skip the recruit when EAX is 0. Fixes hooks start
        // 8 bytes later (0x40313, 0x40522); APIShared's quota spans 0x40280 and 0x4048F lie before.
        internal const int BodyguardBuildingRva = 0x402E5, EconomyProtectionBuildingRva = 0x404F4;
        internal static readonly byte[] GuardBuildingBytes = new byte[] { 0x83, 0xFB, 0x46, 0x7D, 0x0A, 0x43, 0x8B, 0x84, 0x29, 0x1C, 0xED, 0x12, 0,
            0xEB, 0x17, 0x83, 0xFB, 0x4E, 0x7D, 0x0A, 0x43, 0x8B, 0x84, 0x29, 0x0C, 0xEE, 0x12, 0, 0xEB, 0x08, 0x43, 0x8B, 0x84, 0x29, 0x5C, 0xEE, 0x12, 0 };
        private const int GuardBarracks = 0x12ED1C, GuardMercenaryPost = 0x12EE0C, GuardPalisade = 0x12EE5C;

        internal static void GenerateBodyguardBuilding(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state) =>
            GenerateGuardBuilding(a, back, state, ContextBodyguard, VariantBodyguardSlot);

        internal static void GenerateEconomyProtectionBuilding(Assembler a, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state) =>
            GenerateGuardBuilding(a, back, state, ContextEconomyProtection, VariantEconomyProtectionSlot);

        private static void GenerateGuardBuilding(Assembler a, ulong back, ulong state, int kind, int slot)
        {
            Label mercenary = a.CreateLabel();
            Label palisade = a.CreateLabel();
            Label read = a.CreateLabel();
            Label record = a.CreateLabel();
            Label none = a.CreateLabel();
            Label done = a.CreateLabel();
            // The original read, relocated by hand (its branches stay inside the span): below 70 barracks, 70..77 mercenary
            // post, 78 and up Bedouin palisade.
            a.cmp(ebx, 0x46);
            a.jge(mercenary);
            a.mov(eax, __dword_ptr[r9 + r13 + GuardBarracks]);
            a.jmp(read);
            a.Label(ref mercenary);
            a.cmp(ebx, 0x4E);
            a.jge(palisade);
            a.mov(eax, __dword_ptr[r9 + r13 + GuardMercenaryPost]);
            a.jmp(read);
            a.Label(ref palisade);
            a.mov(eax, __dword_ptr[r9 + r13 + GuardPalisade]);
            a.Label(ref read);
            // Without the native building, the player's slot of this field admits the type with the variant building.
            // A recruit that goes ahead records its source. Flags are dead (the continuation tests EAX); RCX and RDX are restored.
            a.push(rcx);
            a.push(rdx);
            a.mov(ecx, ebp);
            a.sub(ecx, 1);
            a.cmp(ecx, 7);
            a.ja(done);
            a.test(eax, eax);
            a.jne(record);
            a.mov(edx, ecx);
            a.imul(edx, edx, VariantRowBytes);
            a.mov(rax, state + VariantTableOffset + (ulong)(slot * VariantSlotBytes));
            a.add(rax, rdx);
            a.cmp(ebx, __dword_ptr[rax]);
            a.jne(none);
            a.mov(eax, __dword_ptr[rax + 4]);
            a.test(eax, eax);
            a.jne(record);
            a.jmp(done);
            a.Label(ref none);
            a.xor(eax, eax);
            a.jmp(done);
            a.Label(ref record);
            a.imul(ecx, ecx, ContextBytes);
            a.mov(rdx, state + ContextOffset);
            a.add(rdx, rcx);
            a.mov(__dword_ptr[rdx + 12], 0);
            a.mov(__dword_ptr[rdx + 8], 0);
            a.mov(__dword_ptr[rdx + 4], ebx);
            a.mov(__dword_ptr[rdx], kind);
            a.Label(ref done);
            a.pop(rdx);
            a.pop(rcx);
            a.AddUnrestrictedJmp(back);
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
