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
