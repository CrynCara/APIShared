using System;
using System.Threading;
using APIShared.Events;
using APIShared.Networking;
using APIShared.Units.AiMilitary.Native;
using SHCDESE.Interop.Enums;

namespace APIShared.Units.AiMilitary
{
    /// <summary>What the native melee approach search established for one building order.</summary>
    public enum MeleeAttackPointResult
    {
        /// <summary>The search was absent, ambiguous, or could not be matched to the order.</summary>
        Unknown,
        /// <summary>The matched search did not supply a usable first melee approach.</summary>
        NoAttackPoint,
        /// <summary>The matched search supplied a usable first melee approach.</summary>
        AttackPoint
    }

    /// <summary>Immutable result of an actually executed native group building order.</summary>
    public sealed class MeleeAttackPointObservation
    {
        internal MeleeAttackPointObservation(long invocation, long session, TribeAICommand command,
            int tribe, uint tribeGlobal, int building, uint buildingGlobal, MeleeAttackPointResult result,
            NativeChoreExecution? chore)
        {
            InvocationId = invocation; SessionId = session; Command = command; TribeId = tribe;
            TribeGlobalId = tribeGlobal; BuildingId = building; BuildingGlobalId = buildingGlobal;
            Result = result; ChoreSender = chore?.Sender; ChoreCommandId = chore?.CommandId;
            ChoreScheduledTick = chore?.ScheduledTick;
        }

        /// <summary>Process-local invocation ID. Recursively executed orders have distinct IDs.</summary>
        public long InvocationId { get; }
        /// <summary>Process-local mission identity.</summary>
        public long SessionId { get; }
        /// <summary>Command passed to the native original, after Script Extender Pre processing.</summary>
        public TribeAICommand Command { get; }
        /// <summary>One-based group ID.</summary>
        public int TribeId { get; }
        /// <summary>Group identity captured before native execution. Zero means unavailable.</summary>
        public uint TribeGlobalId { get; }
        /// <summary>One-based building ID passed to the native original.</summary>
        public int BuildingId { get; }
        /// <summary>Building global ID passed to the native original.</summary>
        public uint BuildingGlobalId { get; }
        /// <summary>Melee approach result. This does not report route assignment or damage.</summary>
        public MeleeAttackPointResult Result { get; }
        /// <summary>Sender of the current native Chore 36, if present at entry and exit.
        /// This does not establish who issued the observed order or why.</summary>
        public int? ChoreSender { get; }
        /// <summary>Native command ID of the verified current Chore 36, when available.</summary>
        public int? ChoreCommandId { get; }
        /// <summary>Scheduled tick of the verified current Chore 36, when available.</summary>
        public int? ChoreScheduledTick { get; }
    }

    /// <summary>Single observation owner for the audited melee building approach decision.</summary>
    /// <remarks>Register during LibraryLoaded startup after APIShared initializes. Registrations last for
    /// the process and are ordered by owner and registration ID. Both the demand predicate and the
    /// notification run on the engine caller thread. They must be read-only and must not issue commands,
    /// call Unity UI, or start another engine run. Failures are isolated. No cancellation or replay.</remarks>
    public static class MeleeAttackPointEvents
    {
        private static readonly object sync = new object();
        private static Entry[] entries = Array.Empty<Entry>();

        /// <summary>Registers observation interest in actual commands for a given group ID.
        /// The process-wide native site is first installed here. False means nothing was registered.</summary>
        public static bool TryRegister(string ownerGuid, string registrationId, Func<int, bool> wantsGroup,
            Action<MeleeAttackPointObservation> observed, out string reason)
        {
            if (string.IsNullOrWhiteSpace(ownerGuid) || string.IsNullOrWhiteSpace(registrationId) ||
                wantsGroup == null || observed == null)
            { reason = "Owner, registration ID, demand predicate and observer are required."; return false; }
            if (!NativeStartupPatchWindow.IsOpen)
            { reason = "Melee attack observation must be registered in the native startup window."; return false; }

            lock (sync)
            {
                if (OrderedRegistrations.Contains(entries, Entry.Key, ownerGuid, registrationId))
                { reason = "Duplicate melee attack observation registration."; return false; }
                if (!MeleeAttackPointNative.TryInstall(out reason)) return false;
                Volatile.Write(ref entries, OrderedRegistrations.WithAdded(entries,
                    new Entry(ownerGuid, registrationId, wantsGroup, observed), Entry.Key));
            }
            return true;
        }

        internal static Entry[] Snapshot => Volatile.Read(ref entries);

        internal static void Report(Entry entry, string stage, Exception error)
        {
            try
            {
                Internal.RuntimeHealth.Failure(ApiSharedRuntime.ProcessInstance.Logger,
                    "melee-attack-point/" + entry.Owner + "/" + entry.Id + "/" + stage, true,
                    "Melee attack point observation failed: " + error);
            }
            catch { }
        }

        internal sealed class Entry
        {
            internal Entry(string owner, string id, Func<int, bool> wantsGroup, Action<MeleeAttackPointObservation> observed)
            { Owner = owner; Id = id; WantsGroup = wantsGroup; Observed = observed; }

            internal readonly string Owner, Id;
            internal readonly Func<int, bool> WantsGroup;
            internal readonly Action<MeleeAttackPointObservation> Observed;
            internal static readonly Func<Entry, RegistrationKey> Key = entry => new RegistrationKey(entry.Owner, entry.Id);
        }
    }
}
