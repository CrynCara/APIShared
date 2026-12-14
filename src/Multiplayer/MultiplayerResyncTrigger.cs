using System;
using System.Runtime.InteropServices;
using APIShared.Internal;
using APIShared.Networking;
using APIShared.NativeSites;
using RedBird.Core.Memory;
using World = APIShared.Multiplayer.SimulationAgreement.AdmittedResyncWorld;

namespace APIShared.Multiplayer
{
    internal static partial class MultiplayerResyncDataNativeRuntime
    {
        // Qualification builds only until live two-peer delivery and completion have
        // been verified. Ordinary builds neither claim nor write the new span.
#if API_SHARED_RESYNC_QUALIFICATION
        internal static bool TriggerEnabled => true;
#else
        internal static bool TriggerEnabled => false;
#endif
        private const int DecisionRva = 0x27D54;
        private static readonly byte[] DecisionEntry = { 0x48, 0x8B, 0x5C, 0x24, 0x30 };
        private static readonly byte[] DecisionTail = { 0x48, 0x83, 0xC4, 0x20, 0x5F, 0xC3, 0x39, 0xBB, 0x2C, 0xD0, 0x14, 0 };
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int DecisionCall(long manager);
        private static readonly DecisionCall Decide = OnDecision;
        private static IntPtr decisionRelay;
        private static byte[] decisionCode, decisionPatch;

        private static int OnDecision(long manager)
        {
            try { return TriggerEnabled && IsReady && MultiplayerResyncDataRuntime.TryArm(manager) ? 1 : 0; }
            catch { return 0; } // A failed elective check always takes the ordinary return.
        }

        internal static bool CanRequest(long manager, World world, int tick)
        {
            if (!IsHost || RepairState != 0 || !HoldsEngineMonitor || !MatchesManager(manager) ||
                world.HostPlayerId != 1 || world.LocalPlayerId != 1 || world.Peers.Count < 2 ||
                tick < 10 || tick % MultiplayerResyncDataRuntime.CheckpointInterval != 0 ||
                !MultiplayerResyncNativeRuntime.CheckDataIntegrity()) return false;
            int mask = 0;
            foreach (var slot in world.Peers.Keys)
            {
                if (slot < 1 || slot > 8) return false;
                mask |= 1 << slot;
            }
            return NativeRosterMatches(manager, mask) && ReportsAgree(new IntPtr(manager), mask, tick) &&
                NativeChoreContext.HasFreeQueueSlot(manager);
        }

        // Chore 12 uses one-based report indices. The removal exclusion vector is zero-based.
        internal static bool ReportsAgree(IntPtr address, int mask, int tick)
        {
            if (Marshal.ReadInt32(address, 0x279FA4) != 0 || Marshal.ReadInt32(address, 0xE04) != 0 ||
                Marshal.ReadInt32(address, 0xDA8) != 0) return false;
            int reference = 0;
            for (int slot = 1; slot <= 8; slot++)
            {
                if ((mask & (1 << slot)) == 0) continue;
                if (Marshal.ReadInt32(address, 0x2786A4 + (slot - 1) * 4) != 0 ||
                    Marshal.ReadInt32(address, 0x14D0E4 + slot * 4) != tick) return false;
                int value = Marshal.ReadInt32(address, 0x14D0C0 + slot * 4);
                if (value == 0 || reference != 0 && value != reference) return false;
                reference = value;
            }
            return reference != 0;
        }

        private static byte[] Jump(ulong site, ulong destination)
        {
            var bytes = EncodeCall(site, destination);
            bytes[0] = 0xE9;
            return bytes;
        }

        // 27C50 has already aligned RSP and reserved Win64 shadow space. RBX holds
        // the manager and EDI is zero. Keep the original frame for both continuations.
        internal static byte[] BuildDecisionCode(ulong stub, ulong site, ulong callback)
        {
            var bytes = new byte[] {
                0x48, 0x89, 0xD9,                     // mov rcx,rbx
                0x48, 0xB8, 0,0,0,0,0,0,0,0,         // mov rax,callback
                0xFF, 0xD0, 0x85, 0xC0, 0x75, 10,    // call rax; test eax,eax; jnz request
                0x48, 0x8B, 0x5C, 0x24, 0x30,        // replay displaced restore
                0,0,0,0,0, 0,0,0,0,0
            };
            BitConverter.GetBytes(callback).CopyTo(bytes, 5);
            Jump(stub + 24, site + 5).CopyTo(bytes, 24);
            Jump(stub + 29, site + 11).CopyTo(bytes, 29);
            return bytes;
        }

        private static void PrepareTrigger()
        {
            ulong site = Address(module + DecisionRva);
            NativeIndirectEntry.VerifyBytes(module + DecisionRva, DecisionEntry);
            NativeIndirectEntry.VerifyBytes(module + DecisionRva + 5, DecisionTail);
            decisionRelay = NativeMemoryManager.AllocateStub(site, 34);
            if (decisionRelay == IntPtr.Zero) throw new InvalidOperationException("No nearby repair decision relay.");
            decisionCode = BuildDecisionCode(Address(decisionRelay), site, Address(Marshal.GetFunctionPointerForDelegate(Decide)));
            if (!NativeMemoryManager.WriteStub(decisionRelay, decisionCode)) throw new InvalidOperationException("Repair decision relay unavailable.");
            NativeIndirectEntry.VerifyBytes(decisionRelay, decisionCode);
            decisionPatch = Jump(site, Address(decisionRelay));
        }
    }
}
