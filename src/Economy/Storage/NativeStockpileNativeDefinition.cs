using System;
using System.Runtime.InteropServices;
using APIShared.NativeSites;

namespace APIShared.Economy
{
    // Passive audit of the one native site whole-sector stockpile claims need beyond the shared
    // AddGood (B6100) admission. Installs nothing; the installer must still validate live bytes,
    // site ownership and the shared SE adapter before it publishes a detour.
    internal static class NativeStockpileNativeDefinition
    {
        // Separate from NativeStorageNativeRuntime.SiteName so a foreign patch at BD490 can fail
        // stockpile claims without touching the pooled Armory/Granary cohort.
        internal const string SiteName = "Economy.NativeStorage.Stockpile";
        internal const int GoodsYardType = 0xA;

        // BD490 is the carrier's arrival check for a stockpile sector:
        // int(RCX manager, EDX slot, R8D good, R9D capacity). It reads CNT[good] and the 23 other
        // counters 1..24 (any other nonzero counter -> 0; CNT[good] >= capacity -> 0; else
        // capacity - CNT[good]) and reads no alive/type/owner/AGG field. It is the only native
        // admission that ignores AGG, so a carrier that chose a sector before it was claimed
        // would deposit into a claimed sector. Answering 0 is the native "no room" result;
        // all nine callers then search again.
        internal const int ArrivalRva = 0xBD490, ArrivalLength = 99;
        internal const string ArrivalSha256 = "FF42C2B2BE088E5C6E592A9574334ECA12311EBFA78B6CE91918B7EEDF94570A";
        // NativeX64 Indirect displaces two complete, position-independent instructions:
        // MOV [RSP+8],RBX (5) and MOVSXD R11,R8D (3). No branch in the image targets
        // (0xBD490, 0xBD498) and no absolute pointer to the entry exists.
        internal const int ArrivalDisplacedLength = 8, ArrivalContinuationRva = 0xBD498;
        internal static readonly byte[] ArrivalBytes = Convert.FromBase64String(
            "SIlcJAhNY9hMjYGAAQAATGPSSWnCywAAAElp0iwDAABJA8OLnIF8AQAAuAEAAABMA8JBgzgAdAVJO8N1Ekj/wEmDwARIg/gZfOhBO9l8CDPASItcJAjDRCvLSItcJAhBi8HD");
        // The nine direct CALL rel32 sites (worker carrier paths). Observed, never written.
        internal static readonly int[] ArrivalCallerRvas = {
            0x12C9C5, 0x1324BB, 0x132E09, 0x133898, 0x134A01, 0x13595F, 0x13823B, 0x13A4DA, 0x14DFD7 };
        internal const int CallLength = 5;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ArrivalCall(IntPtr manager, int slot, int good, int capacity);

        // Load-image gate: exact entry bytes, whole-function identity and every caller still a
        // CALL rel32 to the entry. Diagnostics name the changed RVA.
        internal static void ValidatePristine(ReadOnlySpan<byte> memory)
        {
            if (ArrivalRva > memory.Length - ArrivalLength || !memory.Slice(ArrivalRva, ArrivalLength).SequenceEqual(ArrivalBytes))
                throw new InvalidOperationException("Native stockpile pristine bytes differ at RVA 0x" + ArrivalRva.ToString("X") + ".");
            if (!string.Equals(Sha256Hex.Of(memory.Slice(ArrivalRva, ArrivalLength).ToArray()), ArrivalSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Native stockpile function differs at RVA 0x" + ArrivalRva.ToString("X") + ".");
            foreach (int caller in ArrivalCallerRvas)
            {
                if (caller < 0 || caller > memory.Length - CallLength || memory[caller] != 0xE8 ||
                    caller + CallLength + BitConverter.ToInt32(memory.Slice(caller + 1, 4).ToArray(), 0) != ArrivalRva)
                    throw new InvalidOperationException("Native stockpile caller differs at RVA 0x" + caller.ToString("X") + ".");
            }
        }

        internal static NativeSiteSpan[] Spans()
        {
            var spans = new NativeSiteSpan[2 + ArrivalCallerRvas.Length];
            spans[0] = new NativeSiteSpan(ArrivalRva, ArrivalDisplacedLength, NativeSiteMode.Exclusive);
            spans[1] = new NativeSiteSpan(ArrivalContinuationRva, ArrivalLength - ArrivalDisplacedLength, NativeSiteMode.Observe);
            for (int i = 0; i < ArrivalCallerRvas.Length; i++)
                spans[2 + i] = new NativeSiteSpan(ArrivalCallerRvas[i], CallLength, NativeSiteMode.Observe);
            return spans;
        }

        // Pure arrival decision for the detour: the original runs first and its result is kept
        // unless the stockpile demand is active and the exact sector (slot and GlobalId) is
        // claimed. A zero native answer is never raised.
        internal static int FilterArrival(int native, bool active, bool claimed) =>
            native == 0 || !active || !claimed ? native : 0;
    }
}
