using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using APIShared.Simulation;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Assembly;
using RedBird.X64.Hooks;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;
using static Iced.Intel.AssemblerRegisters;

namespace APIShared.Units
{
    // Per-unit attack range of troop variants. The native range table (RVA 0x2DA8F0, Int32 per projectile type, the type
    // chosen from the carrier) has two readers in unit logic, both already wrapped by the Script Extender's per-type range
    // hooks; these stubs sit beside the Extender's spans and never touch its bytes:
    // - Target search 0x18E9A0 (hot): the Extender's 14-byte hook at 0x18EB20 displaces the table read and the LEA up to
    //   0x18EB2F. The stub at 0x18EB2F (imul eax,eax / mov [rsp+0x54],eax / movzx ...) replaces eax before it is squared.
    //   r15 = sign-extended unit id, rsi = id*0x490, r8 = unit manager, all unchanged since the prologue.
    // - Leaf 0x19B630 (manager, unitId, targetId), "ammunition and target in reach": it never moves rsp and the unit id
    //   is gone after the entry. The entry stub stores the id (0 for a foreign manager) in the caller's free r9 home slot
    //   [rsp+0x20]; the Extender's own entry-side hook (0x19B64E) uses [rsp+0x18]. The Extender's hook at 0x19B786 displaces
    //   0x19B786..0x19B795 (table read, rdi restore, first imul), so the second stub ends right before it (0x19B777..0x19B785)
    //   and evaluates the verified leaf tail using the explicit variant range. The unmarked path continues through
    //   the Extender's own table read. The carrier's earlier special attack prerequisites still apply.
    // Lookups are native: a per-slot table (UnitVariantSlotTable) holds range and GlobalId, rebuilt after every simulation
    // tick from the identity marks (deterministic on every peer) and cleared on mission start and end.
    // - Projectile flight: the init leaf 0xA1DB0 (projectile manager rcx -> r9, projectile id -> rdx = id*0xE8, type r8d ->
    //   rcx; r11 = image base; no .pdata, no frame) sets the launch speed [proj+0xAA] from table 0x2DADD0 for the ballistic
    //   flight classes (table 0x2DAD00, bit mask 0x241: classes 0, 6, 9) or the fixed angle [proj+0xB0] otherwise. The
    //   launch function then solves the angle for the fixed speed with g = 9.812 (0x9E110; 45 degrees when out of reach).
    //   The Extender's 23-byte hook at 0xA1E0C (ballistic branch) recomputes the speed for carriers with an Extender type
    //   range. Both branches join at 0xA1E40; the stub there (0xA1E40/16: the two movs of the per-type value into
    //   [proj+0xAC]) runs the originals and then, for a ballistic projectile whose source unit (proj+0xB6, set by the spawn
    //   0x9B6xx before the init, kept by the re-init 0xA06A0) is in the table, writes
    //   Solve(dx, dy, height delta, Scale(launch, variant range, native range of the projectile type)) to [proj+0xAA].
    //   Scale keeps the carrier's ratio of flight reach (v^2 / g) to range; Solve is the Extender's
    //   NativeProjectileRangeSolverEx formula (minimum speed for this target, Chebyshev distance), so a shot never falls
    //   short. Both run in two native helper functions (ExecutableFunction, Win64 ABI, xmm0-xmm2) that the unit tests call.
    internal static unsafe class UnitVariantRangeNative
    {
        internal const string SiteGroup = "Units.VariantAttackRange";
        internal const int SearchRva = 0x18EB2F, SearchLength = 16;
        internal const int EntryRva = 0x19B630, EntryLength = 20;
        internal const int ReachRva = 0x19B777, ReachLength = 15;
        internal const int RangeTableRva = 0x2DA8F0, ManagerRva = 0x67E8400, UnitSentinel = 0x65C, UnitStride = 0x490;
        internal const int GlobalIdOffset = 0x94, ManagerGlobalIdOffset = UnitSentinel + GlobalIdOffset;
        internal const int Slots = 10000, StoredUnitSlot = 0x20;
        internal const int FlightRva = 0xA1E40, FlightLength = 16, FlightInitRva = 0xA1DB0;
        internal const int ProjectileClassRva = 0x2DAD00, LaunchRva = 0x2DADD0, BallisticClasses = 0x241, LastClass = 9;
        internal const int SourceUnitOffset = 0xB6, LaunchOffset = 0xAA, HeightDeltaOffset = 0xA4;
        internal const int SourceXOffset = 0x4C, SourceYOffset = 0x4E, TargetXOffset = 0x52, TargetYOffset = 0x54;
        internal const int MaximumLaunch = 0x7FFF;
        // The Extender's constant (g / 2) of NativeProjectileRangeSolverEx, bit for bit.
        internal const long HalfGravityBits = 4617209683370357817L;
        internal static readonly byte[] SearchBytes = NativeInlineStub.Hex("0FAFC089442454420FB78406F4090000");
        internal static readonly byte[] EntryBytes = NativeInlineStub.Hex("48895C240848897C24104863C2488D3DBC49E6FF");
        internal static readonly byte[] ReachBytes = NativeInlineStub.Hex("C1F90383E20703D033C0C1FA032BD1");
        // Load-image context the stubs rely on: the Extender-hooked table reads in front of / behind the spans.
        internal static readonly byte[] SearchRead = NativeInlineStub.Hex("418B848AF0A82D004C8D15D1986506");
        internal static readonly byte[] ReachRead = NativeInlineStub.Hex("418B8C3AF0A82D00488B7C24100FAFD20FAFC94103D13BD10F9EC0C3");
        internal static readonly byte[] FlightBytes = NativeInlineStub.Hex("418B848BA0AE2D004289840AAC000000");
        // Load image of the init leaf from its entry up to the stub: register setup, class test and both branches.
        internal static readonly byte[] FlightInit = NativeInlineStub.Hex(
            "4C8BC94863C24869D0E80000004C8D1D3CE2F5FF664489440A3E4963C8410FB7848B60AB2D00664289440A1A" +
            "410FB7848B30AC2D00664289440A1833C04289440A2C410FB7848B70AF2D00664289440A24418B848B00AD2D00" +
            "83F809772041BA41020000410FA3C27314410FB7848BD0AD2D00664289840AAA000000EB12410FB7848BD0AD2D00" +
            "664289840AB0000000");

        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> search = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> entry = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> reach = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> flight = new HookHandle<X64InlineHook>();
        private static ExecutableFunction scaleFunction, solveFunction;
        private static IntPtr flightCounter;
        private static readonly object Gate = new object();
        private static (UnitVariantDefinition Definition, int Range)[] rows = Array.Empty<(UnitVariantDefinition, int)>();
        private static UnitVariantSlotTable table;
        private static IntPtr memory;
        private static ManualLogSource log;
        private static string unavailable = "Variant attack range is not initialised.";
        // Diagnostics for test plugins (read by reflection): table rebuilds, and ballistic launches rewritten for a
        // variant source (native counter, mirrored after every rebuild).
        internal static long Rebuilds, FlightApplied;

        internal static bool IsReady => Publication.IsReady && unavailable == null;
        internal static string Diagnostic => unavailable ?? string.Empty;

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(SearchRva, SearchLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(EntryRva, EntryLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(ReachRva, ReachLength, NativeSiteMode.Exclusive),
            new NativeSiteSpan(FlightRva, FlightLength, NativeSiteMode.Exclusive)
        };

        // Startup step after mission lifecycle and simulation ticks are available.
        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Publication.ThrowIfUnavailable(); if (Publication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
            { unavailable = "Variant attack range needs the audited native image."; throw new InvalidOperationException(unavailable); }
            var group = new NativeInlineStubGroup(SiteGroup, Publication);
            try
            {
                var image = context.Memory;
                if (image.Length < ManagerRva + UnitSentinel + Slots * UnitStride || image.Length < RangeTableRva + 36 * sizeof(int) ||
                    Marshal.SizeOf(typeof(GameUnit)) != UnitStride ||
                    Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_GlobalId)).ToInt32() != GlobalIdOffset ||
                    typeof(GameUnit).GetField(nameof(GameUnit.r_GlobalId))?.FieldType != typeof(uint))
                    throw new InvalidOperationException("Variant attack range: unit layout or image size differs.");
                if (!NativeInlineStub.SnapshotMatches(image, SearchRva, SearchBytes) || !NativeInlineStub.SnapshotMatches(image, SearchRva - SearchRead.Length, SearchRead) ||
                    !NativeInlineStub.SnapshotMatches(image, EntryRva, EntryBytes) || !NativeInlineStub.SnapshotMatches(image, ReachRva, ReachBytes) ||
                    !NativeInlineStub.SnapshotMatches(image, ReachRva + ReachLength, ReachRead) ||
                    !NativeInlineStub.SnapshotMatches(image, FlightInitRva, FlightInit) || !NativeInlineStub.SnapshotMatches(image, FlightRva, FlightBytes))
                    throw new InvalidOperationException("Variant attack range reference bytes differ in the load image.");
                foreach (var site in new[] { (SearchRva, SearchBytes), (EntryRva, EntryBytes), (ReachRva, ReachBytes), (FlightRva, FlightBytes) })
                {
                    byte[] live = NativeInlineStub.ReadLive(context.ModuleHandle, site.Item1, site.Item2.Length);
                    if (!live.AsSpan().SequenceEqual(site.Item2))
                        throw new InvalidOperationException("Variant attack range RVA 0x" + site.Item1.ToString("X") + " is already modified: " +
                            BitConverter.ToString(live) + ".");
                }
                ulong module = unchecked((ulong)context.ModuleHandle.ToInt64());
                foreach (var site in new[] { (SearchRva, SearchLength), (EntryRva, EntryLength), (ReachRva, ReachLength), (FlightRva, FlightLength) })
                    if (NativeInlineStub.ProbeDisplacement(module + (uint)site.Item1, site.Item2) != site.Item2)
                        throw new InvalidOperationException("Variant attack range backend span differs at RVA 0x" + site.Item1.ToString("X") + ".");

                memory = Marshal.AllocHGlobal(Slots * UnitVariantSlotTable.EntrySize);
                for (int i = 0; i < Slots; i++) Marshal.WriteInt64(memory, i * UnitVariantSlotTable.EntrySize, 0L);
                var candidate = new UnitVariantSlotTable(memory, Slots);
                ulong tableAddress = unchecked((ulong)memory.ToInt64());
                ulong unitGlobalIds = module + ManagerRva + ManagerGlobalIdOffset;
                ulong manager = module + ManagerRva;
                scaleFunction = ExecutableFunction.Create(GenerateScale);
                solveFunction = ExecutableFunction.Create(GenerateSolve);
                flightCounter = Marshal.AllocHGlobal(sizeof(long));
                Marshal.WriteInt64(flightCounter, 0L);
                var helpers = new FlightHelpers(Address(scaleFunction.EntryPoint), Address(solveFunction.EntryPoint), Address(flightCounter));

                void Search(Assembler a, ReadOnlySpan<Instruction> o, ulong back) => GenerateSearch(a, o, back, module, tableAddress);
                void Entry(Assembler a, ReadOnlySpan<Instruction> o, ulong back) => GenerateEntry(a, o, back, module, manager);
                void Reach(Assembler a, ReadOnlySpan<Instruction> o, ulong back) => GenerateReach(a, o, back, module, tableAddress, unitGlobalIds);
                void Flight(Assembler a, ReadOnlySpan<Instruction> o, ulong back) => GenerateFlight(a, o, back, module, tableAddress, unitGlobalIds, helpers);
                var sites = new (HookHandle<X64InlineHook> Handle, int Rva, int Length, byte[] Bytes, NativeInlineStub.Generator Generate)[]
                {
                    (search, SearchRva, SearchLength, SearchBytes, Search),
                    (entry, EntryRva, EntryLength, EntryBytes, Entry),
                    (reach, ReachRva, ReachLength, ReachBytes, Reach),
                    (flight, FlightRva, FlightLength, FlightBytes, Flight)
                };
                foreach (var site in sites)
                    NativeInlineStub.ExpectedStub(module + (uint)site.Rva, site.Bytes, site.Length, site.Generate,
                        module + NativeInlineStub.PreflightStubOffset, "Invalid variant attack range instruction span.");
                void Verify(bool installed)
                {
                    foreach (var site in sites)
                    {
                        ulong at = module + (uint)site.Rva;
                        NativeInlineStub.Verify(site.Handle, at, site.Length, installed,
                            stub => NativeInlineStub.ExpectedStub(at, site.Bytes, site.Length, site.Generate, stub, "Invalid variant attack range instruction span."),
                            check => "Invalid variant attack range hook at RVA 0x" + site.Rva.ToString("X") + ": " + check);
                    }
                }

                group.Claim(Spans());
                group.Begin(context.Region);
                foreach (var site in sites) group.Add(site.Handle, module + (uint)site.Rva, site.Generate, site.Length);
                var result = group.Commit("Incomplete variant attack range hook preparation.");
                Verify(false);
                Volatile.Write(ref table, candidate);
                group.Publish(result, typeof(UnitVariantRangeNative), () => Verify(true));
                NativeApiLog.Info(log, "Variant attack range hooks installed: rva=0x18EB2F/16, 0x19B630/20, 0x19B777/15, 0xA1E40/16 (flight); table " +
                    Slots + " slots; process lifetime.");
            }
            catch (Exception error)
            {
                group.RollbackUnpublished(() =>
                {
                    Volatile.Write(ref table, null);
                    if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory);
                    if (flightCounter != IntPtr.Zero) Marshal.FreeHGlobal(flightCounter);
                    scaleFunction?.Dispose(); solveFunction?.Dispose();
                    memory = IntPtr.Zero; flightCounter = IntPtr.Zero; scaleFunction = null; solveFunction = null;
                });
                unavailable = "Variant attack range is unavailable: " + error.Message;
                throw;
            }

            // Hooks are live with an empty table; without maintenance no range may be accepted.
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var lifecycle, out var diagnostic) ||
                !lifecycle.TryRegisterObserver("unit-variant-range", null, _ => Clear(), null, out diagnostic))
            {
                unavailable = "Variant attack range needs mission lifecycle: " + diagnostic?.Reason;
                throw new InvalidOperationException(unavailable);
            }
            // After the identity reconcile (order -1000), before ordinary consumers.
            if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "unit-variant-range/table", Tick, out string reason, -990))
            {
                unavailable = "Variant attack range needs simulation ticks: " + reason;
                throw new InvalidOperationException(unavailable);
            }
            unavailable = null;
        }

        // Every variant with its own range; replaced whole by UnitVariantValuesRuntime.Set.
        internal static void Publish((UnitVariantDefinition Definition, int Range)[] next) =>
            Volatile.Write(ref rows, next ?? Array.Empty<(UnitVariantDefinition, int)>());

        private static void Clear()
        {
            var current = Volatile.Read(ref table);
            if (current == null) return;
            lock (Gate) current.Clear();
        }

        internal static void Refresh() => Tick(0);

        internal static void UpdateMember(int slot, uint globalId, UnitIdentitySnapshot identity, UnitVariantValues values)
        {
            var current = Volatile.Read(ref table);
            if (current == null || !IsReady) return;
            lock (Gate)
            {
                if (values?.AttackRange is int range && !identity.IsPendingRecruitment) current.Set(slot, globalId, range);
                else current.Remove(slot, globalId);
            }
        }

        private static void Tick(int ignored)
        {
            var current = Volatile.Read(ref table);
            if (current == null || !Publication.IsReady) return;
            try
            {
                var wanted = Volatile.Read(ref rows);
                lock (Gate)
                {
                    if (flightCounter != IntPtr.Zero) Volatile.Write(ref FlightApplied, Marshal.ReadInt64(flightCounter));
                    if (wanted.Length == 0) { if (current.ActiveCount != 0) current.Clear(); return; }
                    current.Begin();
                    foreach (var row in wanted)
                    {
                        var members = UnitIdentityRuntime.Instance.Members(row.Definition);
                        for (int i = 0; i < members.Count; i++)
                        {
                            UnitIdentitySnapshot member = members[i];
                            // A peasant still walking to its barracks is not yet the carrier.
                            if (!member.IsPendingRecruitment) current.Set(member.UnitId, member.GlobalId, row.Range);
                        }
                    }
                    current.End();
                }
                Interlocked.Increment(ref Rebuilds);
            }
            catch (Exception error)
            {
                RuntimeHealth.Failure(log, "unit-variant-values/range", false, "Variant attack range table failed: " + error.Message);
            }
        }

        internal static void GenerateSearch(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, ulong module, ulong tableAddress)
        {
            if (back != module + SearchRva + SearchLength || original.Length != 3 || original[0].Code != Code.Imul_r32_rm32 ||
                original[1].Code != Code.Mov_rm32_r32 || original[2].Code != Code.Movzx_r32_rm16)
                throw new InvalidOperationException("Variant attack range search span changed.");
            var keep = asm.CreateLabel();
            asm.push(rcx); asm.push(rdx);
            asm.cmp(r15, Slots); asm.jae(keep);
            asm.mov(rdx, tableAddress);
            asm.mov(ecx, __dword_ptr[rsi + r8 + ManagerGlobalIdOffset]);
            asm.cmp(ecx, __dword_ptr[rdx + r15 * 8 + 4]); asm.jne(keep);
            asm.mov(ecx, __dword_ptr[rdx + r15 * 8]);
            asm.test(ecx, ecx); asm.je(keep);
            asm.mov(eax, ecx);
            asm.Label(ref keep);
            asm.pop(rdx); asm.pop(rcx);
            foreach (Instruction instruction in original) asm.AddInstruction(instruction);
        }

        internal static void GenerateEntry(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, ulong module, ulong manager)
        {
            if (back != module + EntryRva + EntryLength || original.Length != 4 || original[0].Code != Code.Mov_rm64_r64 ||
                original[1].Code != Code.Mov_rm64_r64 || original[2].Code != Code.Movsxd_r64_rm32 || original[3].Code != Code.Lea_r64_m ||
                !original[3].IsIPRelativeMemoryOperand || original[3].IPRelativeMemoryAddress != module)
                throw new InvalidOperationException("Variant attack range entry span changed.");
            // rax and r11 are written before any read in the original; flags are dead at the entry.
            asm.xor(eax, eax);
            asm.mov(r11, manager);
            asm.cmp(rcx, r11);
            asm.cmove(eax, edx);
            asm.mov(__dword_ptr[rsp + StoredUnitSlot], eax);
            foreach (Instruction instruction in original) asm.AddInstruction(instruction);
        }

        internal static void GenerateReach(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, ulong module, ulong tableAddress, ulong unitGlobalIds)
        {
            if (back != module + ReachRva + ReachLength || original.Length != 6 || original[3].Code != Code.Xor_r32_rm32 ||
                original[5].Code != Code.Sub_r32_rm32)
                throw new InvalidOperationException("Variant attack range reach span changed.");
            foreach (Instruction instruction in original) asm.AddInstruction(instruction);
            // r8 and r11 are dead here; eax (0, the setle result base) is saved; flags are dead until the final cmp.
            var keep = asm.CreateLabel();
            asm.push(rax);
            asm.mov(r11d, __dword_ptr[rsp + StoredUnitSlot + 8]);
            asm.cmp(r11d, Slots); asm.jae(keep);
            asm.imul(r8, r11, UnitStride);
            asm.mov(rax, unitGlobalIds);
            asm.mov(r8d, __dword_ptr[rax + r8]);
            asm.mov(rax, tableAddress);
            asm.cmp(r8d, __dword_ptr[rax + r11 * 8 + 4]); asm.jne(keep);
            asm.mov(ecx, __dword_ptr[rax + r11 * 8]);
            asm.test(ecx, ecx); asm.je(keep);
            // 19B786's audited leaf tail. The Extender overrides the table read in
            // this tail, so an explicit variant takes the same compare directly.
            asm.pop(rax);
            asm.mov(rdi, __qword_ptr[rsp + 0x10]);
            asm.imul(edx, edx);
            asm.imul(ecx, ecx);
            asm.add(edx, r9d);
            asm.cmp(edx, ecx);
            asm.setle(al);
            asm.ret();
            asm.Label(ref keep);
            asm.pop(rax);
        }
        private static ulong Address(IntPtr pointer) => unchecked((ulong)pointer.ToInt64());

        internal readonly struct FlightHelpers
        {
            internal FlightHelpers(ulong scale, ulong solve, ulong counter) { Scale = scale; Solve = solve; Counter = counter; }
            internal ulong Scale { get; }
            internal ulong Solve { get; }
            internal ulong Counter { get; }
        }

        // Managed reference of the two native helpers (the tests compare them over many inputs).
        internal static int ScaledLaunch(int launch, int range, int nativeRange)
        {
            double value = Math.Round(Math.Sqrt((double)range / nativeRange) * launch, MidpointRounding.ToEven);
            // Never slower than the carrier: a shorter range is enforced by target selection, and slower arrows fell short
            // of targets inside the shorter range in the game test.
            value = Math.Max(value, launch);
            return (int)Math.Max(1, Math.Min(MaximumLaunch, value));
        }

        internal static int SolvedLaunch(int dx, int dy, int height, int launch)
        {
            int distance = Math.Max(Math.Abs(dx), Math.Abs(dy)) << 3;
            double h = height;
            double speed = Math.Ceiling(Math.Sqrt((Math.Sqrt(h * h + (double)distance * distance) + h) * BitConverter.Int64BitsToDouble(HalfGravityBits)));
            uint needed = unchecked((uint)(int)speed);
            long result = needed <= unchecked((uint)launch) ? launch : (long)needed + 1;
            return (int)Math.Max(1, Math.Min(MaximumLaunch, result));
        }

        // int Scale(int launch (ecx), int range (edx), int nativeRange (r8d)): max(launch, round(launch * sqrt(range / nativeRange))),
        // clamped to 1..0x7FFF. Callers pass positive ranges. Uses xmm0-xmm1 only.
        internal static void GenerateScale(Assembler asm)
        {
            var low = asm.CreateLabel(); var high = asm.CreateLabel();
            asm.cvtsi2sd(xmm0, edx);
            asm.cvtsi2sd(xmm1, r8d);
            asm.divsd(xmm0, xmm1);
            asm.sqrtsd(xmm0, xmm0);
            asm.cvtsi2sd(xmm1, ecx);
            asm.mulsd(xmm0, xmm1);
            asm.roundsd(xmm0, xmm0, 0);
            asm.cvttsd2si(eax, xmm0);
            asm.cmp(eax, ecx); asm.cmovl(eax, ecx);
            asm.cmp(eax, 1); asm.jl(low);
            asm.cmp(eax, MaximumLaunch); asm.jg(high);
            asm.ret();
            asm.Label(ref low); asm.mov(eax, 1); asm.ret();
            asm.Label(ref high); asm.mov(eax, MaximumLaunch); asm.ret();
        }

        // int Solve(int dx (ecx), int dy (edx), int height (r8d), int launch (r9d)): the Extender's
        // NativeProjectileRangeSolverEx (launch, or the minimum speed for the target plus one when that is higher),
        // clamped to 1..0x7FFF. Uses xmm0-xmm2 only.
        internal static void GenerateSolve(Assembler asm)
        {
            var keep = asm.CreateLabel(); var clamp = asm.CreateLabel(); var low = asm.CreateLabel(); var high = asm.CreateLabel();
            asm.mov(eax, ecx); asm.sar(eax, 31); asm.xor(ecx, eax); asm.sub(ecx, eax);
            asm.mov(eax, edx); asm.sar(eax, 31); asm.xor(edx, eax); asm.sub(edx, eax);
            asm.cmp(ecx, edx); asm.cmovl(ecx, edx);
            asm.cvtsi2sd(xmm0, r8d);
            asm.movapd(xmm1, xmm0);
            asm.mulsd(xmm1, xmm1);
            asm.shl(ecx, 3);
            asm.cvtsi2sd(xmm2, ecx);
            asm.mulsd(xmm2, xmm2);
            asm.addsd(xmm1, xmm2);
            asm.sqrtsd(xmm1, xmm1);
            asm.addsd(xmm1, xmm0);
            asm.mov(rax, unchecked((ulong)HalfGravityBits));
            asm.movq(xmm2, rax);
            asm.mulsd(xmm1, xmm2);
            asm.sqrtsd(xmm1, xmm1);
            asm.roundsd(xmm1, xmm1, 2);
            asm.cvttsd2si(eax, xmm1);
            asm.cmp(eax, r9d); asm.jbe(keep);
            asm.inc(eax);
            asm.jmp(clamp);
            asm.Label(ref keep);
            asm.mov(eax, r9d);
            asm.Label(ref clamp);
            // Signed clamp of the unsigned result: anything above 0x7FFF (including wrapped values) is the maximum.
            asm.cmp(eax, MaximumLaunch); asm.ja(high);
            asm.cmp(eax, 1); asm.jl(low);
            asm.ret();
            asm.Label(ref low); asm.mov(eax, 1); asm.ret();
            asm.Label(ref high); asm.mov(eax, MaximumLaunch); asm.ret();
        }

        internal static void GenerateFlight(Assembler asm, ReadOnlySpan<Instruction> original, ulong back, ulong module, ulong tableAddress,
            ulong unitGlobalIds, FlightHelpers helpers)
        {
            if (back != module + FlightRva + FlightLength || original.Length != 2 || original[0].Code != Code.Mov_r32_rm32 ||
                original[1].Code != Code.Mov_rm32_r32)
                throw new InvalidOperationException("Variant attack range flight span changed.");
            foreach (Instruction instruction in original) asm.AddInstruction(instruction);
            // rcx = projectile type (movsxd), rdx = projectile id*0xE8, r9 = projectile manager, r11 = image base; rax and
            // r10 are dead after the span, the flags too (lea/cmp follow). Everything else used here is saved.
            var done = asm.CreateLabel();
            asm.push(rbp); asm.push(rbx); asm.push(rcx); asm.push(rdx); asm.push(r8); asm.push(r9); asm.push(r10); asm.push(r11);
            asm.mov(rbp, rsp);
            asm.mov(eax, __dword_ptr[r11 + rcx * 4 + ProjectileClassRva]);
            asm.cmp(eax, LastClass); asm.ja(done);
            asm.mov(r10d, BallisticClasses);
            asm.bt(r10d, eax); asm.jae(done);
            asm.movsx(r10, __word_ptr[rdx + r9 + SourceUnitOffset]);
            asm.test(r10, r10); asm.jle(done);
            asm.cmp(r10, Slots); asm.jae(done);
            asm.imul(rax, r10, UnitStride);
            asm.mov(r8, unitGlobalIds);
            asm.mov(eax, __dword_ptr[r8 + rax]);
            asm.mov(r8, tableAddress);
            asm.cmp(eax, __dword_ptr[r8 + r10 * 8 + 4]); asm.jne(done);
            asm.mov(r8d, __dword_ptr[r8 + r10 * 8]);
            asm.test(r8d, r8d); asm.je(done);
            asm.mov(r10d, __dword_ptr[r11 + rcx * 4 + RangeTableRva]);
            asm.test(r10d, r10d); asm.jle(done);
            asm.lea(rbx, __qword_ptr[rdx + r9]);
            // Aligned frame: 0x20 shadow space, xmm0-xmm2 saved above it.
            asm.and(rsp, -16);
            asm.sub(rsp, 0x50);
            asm.movdqu(__xmmword_ptr[rsp + 0x20], xmm0); asm.movdqu(__xmmword_ptr[rsp + 0x30], xmm1); asm.movdqu(__xmmword_ptr[rsp + 0x40], xmm2);
            asm.movzx(ecx, __word_ptr[r11 + rcx * 4 + LaunchRva]);
            asm.mov(edx, r8d);
            asm.mov(r8d, r10d);
            asm.mov(rax, helpers.Scale);
            asm.call(rax);
            asm.mov(r9d, eax);
            asm.movsx(ecx, __word_ptr[rbx + TargetXOffset]); asm.movsx(eax, __word_ptr[rbx + SourceXOffset]); asm.sub(ecx, eax);
            asm.movsx(edx, __word_ptr[rbx + TargetYOffset]); asm.movsx(eax, __word_ptr[rbx + SourceYOffset]); asm.sub(edx, eax);
            asm.mov(r8d, __dword_ptr[rbx + HeightDeltaOffset]);
            asm.mov(rax, helpers.Solve);
            asm.call(rax);
            asm.mov(__word_ptr[rbx + LaunchOffset], ax);
            asm.mov(rax, helpers.Counter);
            asm.@lock.inc(__qword_ptr[rax]);
            asm.movdqu(xmm0, __xmmword_ptr[rsp + 0x20]); asm.movdqu(xmm1, __xmmword_ptr[rsp + 0x30]); asm.movdqu(xmm2, __xmmword_ptr[rsp + 0x40]);
            asm.Label(ref done);
            asm.mov(rsp, rbp);
            asm.pop(r11); asm.pop(r10); asm.pop(r9); asm.pop(r8); asm.pop(rdx); asm.pop(rcx); asm.pop(rbx); asm.pop(rbp);
        }
    }
}
