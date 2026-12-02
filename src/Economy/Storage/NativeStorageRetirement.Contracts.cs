using System;
using System.Collections.Generic;
using APIShared.Goods;
using APIShared.Savegames;

namespace APIShared.Economy
{
    public sealed partial class NativeStorageClient
    {
        /// <summary>Declares this owner's saved good for retirement during initialized Unity startup,
        /// before any world. Unlike registering an active good, this installs no capacity hooks or tick.
        /// The printable ASCII good ID must be 1–64 characters. An active registration for the same
        /// full owner/good identity conflicts. The declaration and persistence source have process lifetime.</summary>
        /// <remarks>This is an opt-in storage operation, not native/private-ledger save certification.
        /// Request critical-save enrollment first when the remaining world requires that cohort.</remarks>
        public bool TryRegisterRetirement(string goodId, out NativeStorageRetirement retirement, out string reason) =>
            NativeStorageRuntime.Instance.TryRegisterRetirement(owner, goodId, out retirement, out reason);
    }

    /// <summary>Process-lived capability for one owner's exact saved good; it never grants access to
    /// another owner's stock or registers a placeholder active good.</summary>
    public sealed class NativeStorageRetirement
    {
        internal readonly NativeStorageRuntime Runtime;
        internal readonly CustomGoodId Good;
        internal NativeStorageRetirement(NativeStorageRuntime runtime, CustomGoodId good)
        { Runtime = runtime; Good = good; }
        /// <summary>Exact, case-sensitive plugin owner GUID.</summary>
        public string OwnerGuid => Good.OwnerGuid;
        /// <summary>Owner-local saved good identity.</summary>
        public string GoodId => Good.LocalId;
        /// <summary>Under the actual engine monitor in a confirmed single-player/editor world, prepares
        /// an immutable owner-only drain from the exact completed readable load. No stock changes occur.
        /// Target cargo, stale/reused buildings, pending imports, capture, frozen saves, passive/unknown
        /// records and missing protected-cohort certification refuse with reason. Abandoning a plan is inert.</summary>
        public bool TryPrepare(out NativeStorageRetirementPlan plan, out string reason) =>
            Runtime.TryPrepareRetirement(this, out plan, out reason);
        /// <summary>Revalidates that exact plan and atomically publishes only its prebuilt storage/ledger
        /// replacement. The caller still holds the actual engine monitor. Exact immediate retries return
        /// AlreadyApplied; a later state/source/world change refuses without maintenance or partial effects.</summary>
        /// <remarks>No native goods/gold, consumer callback or private ledger is changed. Consumers own
        /// their private replacement, cancellation policy and complete save integration. Saved catalog,
        /// cargo and replay watermarks remain; ordinary bounded terminal receipt eviction can occur.</remarks>
        public bool TryCommit(NativeStorageRetirementPlan plan, out GoodsTransactionStatus status, out string reason) =>
            Runtime.TryCommitRetirement(this, plan, out status, out reason);

        /// <summary>Stages a detached private state from this owner's exact protected archive pair.</summary>
        /// <remarks>Call synchronously on the delivering Prepared thread using the exact receiver and
        /// joined participant. Supply the 32-byte companion fingerprint saved with a complete decoded
        /// state. The original storage record must contain the cataloged target with no physical stock
        /// or outstanding cargo. Staging is independent of participant order. The returned token is
        /// inert until the complete matching archive load finishes and publication succeeds.</remarks>
        public bool TryPreparePrivateRestore<TState>(CriticalSaveParticipant participant, VersionedSaveLoad load,
            byte[] expectedNativeStorageFingerprint, TState state, out NativeStoragePrivateRestore<TState> restore,
            out string reason) where TState : class =>
            Runtime.TryStagePrivateRestore(this, participant, load, expectedNativeStorageFingerprint, state, out restore, out reason);
    }

    /// <summary>One prepared private state for a specific retirement handle and archive generation.</summary>
    /// <remarks>Abandon an unselected token by dropping it. The token retains its own managed state
    /// and carries no native world reference or authority for a later generation.</remarks>
    public sealed class NativeStoragePrivateRestore<TState> where TState : class
    {
        internal readonly NativeStorageRetirement Handle;
        internal readonly TState State;
        internal readonly VersionedSavePreparedOrigin ConsumerOrigin;
        internal readonly VersionedSavePreparedSource NativeSource;
        internal readonly byte[] NativeRecordDigest;
        internal readonly long SessionId;
        internal readonly NativeStorageRuntime.PrivateArmoryRestoreClaims ArmoryClaims;

        internal NativeStoragePrivateRestore(NativeStorageRetirement handle, TState state,
            VersionedSavePreparedOrigin consumerOrigin, VersionedSavePreparedSource nativeSource,
            byte[] nativeRecordDigest, long sessionId, NativeStorageRuntime.PrivateArmoryRestoreClaims armoryClaims)
        {
            Handle = handle; State = state; ConsumerOrigin = consumerOrigin; NativeSource = nativeSource;
            NativeRecordDigest = nativeRecordDigest; SessionId = sessionId; ArmoryClaims = armoryClaims;
        }

        /// <summary>Selects this exact state for its current completed single-player or editor archive.</summary>
        /// <remarks>The caller holds the actual engine monitor. Only one token per retirement handle
        /// can publish in this generation. A current retry returns AlreadyApplied after the same idle
        /// source checks. Frozen saves, stale or competing tokens, and remaining shared stock refuse.
        /// Publication runs no consumer callbacks and makes no stock or archive changes.</remarks>
        public bool TryPublish(out GoodsTransactionStatus status, out string reason) =>
            Handle.Runtime.TryPublishPrivateRestore(this, out status, out reason);

        /// <summary>Reads the exact selected managed state at this instant while holding the actual engine monitor.</summary>
        /// <remarks>Returns false with a null state when the token is unselected or its source, generation
        /// or native world has been revoked. A current protected capture can read the state. Resolve the
        /// selected state for each operation and use its normal native authority guards for side effects.
        /// A retained state reference can become detached as soon as the caller reads it.</remarks>
        public bool TryReadCurrent(out TState state, out string reason) =>
            Handle.Runtime.TryReadPrivateRestore(this, out state, out reason);
    }

    /// <summary>Owned value copy of one retired physical allocation. It carries no native pointer.</summary>
    public readonly struct NativeStorageRetiredAllocation
    {
        internal NativeStorageRetiredAllocation(NativeStorageState.Row row)
        { BuildingId = row.Slot; GlobalId = row.GlobalId; PlayerId = row.Player; Pool = (NativeStoragePool)row.Kind; Quantity = row.Quantity; }
        /// <summary>One-based native building slot, revalidated at commit.</summary>
        public int BuildingId { get; }
        /// <summary>Unsigned building instance identity.</summary>
        public uint GlobalId { get; }
        /// <summary>One-based player owner, 1–8.</summary>
        public int PlayerId { get; }
        /// <summary>Saved audited physical pool.</summary>
        public NativeStoragePool Pool { get; }
        /// <summary>Positive virtual quantity removed from this allocation.</summary>
        public int Quantity { get; }
    }

    /// <summary>Immutable prepared result, scoped to one handle, exact source generation and native
    /// world. Retaining it extends no world lifetime or write authority. A known absent good yields an
    /// empty plan; it creates no catalog key, stock or sequence. No serialization format changes.</summary>
    public sealed class NativeStorageRetirementPlan
    {
        internal readonly NativeStorageRetirement Handle;
        internal readonly object World, Publication, CargoPublication, CandidatePublication, CandidateCargoPublication;
        internal readonly NativeStorageState Before, Candidate;
        internal readonly VersionedSavePreparedOrigin Origin;
        internal readonly NativeStoragePreparedLoad Prepared;
        internal bool Committed;
        internal NativeStorageRetirementPlan(NativeStorageRetirement handle, object world, long session,
            NativeStorageState before, NativeStorageState candidate, NativeStorageState.Row[] rows,
            VersionedSavePreparedOrigin origin, NativeStoragePreparedLoad prepared)
        {
            Handle = handle; World = world; MissionSessionId = session; Before = before; Candidate = candidate;
            Publication = before.PublicationIdentity; CargoPublication = before.CargoPublicationIdentity;
            Origin = origin; Prepared = prepared;
            CandidatePublication = candidate.PublicationIdentity; CandidateCargoPublication = candidate.CargoPublicationIdentity;
            var values = new NativeStorageRetiredAllocation[rows.Length];
            for (int i = 0; i < rows.Length; i++) values[i] = new NativeStorageRetiredAllocation(rows[i]);
            Allocations = Array.AsReadOnly(values);
        }
        /// <summary>Exact owner whose stock is retired.</summary>
        public string OwnerGuid => Handle.OwnerGuid;
        /// <summary>Owner-local saved good identity.</summary>
        public string GoodId => Handle.GoodId;
        /// <summary>Diagnostic originating session; it cannot substitute for current world validation.</summary>
        public long MissionSessionId { get; }
        /// <summary>Read-only owned copies, in the saved allocation order.</summary>
        public IReadOnlyList<NativeStorageRetiredAllocation> Allocations { get; }
    }
}
