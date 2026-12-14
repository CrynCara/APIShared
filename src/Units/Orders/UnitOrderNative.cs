using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using APIShared.Internal;
using APIShared.NativeSites;
using BepInEx.Logging;
using SHCDESE.API.LowLevel;

namespace APIShared.Units
{
    // Vanilla's player troop commands are Chores: the input handler (0x8C5F0) queues 15 (clear the
    // player's command group), 16 (form a group from the selection bitfield) and 17 (move) or 36
    // (targeted order). Each Chore handler only unpacks fields and calls one executor below with the
    // Chore's source player. UnitOrders calls the same executors directly, in the same order, under
    // the engine monitor, so the result equals an executed click without a Chore round trip.
    internal static unsafe class UnitOrderNative
    {
        internal const string ReferenceHash = ApiSharedRuntime.SupportedHash;

        // Chore 15 executor (unit manager, player, mode, extra): mode 0 clears the player's group
        // marker +0x70A on all of the player's units and the group count unitManager+0x24+player*4.
        internal const int ClearGroupRva = 0x19A5D0, ClearGroupLength = 0x125;
        internal const string ClearGroupSha256 = "EF52AE5FA93EBF224CA7C8A91FA69693E709B9738F411DD847890CEF45F88390";
        // Tribe manager (tribe manager, player) -> free tribe slot reserved by +0x2A, 0 if none.
        internal const int ReserveGroupRva = 0x11D1B0, ReserveGroupLength = 0x1BD;
        internal const string ReserveGroupSha256 = "789EC58CE6B0AAC1D8DC53EF409A7DA2DB1971227B19D99ACEAD042524956B68";
        // Chore 16 executor (unit manager, player, tribe): every alive (+0x6E4 == 2), free (+0x8F8 == 0)
        // unit of the player whose bit is set at unitManager+0x74 gets +0x70A = player; then all units
        // with that marker leave their tribes and join the created tribe (+0x930).
        internal const int FormGroupRva = 0x191250, FormGroupLength = 0x25F;
        internal const string FormGroupSha256 = "15A2341D1BBE7847AA3C8EF88C4AF4BAED02AB359B6F82C3BB313A95456CA8ED";
        // Chore 17 executor (unit manager, tribe, x, y, patrol byte, flags byte): flags bit 7 sets
        // tribe+0x56C, the rest is the tribe move type; calls the tribe move order 0x11B520.
        internal const int MoveRva = 0x196100, MoveLength = 0x59;
        internal const string MoveSha256 = "6FD4C35F9826BDDDBD6AB4F21930C187958AF4474B0DF622205252F4C345612A";
        // Chore 36 executor: lea rcx, tribe manager; jmp 0x11E960 (tribe, command, arg1, arg2, arg3).
        internal const int TargetedRva = 0x199C70, TargetedLength = 12;
        internal const string TargetedSha256 = "4571CDEB173A783D199943868ACB1E94F899695ECBF80D7C2E636EC22A2947FC";
        internal const int TargetedOrderRva = 0x11E960;

        internal const int UnitManagerRva = 0x67E8400, TribeManagerRva = 0x7CC6720;
        internal const int SelectionBitfieldOffset = 0x74, SelectionBitfieldBytes = 0x4E2;
        internal const int UnitStride = 0x490, UnitStateOffset = 0x6E4, UnitTypeOffset = 0x6E6,
            UnitOwnerOffset = 0x6EE, UnitGlobalIdOffset = 0x6F0, UnitGroupPlayerOffset = 0x70A,
            UnitBusyOffset = 0x8F8, UnitTribeOffset = 0x930;
        internal const int TribeStride = 0x688, TribeUnitCountOffset = 0x5C, TribeCapacity = 0x1194;
        // Network game state of the Chore manager; Vanilla takes its single-player branches at zero.
        internal const int NetworkStateRva = 0x8574B90;
        // Ladder target list written by 0x1800DC900 (map manager 0x60AD660 + 0x1B344): 12-byte
        // entries {ground tile, wall tile, -}; wall entries first, a zero wall marks a ground fallback.
        internal const int LadderTargetsRva = 0x60C89A4, LadderTargetStride = 12;

        internal const int CommandAttackUnit = 4, CommandAttackBuilding = 9, CommandAttackWall = 0x17,
            CommandAttachLadder = 0x18;
        internal const int LaddermanType = 29;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate void ClearGroupCall(IntPtr units, int player, int mode, int extra);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate int ReserveGroupCall(IntPtr tribes, int player);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate void FormGroupCall(IntPtr units, int player, int tribe);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate int MoveCall(IntPtr units, int tribe, int x, int y, int patrol, int flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate int TargetedCall(IntPtr units, int tribe, int command, int arg1, int arg2, int arg3);

        internal sealed class Binding
        {
            internal object Engine;
            internal IntPtr Module;
            internal ClearGroupCall ClearGroup;
            internal ReserveGroupCall ReserveGroup;
            internal FormGroupCall FormGroup;
            internal MoveCall Move;
            internal TargetedCall Targeted;
            internal byte* Units => (byte*)Module + UnitManagerRva;
            internal byte* Tribes => (byte*)Module + TribeManagerRva;
        }

        private static Binding binding;
        internal static Binding Current => Volatile.Read(ref binding);

        // Every executor body the API relies on, as (RVA, length, SHA-256) of the load image.
        internal static readonly (int Rva, int Length, string Sha256, string Name)[] Bodies =
        {
            (ClearGroupRva, ClearGroupLength, ClearGroupSha256, "clear command group (Chore 15)"),
            (ReserveGroupRva, ReserveGroupLength, ReserveGroupSha256, "reserve tribe"),
            (FormGroupRva, FormGroupLength, FormGroupSha256, "form command group (Chore 16)"),
            (MoveRva, MoveLength, MoveSha256, "group move (Chore 17)"),
            (TargetedRva, TargetedLength, TargetedSha256, "targeted group order (Chore 36)")
        };

        internal static string Validate(ReadOnlySpan<byte> image)
        {
            using (var sha = SHA256.Create())
                foreach (var body in Bodies)
                {
                    if (body.Rva < 0 || body.Rva > image.Length - body.Length)
                        return body.Name + " is outside the load image.";
                    string actual = BitConverter.ToString(sha.ComputeHash(image.Slice(body.Rva, body.Length).ToArray())).Replace("-", "");
                    if (!string.Equals(actual, body.Sha256, StringComparison.OrdinalIgnoreCase))
                        return body.Name + " at 0x" + body.Rva.ToString("X") + " differs from the audited load image.";
                }
            return null;
        }

        internal static void Initialize(CrusaderLibraryLoadContext context, string hash, ManualLogSource log)
        {
            try
            {
                if (!string.Equals(hash, ReferenceHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The troop order executors are not verified for this native hash.");
                string failure = Validate(context.Memory);
                if (failure != null) throw new InvalidOperationException(failure);
                object engine = EngineMonitor.Current ?? throw new InvalidOperationException("Game engine monitor unavailable.");
                var claim = NativeSiteRegistry.Register(APISharedPlugin.PluginGuid, ApiSharedNativeSites.UnitOrders, new[]
                {
                    new NativeSiteSpan(ClearGroupRva, 1, NativeSiteMode.CallOnly),
                    new NativeSiteSpan(ReserveGroupRva, 1, NativeSiteMode.CallOnly),
                    new NativeSiteSpan(FormGroupRva, 1, NativeSiteMode.CallOnly),
                    new NativeSiteSpan(MoveRva, 1, NativeSiteMode.CallOnly),
                    new NativeSiteSpan(TargetedRva, 1, NativeSiteMode.CallOnly)
                });
                if (!claim.Succeeded) throw new InvalidOperationException(claim.Reason);
                IntPtr module = context.ModuleHandle;
                Volatile.Write(ref binding, new Binding
                {
                    Engine = engine,
                    Module = module,
                    ClearGroup = Marshal.GetDelegateForFunctionPointer<ClearGroupCall>(IntPtr.Add(module, ClearGroupRva)),
                    ReserveGroup = Marshal.GetDelegateForFunctionPointer<ReserveGroupCall>(IntPtr.Add(module, ReserveGroupRva)),
                    FormGroup = Marshal.GetDelegateForFunctionPointer<FormGroupCall>(IntPtr.Add(module, FormGroupRva)),
                    Move = Marshal.GetDelegateForFunctionPointer<MoveCall>(IntPtr.Add(module, MoveRva)),
                    Targeted = Marshal.GetDelegateForFunctionPointer<TargetedCall>(IntPtr.Add(module, TargetedRva))
                });
                NativeApiLog.Info(log, "Unit orders bound to the Chore 15/16/17/36 executors by reference RVA.");
            }
            catch (Exception exception)
            {
                NativeApiLog.Error(log, "Unit orders unavailable: " + exception.Message);
            }
        }
    }
}
