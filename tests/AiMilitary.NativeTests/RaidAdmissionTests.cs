using System;
using System.Linq;
using System.Runtime.InteropServices;
using APIShared.Units.AiMilitary.Native;
using APIShared.Units.AiMilitary.Quota;
using Iced.Intel;
using RedBird.X64.Extensions;
using RedBird.X64.Hooks;
using static Iced.Intel.AssemblerRegisters;

internal static unsafe partial class Program
{
    private const int RaidFixtureUnit = 0x9200000;
    private const int RaidFixtureTribeId = 4400;
    private const int RaidFixtureTribe = 0x7CC6720 + RaidFixtureTribeId * 0x688;
    private const int RaidFixtureSlotId = 0x379F670 + 184 * 2;
    private const int RaidFixtureSlotGlobalId = 0x379F8C8 + 184 * 4;
    private const int RaidFixturePlayerStride = 0x583C;
    private const int RaidFixtureGlobalId = 71628;
    private const ulong RaidFixtureFlags = 0x246;
    private const ulong RaidArithmeticFlags = 0x8D5;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResolveRaidGroup(IntPtr aiManager, int playerId, int unitId);

    private static void RaidAdmissionTests(byte[] file)
    {
        RaidClassificationTests(file);
        RaidVanillaResolverTests(file);
        RaidRouteFailureTests(file);
        RaidRecruitmentTests(file);
    }

    private static void RaidRecruitmentTests(byte[] file)
    {
        int rva = AiRaidAdmissionNative.RecruitRva;
        byte[] original = AiRaidAdmissionNative.RecruitBytes;
        Check(ReadRva(file, rva, original.Length).SequenceEqual(original), "canonical raid recruitment span");
        Marshal.Copy(original, 0, image + rva, original.Length);
        const int otherTypeRva = 0x40C4B, nextUnitRva = 0x40CE4, endPassRva = 0x40D69;
        ulong afterSpan = M + (uint)(rva + original.Length);
        ulong joined = Code(CapturingRaidEndpoint(1));
        ulong otherType = Code(CapturingRaidEndpoint(2));
        ulong nextUnit = Code(CapturingRaidEndpoint(3));
        ulong endPass = Code(CapturingRaidEndpoint(4));
        WriteCode(afterSpan, a => a.AddUnrestrictedJmp(joined));
        WriteCode(M + otherTypeRva, a => a.AddUnrestrictedJmp(otherType));
        WriteCode(M + nextUnitRva, a => a.AddUnrestrictedJmp(nextUnit));
        WriteCode(M + endPassRva, a => a.AddUnrestrictedJmp(endPass));

        using var hook = new X64InlineHook(M + (uint)rva, original.Length);
        Check(hook.DisplacedByteCount == original.Length, "raid recruitment actual RedBird span");
        hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateRecruitment(assembler, displaced, back, M, S));
        hook.Enable();
        Check(hook.IsInstalled, "raid recruitment actual RedBird installation");

        foreach (var scenario in new[]
        {
            (Name: "raid tunneler without guild", Active: 1, Pass: 1, Type: 5, Building: 0, Moat: 0, Branch: 3),
            (Name: "moat assignment in raid mode", Active: 1, Pass: 1, Type: 5, Building: 0, Moat: 1, Branch: 4),
            (Name: "disabled", Active: 0, Pass: 1, Type: 5, Building: 0, Moat: 0, Branch: 4),
            (Name: "garrison pass", Active: 1, Pass: 0, Type: 5, Building: 0, Moat: 0, Branch: 4),
            (Name: "siege pass", Active: 1, Pass: 2, Type: 5, Building: 0, Moat: 0, Branch: 4),
            (Name: "other type without building", Active: 1, Pass: 1, Type: 26, Building: 0, Moat: 0, Branch: 4),
            (Name: "tunneler with guild", Active: 1, Pass: 1, Type: 5, Building: 7, Moat: 0, Branch: 2),
            (Name: "engineer with building", Active: 1, Pass: 1, Type: 30, Building: 7, Moat: 0, Branch: 1),
        })
        {
            const int player = 8;
            Marshal.WriteInt32(state, scenario.Active);
            Marshal.WriteInt32(image, 0x379DEC8 + player * RaidFixturePlayerStride, scenario.Pass);
            ulong[] registers = RaidRegisters();
            registers[0] = (uint)scenario.Building;
            registers[4] = (uint)(player * RaidFixturePlayerStride);
            registers[5] = (uint)scenario.Type;
            registers[12] = (uint)scenario.Moat;
            Check(ExecuteRaidFixture(RaidWrapper(M + (uint)rva, registers)) == scenario.Branch,
                "raid recruitment continuation " + scenario.Name);
            if (scenario.Branch == 1) registers[3] = (uint)scenario.Type;
            CheckRaidRegisters(registers, scenario.Name);
        }
    }

    private static void RaidClassificationTests(byte[] file)
    {
        int rva = AiRaidAdmissionNative.ClassifyRva;
        byte[] original = AiRaidAdmissionNative.ClassifyBytes;
        Check(ReadRva(file, rva, original.Length).SequenceEqual(original), "canonical raid classification span");
        Marshal.Copy(original, 0, image + rva, original.Length);
        ulong destination = M + (uint)(rva + original.Length);
        const int vanillaMissRva = 0x2B8C0;
        ulong joined = Code(CapturingRaidEndpoint(1));
        ulong missed = Code(CapturingRaidEndpoint(0));
        WriteCode(destination, a => a.AddUnrestrictedJmp(joined));
        WriteCode(M + vanillaMissRva, a => a.AddUnrestrictedJmp(missed));

        using var hook = new X64InlineHook(M + (uint)rva, original.Length);
        Check(hook.DisplacedByteCount == original.Length, "raid classification actual RedBird span");
        hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateClassification(assembler, displaced, back, M, S));
        hook.Enable();
        Check(hook.IsInstalled, "raid classification actual RedBird installation");

        foreach (var scenario in new[]
        {
            (Name: "disabled current tunneler", Active: 0, Index: 28, Current: 5, Pending: 0, Branch: 0, Slot: 99),
            (Name: "disabled recruiting tunneler", Active: 0, Index: 28, Current: 1, Pending: 5, Branch: 0, Slot: 99),
            (Name: "current tunneler", Active: 1, Index: 28, Current: 5, Pending: 0, Branch: 1, Slot: 184),
            (Name: "recruiting tunneler", Active: 1, Index: 28, Current: 1, Pending: 5, Branch: 1, Slot: 184),
            (Name: "unrecognized unit", Active: 1, Index: 28, Current: 30, Pending: 29, Branch: 0, Slot: 99),
            (Name: "first Vanilla slot 185 entry", Active: 1, Index: 23, Current: 39, Pending: 5, Branch: 1, Slot: 185),
            (Name: "last Vanilla slot 185 entry", Active: 1, Index: 27, Current: 77, Pending: 0, Branch: 1, Slot: 185),
        })
        {
            Marshal.WriteInt32(state, scenario.Active);
            Marshal.WriteInt16(image + RaidFixtureUnit, (short)scenario.Pending);
            ulong pendingType = M + RaidFixtureUnit;
            ulong[] registers = RaidRegisters();
            registers[0] = (uint)scenario.Index;
            registers[1] = 99;
            registers[9] = (uint)scenario.Current;
            registers[10] = pendingType;
            registers[11] = 8;
            registers[14] = M;
            int branch = ExecuteRaidFixture(RaidWrapper(M + (uint)rva, registers));
            Check(branch == scenario.Branch, "raid classification continuation " + scenario.Name);
            registers[1] = (uint)scenario.Slot;
            CheckRaidRegisters(registers, scenario.Name);
            ulong flags = ReadRaidFlags();
            ulong expectedFlags = AiQuotaNativeContract.CompareFlags(0, (uint)scenario.Index, 28);
            Check((flags & RaidArithmeticFlags) == (expectedFlags & RaidArithmeticFlags), "raid classification original CMP flags " + scenario.Name);
        }
    }

    private static void RaidVanillaResolverTests(byte[] file)
    {
        const int resolver = 0x2B780, resolverEnd = 0x2B8CE, typeTable = 0x2CEF80;
        byte[] resolverBytes = ReadRva(file, resolver, resolverEnd - resolver);
        byte[] types = ReadRva(file, typeTable, 28 * sizeof(int));
        Check(Enumerable.Range(0, 28).All(index => BitConverter.ToInt32(types, index * 4) != 5),
            "canonical Vanilla raid table excludes type 5");
        Marshal.Copy(resolverBytes, 0, image + resolver, resolverBytes.Length);
        Marshal.Copy(types, 0, image + typeTable, types.Length);

        // Replace only the allocator call boundary. The complete original lookup,
        // allocation decision, slot publication, and return execute in the fixture.
        WriteCode(M + 0x119D60, a =>
        {
            a.mov(rax, S);
            a.inc(__dword_ptr[rax + 4]);
            a.mov(__dword_ptr[rax + 12], edx);
            a.mov(__qword_ptr[rax + 16], rcx);
            a.mov(eax, __dword_ptr[rax + 8]);
            a.ret();
        });
        using var hook = new X64InlineHook(M + AiRaidAdmissionNative.ClassifyRva, AiRaidAdmissionNative.ClassifyBytes.Length);
        hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateClassification(assembler, displaced, back, M, S));
        hook.Enable();
        var resolve = Marshal.GetDelegateForFunctionPointer<ResolveRaidGroup>(image + resolver);

        const int player = 8, unit = 9500;
        int slotId = RaidFixtureSlotId + player * RaidFixturePlayerStride;
        int slotGlobal = RaidFixtureSlotGlobalId + player * RaidFixturePlayerStride;
        Marshal.WriteInt16(image, 0x67E8AE6 + unit * 0x490, 1);
        Marshal.WriteInt16(image, 0x67E8D22 + unit * 0x490, 5);
        Marshal.WriteInt32(image, RaidFixtureTribe + 0x34, RaidFixtureGlobalId);
        Marshal.WriteInt16(image, slotId, 0);
        Marshal.WriteInt32(image, slotGlobal, 0);
        Marshal.WriteInt32(state, 0, 0);
        Marshal.WriteInt32(state, 4, 0);
        Marshal.WriteInt32(state, 8, RaidFixtureTribeId);
        Check(resolve(IntPtr.Zero, player, unit) == 0 && Marshal.ReadInt32(state, 4) == 0,
            "disabled native raid resolver leaves the tunneler unclassified");

        Marshal.WriteInt32(state, 0, 1);
        Check(resolve(IntPtr.Zero, player, unit) == RaidFixtureTribeId && Marshal.ReadInt32(state, 4) == 1,
            "native resolver allocates one group for a pending tunneler");
        Check(Marshal.ReadInt32(state, 12) == player && (ulong)Marshal.ReadInt64(state, 16) == M + 0x7CC6720,
            "native allocator receives the correct owner and manager");
        Check(Marshal.ReadInt16(image, slotId) == RaidFixtureTribeId && Marshal.ReadInt32(image, slotGlobal) == RaidFixtureGlobalId,
            "native resolver publishes both raid slot and global identity");
        Marshal.WriteInt16(image, 0x67E8AE6 + unit * 0x490, 5);
        Marshal.WriteInt16(image, 0x67E8D22 + unit * 0x490, 0);
        Check(resolve(IntPtr.Zero, player, unit) == RaidFixtureTribeId && Marshal.ReadInt32(state, 4) == 1,
            "native resolver reuses the current raid group for a live tunneler");

        Marshal.WriteInt32(image, slotGlobal, RaidFixtureGlobalId - 1);
        Marshal.WriteInt32(image, 0x7CC6720 + 0x34, 0);
        Marshal.WriteInt32(state, 8, 0);
        Check(resolve(IntPtr.Zero, player, unit) == 0 && Marshal.ReadInt32(state, 4) == 2 &&
            Marshal.ReadInt16(image, slotId) == 0 && Marshal.ReadInt32(image, slotGlobal) == 0,
            "stale group triggers native allocation and failed allocation leaves no registered group");
    }

    private static void RaidRouteFailureTests(byte[] file)
    {
        int rva = AiRaidAdmissionNative.RecoverRva;
        byte[] original = AiRaidAdmissionNative.RecoverBytes;
        Check(ReadRva(file, rva, original.Length).SequenceEqual(original), "canonical raid route failure writes");
        Marshal.Copy(original, 0, image + rva, original.Length);
        ulong completed = Code(CapturingRaidEndpoint(1));
        WriteCode(M + (uint)(rva + original.Length), a => a.AddUnrestrictedJmp(completed));

        using var hook = new X64InlineHook(M + (uint)rva, original.Length);
        Check(hook.DisplacedByteCount == original.Length, "raid recovery actual RedBird span");
        hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateRecovery(assembler, displaced, back, M, S));
        hook.Enable();
        Check(hook.IsInstalled, "raid recovery actual RedBird installation");

        IntPtr unit = image + RaidFixtureUnit;
        IntPtr tribe = image + RaidFixtureTribe;
        foreach (var scenario in new[]
        {
            (Name: "disabled", Active: 0, Type: 5, Role: 2, Player: 1, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: false),
            (Name: "player 1 current raid", Active: 1, Type: 5, Role: 2, Player: 1, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: true),
            (Name: "player 8 current raid", Active: 1, Type: 5, Role: 2, Player: 8, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: true),
            (Name: "normal infantry", Active: 1, Type: 27, Role: 2, Player: 1, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: false),
            (Name: "siege tunneler", Active: 1, Type: 5, Role: 15, Player: 1, Slot: 14, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: false),
            (Name: "other storage slot", Active: 1, Type: 5, Role: 2, Player: 1, Slot: 183, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: false),
            (Name: "stale unit group identity", Active: 1, Type: 5, Role: 2, Player: 1, Slot: 184, UnitGlobal: RaidFixtureGlobalId - 1, TribeGlobal: RaidFixtureGlobalId, Skip: false),
            (Name: "recycled native group", Active: 1, Type: 5, Role: 2, Player: 1, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId + 1, Skip: false),
            (Name: "invalid owner", Active: 1, Type: 5, Role: 2, Player: 9, Slot: 184, UnitGlobal: RaidFixtureGlobalId, TribeGlobal: RaidFixtureGlobalId, Skip: false),
        })
        {
            Marshal.WriteInt32(state, scenario.Active);
            int playerOffset = scenario.Player * RaidFixturePlayerStride;
            Marshal.WriteInt16(image, RaidFixtureSlotId + playerOffset, 0);
            Marshal.WriteInt32(image, RaidFixtureSlotGlobalId + playerOffset, 0);
            Marshal.WriteInt16(image, RaidFixtureSlotId + playerOffset + (scenario.Slot - 184) * 2, RaidFixtureTribeId);
            Marshal.WriteInt32(image, RaidFixtureSlotGlobalId + playerOffset + (scenario.Slot - 184) * 4, RaidFixtureGlobalId);
            Marshal.WriteInt32(image, 0x7CC6720, RaidFixtureTribeId + 1);
            Marshal.WriteInt32(tribe, 0x2C, scenario.Player);
            Marshal.WriteInt32(tribe, 0x34, scenario.TribeGlobal);
            Marshal.WriteInt16(tribe, 0x40, 2);
            Marshal.WriteInt16(tribe, 0x5C, 1);
            Marshal.WriteInt16(unit, 0x6E4, 2);
            Marshal.WriteInt16(unit, 0x6E6, (short)scenario.Type);
            Marshal.WriteInt16(unit, 0x6EE, (short)scenario.Player);
            Marshal.WriteInt32(unit, 0x6F0, 4321);
            Marshal.WriteInt16(unit, 0x8F8, 0);
            Marshal.WriteInt16(unit, 0x918, 0x65);
            Marshal.WriteInt16(unit, 0x930, RaidFixtureTribeId);
            Marshal.WriteInt32(unit, 0x93C, scenario.UnitGlobal);
            Marshal.WriteByte(unit, 0x986, 3);
            Marshal.WriteInt16(unit, 0xA82, (short)scenario.Role);

            ulong[] registers = RaidRegisters();
            registers[1] = M + RaidFixtureUnit;
            Check(ExecuteRaidFixture(RaidWrapper(M + (uint)rva, registers)) == 1, "raid recovery continuation " + scenario.Name);
            Check(Marshal.ReadInt16(unit, 0x918) == (scenario.Skip ? 0x65 : 0x6E), "raid recovery state " + scenario.Name);
            Check(Marshal.ReadByte(unit, 0x986) == (scenario.Skip ? 3 : 0), "raid recovery state byte " + scenario.Name);
            if (!scenario.Skip) registers[0] = 0x6E;
            CheckRaidRegisters(registers, scenario.Name);
            Check((ReadRaidFlags() & RaidArithmeticFlags) == (RaidFixtureFlags & RaidArithmeticFlags), "raid recovery flags " + scenario.Name);
        }
    }

    private static ulong[] RaidRegisters() => Enumerable.Range(0, Regs.Length).Select(index => 0x94812000UL + (uint)index).ToArray();

    private static Action<Assembler> CapturingRaidEndpoint(int branch) => assembler =>
    {
        assembler.pushfq();
        assembler.push(rax);
        assembler.mov(rax, C);
        for (int index = 1; index < Regs.Length; index++)
            if (index != 7) assembler.mov(__qword_ptr[rax + index * 8], Regs[index]);
        assembler.mov(rdx, __qword_ptr[rsp]);
        assembler.mov(__qword_ptr[rax], rdx);
        assembler.lea(rdx, __qword_ptr[rsp + 16]);
        assembler.mov(__qword_ptr[rax + 56], rdx);
        assembler.mov(rdx, __qword_ptr[rsp + 8]);
        assembler.mov(__qword_ptr[rax + 128], rdx);
        assembler.add(rsp, 16);
        assembler.pop(r15); assembler.pop(r14); assembler.pop(r13); assembler.pop(r12);
        assembler.pop(rdi); assembler.pop(rsi); assembler.pop(rbp); assembler.pop(rbx);
        assembler.mov(eax, branch);
        assembler.ret();
    };

    private static ulong RaidWrapper(ulong entry, ulong[] registers) => Code(assembler =>
    {
        assembler.push(rbx); assembler.push(rbp); assembler.push(rsi); assembler.push(rdi);
        assembler.push(r12); assembler.push(r13); assembler.push(r14); assembler.push(r15);
        assembler.mov(rax, C);
        assembler.mov(__qword_ptr[rax + 248], rsp);
        assembler.mov(rax, RaidFixtureFlags);
        assembler.push(rax);
        assembler.popfq();
        for (int index = 0; index < Regs.Length; index++)
            if (index != 7) assembler.mov(Regs[index], registers[index]);
        assembler.AddUnrestrictedJmp(entry);
    });

    private static int ExecuteRaidFixture(ulong wrapper) =>
        Marshal.GetDelegateForFunctionPointer<Run>((IntPtr)unchecked((long)wrapper))();

    private static ulong ReadRaidFlags() => unchecked((ulong)Marshal.ReadInt64(capture, 128));

    private static void CheckRaidRegisters(ulong[] expected, string scenario)
    {
        Check(Marshal.ReadInt64(capture, 56) == Marshal.ReadInt64(capture, 248), "raid exact RSP " + scenario);
        for (int index = 0; index < Regs.Length; index++)
            if (index != 7) Check(unchecked((ulong)Marshal.ReadInt64(capture, index * 8)) == expected[index],
                "raid register " + Regs[index] + " " + scenario);
    }
}
