using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using Iced.Intel;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.X64.Hooks;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API.LowLevel;

namespace APIShared.Units.AiMilitary.Native
{
    internal static unsafe partial class AiRaidAdmissionNative
    {
        internal const string SiteName = "ai-raid-admission";
        private static readonly byte[] ClassifyContinuation = NativeInlineStub.Hex("48896C2438");
        private static readonly byte[] RecoverContinuation = NativeInlineStub.Hex("4883C4205BC3");
        private static readonly byte[] RecruitContinuation = NativeInlineStub.Hex("458BCE895C2420");
        private static readonly byte[] BodyguardContinuation = NativeInlineStub.Hex("85C00F84F8000000");
        private static readonly byte[] EconomyProtectionContinuation = NativeInlineStub.Hex("85C00F84D9000000");
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static readonly HookHandle<X64InlineHook> Classify = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> Recover = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> Recruit = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> Bodyguard = new HookHandle<X64InlineHook>();
        private static readonly HookHandle<X64InlineHook> EconomyProtection = new HookHandle<X64InlineHook>();
        private static IntPtr module, state;
        private static HookTransaction transaction;

        internal static bool IsReady => Publication.IsReady;
        internal static bool IsActive => IsReady && Volatile.Read(ref *(int*)state) != 0;
        internal static bool HasLiveEntries => IsReady &&
            HasLiveEntry(Classify, ClassifyRva, ClassifyBytes.Length) &&
            HasLiveEntry(Recover, RecoverRva, RecoverBytes.Length) &&
            HasLiveEntry(Recruit, RecruitRva, RecruitBytes.Length) &&
            HasLiveEntry(Bodyguard, BodyguardBuildingRva, GuardBuildingBytes.Length) &&
            HasLiveEntry(EconomyProtection, EconomyProtectionBuildingRva, GuardBuildingBytes.Length);
        internal static void SetActive(bool active)
        {
            if (IsReady) Volatile.Write(ref *(int*)state, active ? 1 : 0);
        }

        // Troop variant admission (UnitVariantBuildingAdmission): one slot of a player's row, read by the recruitment stubs
        // on the simulation thread inside 0x40740, 0x40230 and 0x40430. Written only on that thread (AI recruitment Begin/End).
        internal static bool SetVariantSlot(int player, int slot, int carrier, int building)
        {
            if (!IsReady || player < 1 || player > 8 || slot < 0 || slot >= VariantSlots) return false;
            int* entry = (int*)((byte*)state + VariantTableOffset + (player - 1) * VariantRowBytes + slot * VariantSlotBytes);
            entry[1] = building; entry[0] = carrier;
            return true;
        }

        internal static void ClearVariantRow(int player)
        {
            if (!IsReady || player < 1 || player > 8) return;
            int* row = (int*)((byte*)state + VariantTableOffset + (player - 1) * VariantRowBytes);
            for (int i = 0; i < VariantRowBytes / sizeof(int); i++) row[i] = 0;
        }

        // Whole table and all records, at every mission start and end: the bodyguard and economy protection slots outlive a
        // 0x40740 call (UnitVariantBuildingAdmission) and must never reach another mission, least of all a multiplayer one.
        internal static void ClearVariantState()
        {
            if (!IsReady) return;
            for (int offset = VariantTableOffset; offset < StateBytes; offset += sizeof(int)) *(int*)((byte*)state + offset) = 0;
        }

        // Source of the recruit the stubs let through for this player (just before the native recruit call); taking it clears
        // it, so it never outlives that recruit. False when no stub recorded one.
        internal static bool TakeContext(int player, out int kind, out int type, out int moat, out int subrole)
        {
            kind = type = moat = subrole = 0;
            if (!IsReady || player < 1 || player > 8) return false;
            int* context = (int*)((byte*)state + ContextOffset + (player - 1) * ContextBytes);
            kind = context[0]; type = context[1]; moat = context[2]; subrole = context[3];
            context[0] = 0;
            return kind != 0;
        }

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(ClassifyRva, ClassifyBytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(RecoverRva, RecoverBytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(RecruitRva, RecruitBytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(BodyguardBuildingRva, GuardBuildingBytes.Length, NativeSiteMode.Exclusive),
            new NativeSiteSpan(EconomyProtectionBuildingRva, GuardBuildingBytes.Length, NativeSiteMode.Exclusive)
        };

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            Publication.ThrowIfUnavailable();
            if (IsReady) return;
            if (!string.Equals(hash, Quota.AiQuotaNativeContract.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AI raid admission requires the audited CrusaderDE.dll.");
            module = context.ModuleHandle;
            Preflight(context.Memory, ClassifyRva, ClassifyBytes, ClassifyContinuation, GenerateClassification);
            Preflight(context.Memory, RecoverRva, RecoverBytes, RecoverContinuation, GenerateRecovery);
            Preflight(context.Memory, RecruitRva, RecruitBytes, RecruitContinuation, GenerateRecruitment, allowAdjacentHook: true);
            Preflight(context.Memory, BodyguardBuildingRva, GuardBuildingBytes, BodyguardContinuation, GenerateBodyguardBuilding);
            Preflight(context.Memory, EconomyProtectionBuildingRva, GuardBuildingBytes, EconomyProtectionContinuation, GenerateEconomyProtectionBuilding);
            var claim = NativeSiteRegistry.Register(APISharedPlugin.PluginGuid, SiteName, Spans());
            if (!claim.Succeeded) throw new InvalidOperationException(claim.Reason);
            try
            {
                state = Marshal.AllocHGlobal(StateBytes);
                for (int offset = 0; offset < StateBytes; offset += sizeof(int)) Marshal.WriteInt32(state, offset, 0);
                transaction = new HookTransaction(context.Region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                    new HookTransactionOptions { InstallOnCommit = false, FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true });
                transaction.AddInline(Classify, HookTarget.FromAddress(Address(ClassifyRva)),
                    (a, original, back) => GenerateClassification(a, original, back, Address(0), StateAddress),
                    hookSize: ClassifyBytes.Length);
                transaction.AddInline(Recover, HookTarget.FromAddress(Address(RecoverRva)),
                    (a, original, back) => GenerateRecovery(a, original, back, Address(0), StateAddress),
                    hookSize: RecoverBytes.Length);
                transaction.AddInline(Recruit, HookTarget.FromAddress(Address(RecruitRva)),
                    (a, original, back) => GenerateRecruitment(a, original, back, Address(0), StateAddress),
                    hookSize: RecruitBytes.Length);
                transaction.AddInline(Bodyguard, HookTarget.FromAddress(Address(BodyguardBuildingRva)),
                    (a, original, back) => GenerateBodyguardBuilding(a, original, back, Address(0), StateAddress),
                    hookSize: GuardBuildingBytes.Length);
                transaction.AddInline(EconomyProtection, HookTarget.FromAddress(Address(EconomyProtectionBuildingRva)),
                    (a, original, back) => GenerateEconomyProtectionBuilding(a, original, back, Address(0), StateAddress),
                    hookSize: GuardBuildingBytes.Length);
                var result = transaction.Commit();
                if (!result.IsCompleteSuccess) throw new InvalidOperationException("AI raid hook preparation was incomplete.");
                Validate(false);
                NativeHookPublication.Enable(transaction, result, Publication, typeof(AiRaidAdmissionNative), () => Validate(true));
                NativeApiLog.Info(log, "AI raid admission reference-rva: classification 0x2B813..0x2B821; recovery 0x199D2A..0x199D3D; recruitment 0x40BF3..0x40C02 (with troop variant building admission); bodyguard building 0x402E5..0x4030B; economy protection building 0x404F4..0x4051A.");
            }
            catch
            {
                Publication.RollbackUnpublished(transaction, () =>
                {
                    NativeSiteRegistry.Unregister(APISharedPlugin.PluginGuid, SiteName);
                    if (state != IntPtr.Zero) Marshal.FreeHGlobal(state);
                    state = IntPtr.Zero;
                    transaction = null;
                });
                throw;
            }
        }

        private delegate void Emit(Assembler assembler, ReadOnlySpan<Instruction> original, ulong back, ulong image, ulong state);
        private static ulong Address(int rva) => unchecked((ulong)(module.ToInt64() + rva));
        private static ulong StateAddress => unchecked((ulong)state.ToInt64());

        private static bool HasLiveEntry(HookHandle<X64InlineHook> handle, int rva, int length)
        {
            IntPtr entry = module + rva;
            return NativeInlineStub.JumpMatches(entry, handle.Hook.StubAddress) &&
                NativeInlineStub.PaddingMatches(entry, length);
        }

        private static void Preflight(ReadOnlySpan<byte> memory, int rva, byte[] bytes, byte[] continuation, Emit emit,
            bool allowAdjacentHook = false)
        {
            int next = rva + bytes.Length;
            if (!NativeInlineStub.SnapshotMatches(memory, rva, bytes) ||
                !NativeInlineStub.SnapshotMatches(memory, next, continuation) ||
                !NativeInlineStub.ReadLive(module, rva, bytes.Length).AsSpan().SequenceEqual(bytes))
                throw new InvalidOperationException($"AI raid admission reference or live bytes differ at RVA 0x{rva:X}.");

            // Fixes can start its horse-purchasing hook at the verified recruitment continuation.
            // The stub returns to that boundary, so an adjacent hook stays in the original path.
            byte[] liveContinuation = NativeInlineStub.ReadLive(module, next, continuation.Length);
            bool continuationMatches = allowAdjacentHook
                ? NativeInlineStub.AcceptsLiveBoundary(liveContinuation, continuation)
                : liveContinuation.AsSpan().SequenceEqual(continuation);
            if (!continuationMatches)
                throw new InvalidOperationException($"AI raid admission live continuation differs at RVA 0x{next:X}.");
            if (NativeInlineStub.ProbeDisplacement(Address(rva), bytes.Length) != bytes.Length)
                throw new InvalidOperationException($"AI raid admission backend displacement differs at RVA 0x{rva:X}.");
            Expected(rva, bytes, emit, Address(0) + NativeInlineStub.PreflightStubOffset, 0x123400000UL);
        }

        private static byte[] Expected(int rva, byte[] bytes, Emit emit, ulong stub, ulong data) =>
            NativeInlineStub.ExpectedStub(Address(rva), bytes, bytes.Length,
                (a, original, back) => emit(a, original, back, Address(0), data), stub,
                $"AI raid admission instruction boundary differs at RVA 0x{rva:X}.");

        private static void Validate(bool installed)
        {
            Verify(Classify, ClassifyRva, ClassifyBytes, GenerateClassification, installed);
            Verify(Recover, RecoverRva, RecoverBytes, GenerateRecovery, installed);
            Verify(Recruit, RecruitRva, RecruitBytes, GenerateRecruitment, installed);
            Verify(Bodyguard, BodyguardBuildingRva, GuardBuildingBytes, GenerateBodyguardBuilding, installed);
            Verify(EconomyProtection, EconomyProtectionBuildingRva, GuardBuildingBytes, GenerateEconomyProtectionBuilding, installed);
        }

        private static void Verify(HookHandle<X64InlineHook> handle, int rva, byte[] bytes, Emit emit, bool installed) =>
            NativeInlineStub.Verify(handle, Address(rva), bytes.Length, installed,
                stub => Expected(rva, bytes, emit, stub, StateAddress),
                check => $"AI raid admission {check} differs at RVA 0x{rva:X}.");

    }
}
