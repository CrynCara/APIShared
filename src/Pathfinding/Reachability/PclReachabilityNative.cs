using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using RedBird.Backends.NativeX64;
using SHCDESE.API.LowLevel;

namespace APIShared.Pathfinding
{
    internal static class PclReachabilityNative
    {
        internal const string Site = "Pathfinding.PclReachability";
        internal const int Rva = 0xE2610, DisplacedLength = 6;
        private const string AuditedHash = "FBCB93195FC7EFCA9BDAC5204852EFDD76F9818F59A6711750D77C9CEF2831E2";
        // First three pushes are displaced. Include the fourth push, LEA RBP and SUB RSP
        // in the observed window so the verified trampoline continues into the same frame.
        internal static readonly byte[] Entry = {
            0x40, 0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x48, 0x8D, 0xAC, 0x24,
            0x78, 0xF7, 0xFF, 0xFF, 0x48, 0x81, 0xEC, 0x88, 0x09, 0x00, 0x00
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int NativeCall(IntPtr manager, int player, int first, int second, int mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int AttributedCall(IntPtr manager, ulong playerAndReturnLow, ulong firstAndReturnHigh, ulong secondAndActor, int mode);

        private static readonly NativeCall Callback = InvokeUnattributed;
        private static readonly AttributedCall Attributed = Invoke;
        private static readonly StartupDemandEntry<NativeCall> Owner = new StartupDemandEntry<NativeCall>(
            Site, AuditedHash, Rva, DisplacedLength, Entry, Callback,
            demand => new PclQueryBridge(Attributed, demand, module + GroundPortalMixedNative.UnitQueryReturn));
        private static readonly object DemandSync = new object();
        private static bool brokerDemand, groundDemand, mixedDemand;
        private static ManualLogSource log;
        private static ulong module;
        private static uint imageLength;

        // A witness includes the CALL to this entry and the exact first boolean use of its return.
        // Returning to an address alone does not qualify a changed caller.
        private static readonly byte[] DispatchD632 = NativeInlineStub.Hex("E8DE4F050085C00F843E190000");
        private static readonly byte[] DispatchD71D = NativeInlineStub.Hex("E8F34E050085C07548");
        private static readonly byte[] DispatchDA4D = NativeInlineStub.Hex("E8C34B050085C00F8423150000");
        private static readonly byte[] DispatchE460 = NativeInlineStub.Hex("E8B0410500488D3D4909FD0385C00F84200B0000");
        private static readonly byte[] DispatchE549 = NativeInlineStub.Hex("E8C740050085C07548");
        private static readonly byte[] DispatchE872 = NativeInlineStub.Hex("E89E3D0500488D3D3705FD0385C00F850E070000");
        private static readonly byte[] DispatchE8EF = NativeInlineStub.Hex("E8213D050085C00F8581060000");
        private static readonly byte[] DispatchF1C4 = NativeInlineStub.Hex("E84C34050085C0488D3DE3FBFC03B8010000000F45D8");
        // Dispatcher-callee sites. The witness ends at the instruction that turns EAX into the flag.
        // 195E30 is the direct cursor move stager; its only callers are the four CALLs at 8F7BA, 8FD3C,
        // 8FDC6 and 8FE54 inside 8C5F0. EDI = (EAX != 0) selects the order's acknowledgment feedback.
        private static readonly byte[] Callee195F4B = NativeInlineStub.Hex("E8C5C6F4FF33FF488D0DAC24650685C0B8010000000F45F8");

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            if (!Owner.Initialize(context, hash)) return;
            module = unchecked((ulong)context.ModuleHandle.ToInt64());
            imageLength = (uint)context.Memory.Length;
        }

        internal static NativeSiteSpan[] Spans() => Owner.Spans();
        internal static void EnsureInstalled() => Owner.EnsureInstalled();
        internal static bool IsReady => Owner.IsReady;
        internal static void VerifyGroundInstallTarget() => Owner.VerifyInstallTarget();
        internal static void EnsureInstalledForGroundPortal() => Owner.EnsureInstalledUnderEngineMonitor();
        internal static void SetDemand(bool enabled) => SetDemand(ref brokerDemand, enabled);
        internal static void SetGroundDemand(bool enabled) => SetDemand(ref groundDemand, enabled);
        internal static void SetMixedDemand(bool enabled) => SetDemand(ref mixedDemand, enabled);

        private static byte NativeDemand => mixedDemand ? (byte)2 : brokerDemand || groundDemand ? (byte)1 : (byte)0;

        private static void SetDemand(ref bool ownerDemand, bool enabled)
        {
            lock (DemandSync)
            {
                byte previous = NativeDemand;
                ownerDemand = enabled;
                byte next = NativeDemand;
                if (previous != next) Owner.SetDemand(next);
            }
        }

        internal static NativeDetour<NativeCall> PrepareHook(IntPtr target, NativeCall callback, PclQueryBridge bridge)
            => StartupDemandEntry<NativeCall>.PrepareHook(Site, target, callback, bridge);

        internal static int CallOriginal(IntPtr manager, int player, int first, int second, int mode)
        {
            if (!Owner.IsReady) throw new InvalidOperationException("PCL reachability has no validated Vanilla trampoline.");
            return Owner.Original(manager, player, first, second, mode);
        }

        // Only the installed effective GateRouting callback uses this route. It owns the
        // replaced CALL and runs one query before handing its result to the cursor policy.
        internal static bool TryInvokePublishedGateCursor(IntPtr manager, int player, int first, int second, int mode, out int result)
        {
            result = 0;
            if (!Owner.IsReady) return false;
            result = PclReachabilityBroker.Dispatch(manager, player, first, second, mode, -1,
                Owner.Original, publishedGateCursor: true);
            return true;
        }

        internal static bool IsDispatcherBoolean(int returnRva) => !DispatcherWitness(returnRva).IsEmpty;

        internal static ReadOnlySpan<byte> DispatcherWitness(int returnRva)
        {
            // All eight direct E2610 calls in the audited 8C5F0 input dispatcher use TEST EAX,EAX.
            // 8F1C4 is absent when GateRouting replaces its CALL. A managed return never inherits it.
            switch (returnRva)
            {
                case 0x8D632:
                    return DispatchD632;
                case 0x8D71D:
                    return DispatchD71D;
                case 0x8DA4D:
                    return DispatchDA4D;
                case 0x8E460:
                    return DispatchE460;
                case 0x8E549:
                    return DispatchE549;
                case 0x8E872:
                    return DispatchE872;
                case 0x8E8EF:
                    return DispatchE8EF;
                case 0x8F1C4:
                    return DispatchF1C4;
                default:
                    return default;
            }
        }

        internal static bool IsDispatcherCalleeBoolean(int returnRva) => !DispatcherCalleeWitness(returnRva).IsEmpty;

        internal static ReadOnlySpan<byte> DispatcherCalleeWitness(int returnRva)
        {
            // Admit a site only with its CALL, result consumer and invocation context audited
            // (UpdateToNewDLL.md, path-component reachability broker). Keep these out of DispatcherWitness.
            switch (returnRva)
            {
                case 0x195F4B:
                    return Callee195F4B;
                default:
                    return default;
            }
        }

        internal static ulong UnpackReturnAddress(ulong playerAndReturnLow, ulong firstAndReturnHigh)
            => (playerAndReturnLow >> 32) | (firstAndReturnHigh & 0xFFFFFFFF00000000UL);

        internal static unsafe int ClassifyReturnAddress(ulong imageBase, uint length, ulong returnAddress)
        {
            ulong offset = unchecked(returnAddress - imageBase);
            if (offset >= length) return -1;
            int rva = (int)offset;
            ReadOnlySpan<byte> expected = DispatcherWitness(rva);
            if (expected.IsEmpty) expected = DispatcherCalleeWitness(rva);
            if (expected.IsEmpty) return rva;
            return MatchesWindow(imageBase, length, offset - 5, expected) ? rva : -1;
        }

        internal static bool VerifyGateContinuation(ulong imageBase, uint length)
            => MatchesWindow(imageBase, length, 0x8F1CD, DispatchF1C4.AsSpan(14));

        internal static bool VerifyLiveGateContinuation() => VerifyGateContinuation(module, imageLength);

        private static unsafe bool MatchesWindow(ulong imageBase, uint length, ulong start, ReadOnlySpan<byte> expected)
        {
            if (start + (uint)expected.Length > length) return false;
            var live = new ReadOnlySpan<byte>((void*)(imageBase + start), expected.Length);
            return live.SequenceEqual(expected);
        }

        private static int Invoke(IntPtr manager, ulong playerAndReturnLow, ulong firstAndReturnHigh, ulong secondAndActor, int mode)
        {
            ulong returnAddress = UnpackReturnAddress(playerAndReturnLow, firstAndReturnHigh);
            int returnRva = ClassifyReturnAddress(module, imageLength, returnAddress);
            return PclReachabilityBroker.Dispatch(manager, unchecked((int)playerAndReturnLow), unchecked((int)firstAndReturnHigh),
                unchecked((int)secondAndActor), mode, returnRva, Owner.Original,
                actor: unchecked((int)(secondAndActor >> 32)));
        }

        private static int InvokeUnattributed(IntPtr manager, int player, int first, int second, int mode)
            => PclReachabilityBroker.Dispatch(manager, player, first, second, mode, -1, Owner.Original);

        internal static void ReportFailure(PclReachabilityRegistration registration, Exception error)
            => NativeApiLog.Error(log, $"PCL callback {registration.Key.Owner}/{registration.Key.Id} failed: " +
                (error == null ? "the boolean result must be zero or one." : error.GetType().FullName));
    }
}
