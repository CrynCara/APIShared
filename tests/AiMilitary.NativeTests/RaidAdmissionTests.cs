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
        RaidGuardAdmissionTests(file);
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
        RaidVariantAdmissionTests(rva);
    }

    // Troop variant building admission: the entry just read (defence/raid/wall cursor - 1, moat_digger_type with R12D set,
    // or the siege subrole's single field at [rsp+0x30]) continues with the variant building when its table slot names the
    // same carrier; everything else keeps the Vanilla and tunneler paths. Every recruit that goes ahead records its source.
    private static void RaidVariantAdmissionTests(int rva)
    {
        const int frame = 0x40, siege = 2;
        const int moatDigger = AiRaidAdmissionNative.VariantMoatDiggerSlot, siegeSingle = AiRaidAdmissionNative.VariantSiegeSlot;
        const int wall = AiRaidAdmissionNative.VariantWallSlot;
        ulong afterSpan = M + (uint)(rva + AiRaidAdmissionNative.RecruitBytes.Length);
        WriteCode(afterSpan, a => a.AddUnrestrictedJmp(Code(CapturingRaidEndpoint(1, frame))));
        WriteCode(M + 0x40C4B, a => a.AddUnrestrictedJmp(Code(CapturingRaidEndpoint(2, frame))));
        WriteCode(M + 0x40CE4, a => a.AddUnrestrictedJmp(Code(CapturingRaidEndpoint(3, frame))));
        WriteCode(M + 0x40D69, a => a.AddUnrestrictedJmp(Code(CapturingRaidEndpoint(4, frame))));
        foreach (var s in new[]
        {
            (Name: "variant defence entry", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 2, Rax: 1234),
            (Name: "variant raid entry", Pass: 1, Defence: 0, Raid: 1, Wall: 0, Subrole: 0, Slot: 8, Carrier: 83, Type: 83, Variant: 77, Building: 0, Moat: 0, Player: 8, Branch: 2, Rax: 77),
            (Name: "variant last raid entry", Pass: 1, Defence: 0, Raid: 8, Wall: 0, Subrole: 0, Slot: 15, Carrier: 26, Type: 26, Variant: 9, Building: 0, Moat: 0, Player: 1, Branch: 2, Rax: 9),
            (Name: "variant engineer entry", Pass: 0, Defence: 8, Raid: 0, Wall: 0, Subrole: 0, Slot: 7, Carrier: 30, Type: 30, Variant: 55, Building: 0, Moat: 0, Player: 8, Branch: 1, Rax: 55),
            (Name: "variant carrier differs", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 84, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant in another entry", Pass: 0, Defence: 4, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant defence slot in raid pass", Pass: 1, Defence: 3, Raid: 3, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant defence slot in siege pass", Pass: siege, Defence: 3, Raid: 3, Wall: 3, Subrole: 0x10, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant cursor zero", Pass: 0, Defence: 0, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant cursor beyond list", Pass: 0, Defence: 9, Raid: 0, Wall: 0, Subrole: 0, Slot: 7, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "moat work reads no list slot", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 1, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant moat digger", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: moatDigger, Carrier: 83, Type: 83, Variant: 4321, Building: 0, Moat: 1, Player: 8, Branch: 2, Rax: 4321),
            (Name: "variant moat digger in siege pass", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0x14, Slot: moatDigger, Carrier: 26, Type: 26, Variant: 12, Building: 0, Moat: 1, Player: 3, Branch: 2, Rax: 12),
            (Name: "moat digger slot without moat work", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: moatDigger, Carrier: 83, Type: 83, Variant: 4321, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant siege moat troop", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0xB, Slot: siegeSingle, Carrier: 78, Type: 78, Variant: 31, Building: 0, Moat: 0, Player: 8, Branch: 2, Rax: 31),
            (Name: "variant siege storm troop", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0x10, Slot: siegeSingle + 5, Carrier: 83, Type: 83, Variant: 32, Building: 0, Moat: 0, Player: 8, Branch: 2, Rax: 32),
            (Name: "variant siege reserve troop", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0x13, Slot: siegeSingle + 8, Carrier: 26, Type: 26, Variant: 33, Building: 0, Moat: 0, Player: 1, Branch: 2, Rax: 33),
            (Name: "siege slot of another subrole", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0x11, Slot: siegeSingle + 5, Carrier: 83, Type: 83, Variant: 32, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "siege engineer subrole", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0xA, Slot: siegeSingle, Carrier: 30, Type: 30, Variant: 32, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "siege subrole beyond the wall", Pass: siege, Defence: 0, Raid: 0, Wall: 1, Subrole: 0x15, Slot: wall, Carrier: 83, Type: 83, Variant: 32, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant wall entry", Pass: siege, Defence: 0, Raid: 0, Wall: 3, Subrole: 0x14, Slot: wall + 2, Carrier: 83, Type: 83, Variant: 34, Building: 0, Moat: 0, Player: 8, Branch: 2, Rax: 34),
            (Name: "variant last wall entry", Pass: siege, Defence: 0, Raid: 0, Wall: 24, Subrole: 0x14, Slot: wall + 23, Carrier: 30, Type: 30, Variant: 35, Building: 0, Moat: 0, Player: 8, Branch: 1, Rax: 35),
            (Name: "wall cursor zero", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0x14, Slot: wall, Carrier: 83, Type: 83, Variant: 34, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "wall cursor beyond list", Pass: siege, Defence: 0, Raid: 0, Wall: 25, Subrole: 0x14, Slot: wall + 23, Carrier: 83, Type: 83, Variant: 34, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "wall slot in the raid pass", Pass: 1, Defence: 0, Raid: 3, Wall: 3, Subrole: 0x14, Slot: wall + 2, Carrier: 83, Type: 83, Variant: 34, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant of another player", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: -7, Branch: 4, Rax: 0),
            (Name: "variant slot without building", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 0, Building: 0, Moat: 0, Player: 8, Branch: 4, Rax: 0),
            (Name: "variant with invalid player", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 0, Moat: 0, Player: 0, Branch: 4, Rax: 0),
            (Name: "native building first", Pass: 0, Defence: 3, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 7, Moat: 0, Player: 8, Branch: 2, Rax: 7),
            (Name: "native building in the siege pass", Pass: siege, Defence: 0, Raid: 0, Wall: 0, Subrole: 0xD, Slot: 2, Carrier: 83, Type: 83, Variant: 1234, Building: 9, Moat: 0, Player: 2, Branch: 2, Rax: 9),
            (Name: "native engineer building with moat work", Pass: 0, Defence: 0, Raid: 0, Wall: 0, Subrole: 0, Slot: 2, Carrier: 83, Type: 30, Variant: 1234, Building: 6, Moat: 1, Player: 5, Branch: 1, Rax: 6),
        })
        {
            // A negative player fills the row of -Player while the code runs for player -Player - 1.
            int row = s.Player < 0 ? -s.Player : s.Player == 0 ? 8 : s.Player;
            int runs = s.Player < 0 ? -s.Player - 1 : s.Player;
            int offset = Math.Max(runs, 1) * RaidFixturePlayerStride;
            for (int i = 0; i < AiRaidAdmissionNative.StateBytes - AiRaidAdmissionNative.VariantTableOffset; i += 4)
                Marshal.WriteInt32(state, AiRaidAdmissionNative.VariantTableOffset + i, 0);
            int slot = AiRaidAdmissionNative.VariantTableOffset + (row - 1) * AiRaidAdmissionNative.VariantRowBytes + s.Slot * AiRaidAdmissionNative.VariantSlotBytes;
            Marshal.WriteInt32(state, slot, s.Carrier);
            Marshal.WriteInt32(state, slot + 4, s.Variant);
            Marshal.WriteInt32(state, 0);
            Marshal.WriteInt32(image, 0x379DEC8 + offset, s.Pass);
            Marshal.WriteInt32(image, 0x379DED0 + offset, s.Defence);
            Marshal.WriteInt32(image, 0x379DED4 + offset, s.Raid);
            Marshal.WriteInt32(image, 0x379DED8 + offset, s.Wall);
            ulong[] registers = RaidRegisters();
            registers[0] = (uint)s.Building;
            registers[4] = (uint)offset;
            registers[5] = (uint)s.Type;
            registers[12] = (uint)s.Moat;
            registers[14] = (uint)runs;
            Check(ExecuteRaidFixture(RaidWrapper(M + (uint)rva, registers, frame, (uint)s.Subrole)) == s.Branch, "raid recruitment continuation " + s.Name);
            registers[0] = (uint)s.Rax;
            if (s.Branch == 1) registers[3] = (uint)s.Type;
            CheckRaidRegisters(registers, s.Name);
            // The recruit that goes ahead (branches 1 and 2) leaves its source for the recruit hook; no other path does.
            for (int player = 1; player <= 8; player++)
            {
                int context = AiRaidAdmissionNative.ContextOffset + (player - 1) * AiRaidAdmissionNative.ContextBytes;
                bool recruits = s.Branch <= 2 && player == runs;
                Check(Marshal.ReadInt32(state, context) == (recruits ? AiRaidAdmissionNative.ContextRecruitment : 0), "recorded kind " + s.Name + " player " + player);
                if (!recruits) continue;
                Check(Marshal.ReadInt32(state, context + 4) == s.Type, "recorded type " + s.Name);
                Check(Marshal.ReadInt32(state, context + 8) == s.Moat, "recorded moat flag " + s.Name);
                Check(Marshal.ReadInt32(state, context + 12) == s.Subrole, "recorded siege subrole " + s.Name);
            }
        }
        for (int i = 0; i < AiRaidAdmissionNative.StateBytes - AiRaidAdmissionNative.VariantTableOffset; i += 4)
            Marshal.WriteInt32(state, AiRaidAdmissionNative.VariantTableOffset + i, 0);
    }

    // Bodyguards (0x40230) and economy protection (0x40430): the relocated building read, the variant admission from the
    // player's single-field slot when the read is 0, and the source record for the recruit hook.
    private static void RaidGuardAdmissionTests(byte[] file)
    {
        foreach (var site in new[]
        {
            (Name: "bodyguard", Rva: AiRaidAdmissionNative.BodyguardBuildingRva, Kind: AiRaidAdmissionNative.ContextBodyguard,
                Slot: AiRaidAdmissionNative.VariantBodyguardSlot, Other: AiRaidAdmissionNative.VariantEconomyProtectionSlot),
            (Name: "economy protection", Rva: AiRaidAdmissionNative.EconomyProtectionBuildingRva, Kind: AiRaidAdmissionNative.ContextEconomyProtection,
                Slot: AiRaidAdmissionNative.VariantEconomyProtectionSlot, Other: AiRaidAdmissionNative.VariantBodyguardSlot),
        })
        {
            byte[] original = AiRaidAdmissionNative.GuardBuildingBytes;
            Check(ReadRva(file, site.Rva, original.Length).SequenceEqual(original), "canonical " + site.Name + " building read");
            Marshal.Copy(original, 0, image + site.Rva, original.Length);
            ulong done = Code(CapturingRaidEndpoint(1));
            WriteCode(M + (uint)(site.Rva + original.Length), a => a.AddUnrestrictedJmp(done));
            using var hook = new X64InlineHook(M + (uint)site.Rva, original.Length);
            Check(hook.DisplacedByteCount == original.Length, site.Name + " actual RedBird span");
            if (site.Kind == AiRaidAdmissionNative.ContextBodyguard)
                hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateBodyguardBuilding(assembler, displaced, back, M, S));
            else hook.Generate((assembler, displaced, back) => AiRaidAdmissionNative.GenerateEconomyProtectionBuilding(assembler, displaced, back, M, S));
            hook.Enable();
            Check(hook.IsInstalled, site.Name + " actual RedBird installation");
            foreach (var s in new[]
            {
                (Name: "barracks", Type: 22, Barracks: 5, Post: 0, Palisade: 0, Slot: -1, Carrier: 0, Variant: 0, Player: 8, Rax: 5),
                (Name: "mercenary post", Type: 70, Barracks: 5, Post: 6, Palisade: 0, Slot: -1, Carrier: 0, Variant: 0, Player: 1, Rax: 6),
                (Name: "palisade", Type: 83, Barracks: 5, Post: 6, Palisade: 7, Slot: -1, Carrier: 0, Variant: 0, Player: 4, Rax: 7),
                (Name: "last mercenary type", Type: 77, Barracks: 0, Post: 6, Palisade: 0, Slot: -1, Carrier: 0, Variant: 0, Player: 4, Rax: 6),
                (Name: "native building first", Type: 83, Barracks: 0, Post: 0, Palisade: 7, Slot: site.Slot, Carrier: 83, Variant: 99, Player: 4, Rax: 7),
                (Name: "variant without palisade", Type: 83, Barracks: 5, Post: 6, Palisade: 0, Slot: site.Slot, Carrier: 83, Variant: 1234, Player: 8, Rax: 1234),
                (Name: "variant without barracks", Type: 22, Barracks: 0, Post: 6, Palisade: 7, Slot: site.Slot, Carrier: 22, Variant: 55, Player: 2, Rax: 55),
                (Name: "variant carrier differs", Type: 83, Barracks: 0, Post: 0, Palisade: 0, Slot: site.Slot, Carrier: 84, Variant: 1234, Player: 8, Rax: 0),
                (Name: "variant slot without building", Type: 83, Barracks: 0, Post: 0, Palisade: 0, Slot: site.Slot, Carrier: 83, Variant: 0, Player: 8, Rax: 0),
                (Name: "slot of the other guard", Type: 83, Barracks: 0, Post: 0, Palisade: 0, Slot: site.Other, Carrier: 83, Variant: 1234, Player: 8, Rax: 0),
                (Name: "slot of another player", Type: 83, Barracks: 0, Post: 0, Palisade: 0, Slot: -site.Slot, Carrier: 83, Variant: 1234, Player: 8, Rax: 0),
                (Name: "invalid player", Type: 83, Barracks: 0, Post: 0, Palisade: 0, Slot: site.Slot, Carrier: 83, Variant: 1234, Player: 0, Rax: 0),
                (Name: "nothing", Type: 26, Barracks: 0, Post: 0, Palisade: 0, Slot: -1, Carrier: 0, Variant: 0, Player: 3, Rax: 0),
            })
            {
                for (int i = 0; i < AiRaidAdmissionNative.StateBytes - AiRaidAdmissionNative.VariantTableOffset; i += 4)
                    Marshal.WriteInt32(state, AiRaidAdmissionNative.VariantTableOffset + i, 0);
                // A negative slot fills that slot in the row of player 7 while player 8 recruits; player 0 fills player 8's row.
                int row = s.Slot < 0 ? 7 : s.Player == 0 ? 8 : s.Player;
                if (s.Slot != -1)
                {
                    int slot = AiRaidAdmissionNative.VariantTableOffset + (row - 1) * AiRaidAdmissionNative.VariantRowBytes +
                        Math.Abs(s.Slot) * AiRaidAdmissionNative.VariantSlotBytes;
                    Marshal.WriteInt32(state, slot, s.Carrier);
                    Marshal.WriteInt32(state, slot + 4, s.Variant);
                }
                int block = 0x379ADD0 + s.Player * RaidFixturePlayerStride;
                Marshal.WriteInt32(image, block + 0x15C, s.Barracks);
                Marshal.WriteInt32(image, block + 0x24C, s.Post);
                Marshal.WriteInt32(image, block + 0x29C, s.Palisade);
                ulong[] registers = RaidRegisters();
                registers[0] = 0x55555555;
                registers[1] = (uint)s.Type;
                registers[6] = (uint)s.Player;
                registers[9] = (uint)(s.Player * RaidFixturePlayerStride);
                registers[13] = M + 0x366C210;
                Check(ExecuteRaidFixture(RaidWrapper(M + (uint)site.Rva, registers)) == 1, site.Name + " continuation " + s.Name);
                registers[0] = (uint)s.Rax;
                CheckRaidRegisters(registers, site.Name + " " + s.Name);
                for (int player = 1; player <= 8; player++)
                {
                    int context = AiRaidAdmissionNative.ContextOffset + (player - 1) * AiRaidAdmissionNative.ContextBytes;
                    bool recruits = s.Rax != 0 && player == s.Player;
                    Check(Marshal.ReadInt32(state, context) == (recruits ? site.Kind : 0), site.Name + " recorded kind " + s.Name + " player " + player);
                    if (recruits) Check(Marshal.ReadInt32(state, context + 4) == s.Type && Marshal.ReadInt32(state, context + 8) == 0 &&
                        Marshal.ReadInt32(state, context + 12) == 0, site.Name + " recorded source " + s.Name);
                }
                Marshal.WriteInt32(image, block + 0x15C, 0);
                Marshal.WriteInt32(image, block + 0x24C, 0);
                Marshal.WriteInt32(image, block + 0x29C, 0);
            }
        }
        for (int i = 0; i < AiRaidAdmissionNative.StateBytes - AiRaidAdmissionNative.VariantTableOffset; i += 4)
            Marshal.WriteInt32(state, AiRaidAdmissionNative.VariantTableOffset + i, 0);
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

    // frame: bytes the wrapper reserved below the saved registers (the caller's locals, e.g. 0x40740's [rsp+0x30]).
    private static Action<Assembler> CapturingRaidEndpoint(int branch, int frame = 0) => assembler =>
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
        assembler.add(rsp, 16 + frame);
        assembler.pop(r15); assembler.pop(r14); assembler.pop(r13); assembler.pop(r12);
        assembler.pop(rdi); assembler.pop(rsi); assembler.pop(rbp); assembler.pop(rbx);
        assembler.mov(eax, branch);
        assembler.ret();
    };

    private static ulong RaidWrapper(ulong entry, ulong[] registers, int frame = 0, ulong local30 = 0) => Code(assembler =>
    {
        assembler.push(rbx); assembler.push(rbp); assembler.push(rsi); assembler.push(rdi);
        assembler.push(r12); assembler.push(r13); assembler.push(r14); assembler.push(r15);
        if (frame > 0)
        {
            assembler.sub(rsp, frame);
            assembler.mov(rax, local30);
            assembler.mov(__qword_ptr[rsp + 0x30], rax);
        }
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
