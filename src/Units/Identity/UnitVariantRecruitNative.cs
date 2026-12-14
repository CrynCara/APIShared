using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.Backends.NativeX64;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.API.LowLevel;

namespace APIShared.Units
{
    // Audited recruitment entries (build 24816905). Both take an idle peasant of the player, set its pending type (unit raw +0x922)
    // and return the peasant's unit ID (0 = refused, reason in units+0x650: 1 gold, 2 goods with the good in +0x654, 3 no peasant).
    // The fifth argument only checks (no peasant is taken) and is passed through untouched.
    //   0x1819D0 (units, type, building, player, checkOnly): gold-only types (5, 29, 30, 37, 70+). The price is computed in the
    //            function (the Script Extender's context hook 0x181B6E replaces it), checked at 0x181B75 and taken at 0x181DDB;
    //            the building argument is stored as the recruit's target building (raw +0x990, 0x181DD0), which the unit
    //            update follows (0x183EDA, entrance 0x189756). Human recruitment (0xD5xxx) and mods call it as well.
    //   0x190CA0 (units, type, unused, player, checkOnly): European types 22..28. Gold table 0x311CF0, goods rows 0x3219F0,
    //            check 0x190D30, gold taken at 0x190F96, goods by 0xB7D80. No building is stored: the carrier walks to its barracks
    //            parade place, which UnitVariantRecruitSpawnNative (0xBED20) answers with the variant building for marked units.
    // AI callers: 0x40740 (0x40C13, 0x40C7E), bodyguards 0x40230 (0x40341, 0x40362), economy protection 0x40430 (0x4054B,
    // 0x40552), engineers 0x2EAC0 and 0x40620. Only AI players whose lord file names a variant of the requested carrier are
    // touched (UnitVariantLordFiles); every
    // other call goes straight to the Original. The Script Extender hooks only inside the functions (0x181B6E, 0x181CE0, 0x190EBB);
    // both entries are claimed exclusively and checked for foreign patches before installation.
    internal static class UnitVariantRecruitNative
    {
        internal const string SiteGroup = "Units.VariantAiRecruitment";
        internal const int GoldRva = 0x1819D0, EuropeanRva = 0x190CA0, Displaced = 10;
        // The backend displaces whole instructions until 6 bytes: at 0x190CA0 that is mov [rsp+10],edx / push rbx / push rbp
        // (6 bytes, seen in the game). The 10-byte span stays claimed exclusively, only the validation uses the real length.
        internal const int EuropeanDisplaced = 6;
        // mov [rsp+8],rbx; mov [rsp+10h],rbp | mov [rsp+18h],rsi; push rdi; push r12..r15; sub rsp,30h
        internal static readonly byte[] GoldEntry = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x6C,0x24,0x10,
            0x48,0x89,0x74,0x24,0x18,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57,0x48,0x83,0xEC,0x30 };
        // mov [rsp+10h],edx; push rbx; push rbp; push r12; push r13 | push r14; push r15; sub rsp,38h
        internal static readonly byte[] EuropeanEntry = { 0x89,0x54,0x24,0x10,0x53,0x55,0x41,0x54,0x41,0x55,
            0x41,0x56,0x41,0x57,0x48,0x83,0xEC,0x38 };
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int RecruitCall(IntPtr units, int type, int building, int player, int checkOnly);
        internal static readonly NativeDetourBackend Backend = new NativeDetourBackend(
            new NativeDetourOptions { AllowedSchemes = DetourScheme.Indirect, FollowJumps = false });
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static DetourHandle<RecruitCall> goldHook, europeanHook;
        private static HookTransaction transaction;
        private static ManualLogSource log;
        internal static bool IsReady => Publication.IsReady;

        internal static NativeSiteSpan[] Spans() => new[]
        {
            new NativeSiteSpan(GoldRva, Displaced, NativeSiteMode.Exclusive),
            new NativeSiteSpan(GoldRva + Displaced, GoldEntry.Length - Displaced, NativeSiteMode.Observe),
            new NativeSiteSpan(EuropeanRva, Displaced, NativeSiteMode.Exclusive),
            new NativeSiteSpan(EuropeanRva + Displaced, EuropeanEntry.Length - Displaced, NativeSiteMode.Observe)
        };

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Publication.ThrowIfUnavailable(); if (Publication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AI variant recruitment needs the audited native image.");
            UnitVariantRecruitment.Configure(context.ModuleHandle.ToInt64(), logger);
            if (context.Memory.Length < UnitVariantRecruitment.EuropeanGoodsRva + 7 * 16) throw new InvalidOperationException("Goods rows outside image.");
            IntPtr gold = context.ModuleHandle + GoldRva, european = context.ModuleHandle + EuropeanRva;
            Verify(context, GoldRva, GoldEntry); Verify(context, EuropeanRva, EuropeanEntry);
            NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)gold.ToInt64()), GoldEntry.Length, "AI variant recruitment (gold)", SiteGroup);
            NativeForeignPatchGuard.RequireUnpatched(unchecked((ulong)european.ToInt64()), EuropeanEntry.Length, "AI variant recruitment (European)", SiteGroup);
            NativeIndirectEntry.VerifyBytes(gold, GoldEntry);
            NativeIndirectEntry.VerifyBytes(european, EuropeanEntry);
            var sites = ApiSharedRuntime.ProcessInstance.NativeOwnership;
            ApiSharedNativeSites.Claim(sites, SiteGroup, Spans(), reason => new InvalidOperationException(reason));
            var goldCandidate = new DetourHandle<RecruitCall>(); var europeanCandidate = new DetourHandle<RecruitCall>();
            HookTransaction pending = null;
            try
            {
                pending = new HookTransaction(context.Region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                    new HookTransactionOptions { FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true,
                        InstallOnCommit = false, Backend = NativeStartupPatchWindow.Backend(Backend) });
                pending.AddDetour(goldCandidate, HookTarget.FromAddress(unchecked((ulong)gold.ToInt64())), (RecruitCall)RecruitGold);
                pending.AddDetour(europeanCandidate, HookTarget.FromAddress(unchecked((ulong)european.ToInt64())), (RecruitCall)RecruitEuropean);
                CommitResult result = pending.Commit();
                if (!result.IsCompleteSuccess || !goldCandidate.Success || !europeanCandidate.Success)
                    throw new InvalidOperationException("AI variant recruitment hook preparation failed.");
                NativeIndirectEntry.Validate(goldCandidate.Hook, gold, GoldEntry, false);
                NativeIndirectEntry.Validate(europeanCandidate.Hook, european, EuropeanEntry, EuropeanDisplaced, false);
                Volatile.Write(ref goldHook, goldCandidate); Volatile.Write(ref europeanHook, europeanCandidate); transaction = pending;
                NativeHookPublication.Enable(pending, result, Publication, typeof(UnitVariantRecruitNative), () =>
                {
                    NativeIndirectEntry.Validate(goldCandidate.Hook, gold, GoldEntry);
                    NativeIndirectEntry.Validate(europeanCandidate.Hook, european, EuropeanEntry, EuropeanDisplaced, true);
                });
                NativeApiLog.Info(log, "AI variant recruitment hooks installed: rva=0x1819D0, 0x190CA0; Indirect/10; process lifetime.");
            }
            catch
            {
                Publication.RollbackUnpublished(pending, () => {
                    ApiSharedNativeSites.Release(sites, SiteGroup);
                    goldHook = null; europeanHook = null; transaction = null;
                });
                throw;
            }
        }

        private static void Verify(CrusaderLibraryLoadContext context, int rva, byte[] entry)
        {
            if (context.Memory.Length < rva + entry.Length) throw new InvalidOperationException("Recruitment entry outside image.");
            for (int i = 0; i < entry.Length; i++)
                if (context.Memory[rva + i] != entry[i]) throw new InvalidOperationException("Recruitment entry reference bytes differ.");
        }

        private static int RecruitGold(IntPtr units, int type, int building, int player, int checkOnly) =>
            Invoke(false, Volatile.Read(ref goldHook).Original, units, type, building, player, checkOnly);

        private static int RecruitEuropean(IntPtr units, int type, int building, int player, int checkOnly) =>
            Invoke(true, Volatile.Read(ref europeanHook).Original, units, type, building, player, checkOnly);

        private static int Invoke(bool european, RecruitCall original, IntPtr units, int type, int building, int player, int checkOnly)
        {
            UnitVariantRecruitment.Plan plan = null;
            if (checkOnly == 0 && Publication.IsReady)
            {
                try { plan = UnitVariantRecruitment.Prepare(player, type); }
                catch (Exception error)
                {
                    plan = null;
                    RuntimeHealth.Failure(log, "unit-variants/ai-recruitment-hook", false, "AI variant recruitment decision failed: " + error.Message);
                }
            }
            if (plan == null) return original(units, type, building, player, checkOnly);
            bool called = false; int id = 0;
            try
            {
                return UnitVariantRecruitment.Run(plan, european, units, type, building, player,
                    (u, t, b, p, c) => { called = true; return id = original(u, t, b, p, c); });
            }
            catch (Exception error)
            {
                // Never let an exception reach native code, and never recruit twice.
                RuntimeHealth.Failure(log, "unit-variants/ai-recruitment-hook", false, "AI variant recruitment failed: " + error.Message);
                return called ? id : original(units, type, building, player, checkOnly);
            }
        }
    }
}
