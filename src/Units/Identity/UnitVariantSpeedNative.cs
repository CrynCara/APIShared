using System;
using System.Runtime.InteropServices;
using System.Threading;
using APIShared.Internal;
using BepInEx.Logging;
using RedBird.Abstractions.Hooks;
using RedBird.Abstractions.Hooks.Transaction;
using RedBird.Backends.NativeX64;
using RedBird.X64.Hooks.Transaction;
using SHCDESE.API;
using SHCDESE.API.LowLevel;
using SHCDESE.Interop;

namespace APIShared.Units
{
    // Audited 0x19B260 (manager, unitId, flag): called only from the unit update 0x182B00 (0x184405, 0x18452A, 0x18497A) when a
    // unit enters a tile; it writes the effective step r_CurrentSpeed2 (raw+0x9A2) = r_CurrentSpeed + height + terrain. Callers
    // ignore its return value. After the Original, a marked variant with its own Speed gets the difference to its carrier's
    // table step (0x3230C0, UInt32[90], low 16 bits) added, minimum 1. The step duration (0x184203, 0x184571) and the
    // interpolation (0x180590) read 0x9A2 afterwards.
    internal static unsafe class UnitVariantSpeedNative
    {
        internal const int Rva = 0x19B260, SpeedTableRva = 0x3230C0;
        internal static readonly byte[] Entry = { 0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c,0x24,0x10,
            0x48,0x89,0x74,0x24,0x18,0x57,0x41,0x56,0x41,0x57,0x48,0x83,0xec,0x20 };
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void TileSpeed(IntPtr manager, int unitId, byte flag);
        internal static readonly NativeDetourBackend Backend = new NativeDetourBackend(
            new NativeDetourOptions { AllowedSchemes = DetourScheme.Indirect, FollowJumps = false });
        private static readonly NativeHookPublicationState Publication = new NativeHookPublicationState();
        private static DetourHandle<TileSpeed> hook;
        private static HookTransaction transaction;
        private static long module;
        internal static volatile bool AnySpeed;
        internal static long Applied;
        internal static bool IsReady => Publication.IsReady;
        private static ManualLogSource log;

        internal static void Install(CrusaderLibraryLoadContext context, string hash, ManualLogSource logger)
        {
            log = logger;
            Publication.ThrowIfUnavailable(); if (Publication.IsReady) return;
            if (!string.Equals(hash, ApiSharedRuntime.SupportedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Variant speed needs the audited native image.");
            if (Marshal.OffsetOf(typeof(GameUnit), nameof(GameUnit.r_CurrentSpeed2)).ToInt32() != 0x346 ||
                typeof(GameUnit).GetField(nameof(GameUnit.r_CurrentSpeed2))?.FieldType != typeof(ushort))
                throw new InvalidOperationException("The effective speed field layout differs.");
            IntPtr target = context.ModuleHandle + Rva;
            if (context.Memory.Length < SpeedTableRva + 90 * 4) throw new InvalidOperationException("Speed table outside image.");
            for (int i = 0; i < Entry.Length; i++)
                if (context.Memory[Rva + i] != Entry[i]) throw new InvalidOperationException("Tile speed reference bytes differ.");
            NativeSites.NativeIndirectEntry.VerifyBytes(target, Entry);
            ApiSharedNativeSites.Claim(ApiSharedRuntime.ProcessInstance.NativeOwnership, ApiSharedNativeSites.VariantSpeed,
                ApiSharedNativeSites.VariantSpeedSpans(), reason => new InvalidOperationException(reason));
            var candidate = new DetourHandle<TileSpeed>(); HookTransaction pending = null;
            try
            {
                pending = new HookTransaction(context.Region, SHCDESE.BepInEx.Bootstrap.Plugin.Instance.LoggerFactory,
                    new HookTransactionOptions { FailureMode = TransactionFailureMode.RollbackAndThrow, OwnsHooks = true,
                        InstallOnCommit = false, Backend = NativeStartupPatchWindow.Backend(Backend) });
                pending.AddDetour(candidate, HookTarget.FromAddress(unchecked((ulong)target.ToInt64())), (TileSpeed)Invoke);
                CommitResult result = pending.Commit();
                if (!result.IsCompleteSuccess || !candidate.Success) throw new InvalidOperationException("Variant speed hook preparation failed.");
                module = context.ModuleHandle.ToInt64(); Volatile.Write(ref hook, candidate); transaction = pending;
                NativeHookPublication.Enable(pending, result, Publication, typeof(UnitVariantSpeedNative),
                    () => NativeSites.NativeIndirectEntry.Validate(candidate.Hook, target, Entry));
                NativeApiLog.Info(log, "Variant speed hook installed: rva=0x19B260; Indirect/10; process lifetime.");
            }
            catch
            {
                Publication.RollbackUnpublished(pending, () => {
                    ApiSharedNativeSites.Release(ApiSharedRuntime.ProcessInstance.NativeOwnership, ApiSharedNativeSites.VariantSpeed);
                    hook = null; transaction = null;
                });
                throw;
            }
        }

        internal static int CarrierSpeed(int type) =>
            module == 0 || type < 0 || type >= 90 ? 0 : *(int*)(module + SpeedTableRva + type * 4) & 0xFFFF;

        internal static ushort EffectiveDelay(int unitId, uint globalId, ushort delay)
        {
            if (!AnySpeed || !IsReady || !UnitIdentityRuntime.Instance.TryGetLiveAny(unitId, globalId, out var identity) ||
                identity.IsPendingRecruitment) return delay;
            int? wanted = UnitVariantValuesRuntime.SpeedOf(identity.OwnerGuid, identity.VariantId);
            return wanted.HasValue
                ? (ushort)Math.Max(1, Math.Min(ushort.MaxValue, delay + wanted.Value - CarrierSpeed(identity.NativeType)))
                : delay;
        }

        private static void Invoke(IntPtr manager, int unitId, byte flag)
        {
            var original = Volatile.Read(ref hook).Original;
            if (!AnySpeed || !IsReady || manager.ToInt64() != module + UnitVariantRangeNative.ManagerRva ||
                !UnitAccess.TryGetById(unitId, out GameUnit* unit, out _))
            { original(manager, unitId, flag); return; }

            ushort previous = unit->r_CurrentSpeed;
            ushort effective = EffectiveDelay(unitId, unit->r_GlobalId, previous);
            if (previous == effective) { original(manager, unitId, flag); return; }
            uint globalId = unit->r_GlobalId;
            unit->r_CurrentSpeed = effective;
            try
            {
                // The original applies the march cap and then terrain to this input.
                original(manager, unitId, flag);
                Interlocked.Increment(ref Applied);
            }
            finally
            {
                if (unit->r_GlobalId == globalId && unit->r_CurrentSpeed == effective)
                    unit->r_CurrentSpeed = previous;
            }
        }
    }
}
