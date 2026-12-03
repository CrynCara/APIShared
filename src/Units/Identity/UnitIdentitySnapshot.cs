namespace APIShared.Units
{
    /// <summary>Reports the exact native identity from one independently authorized synchronous operation.</summary>
    /// <remarks>Run and verify the operation on the caller's simulation thread, holding the engine monitor throughout.
    /// Return true only with a verified positive slot and nonzero unsigned GlobalId. Return false with a reason when
    /// there is no verified acquisition. The operation's caller owns native payment, rollback and uncertain outcomes.</remarks>
    public delegate bool UnitIdentityAcquisition(out int unitId, out uint globalId, out string reason);

    /// <summary>Outcome of a capacity-checked native acquisition and identity mark.</summary>
    public enum UnitIdentityAcquisitionResult
    {
        /// <summary>Admission failed before the callback was invoked.</summary>
        NotInvoked = 0,
        /// <summary>The callback ran and returned false without supplying a verified native identity.</summary>
        NoVerifiedReceipt = 1,
        /// <summary>The callback supplied a receipt, but identity marking failed.</summary>
        IdentityRejected = 2,
        /// <summary>The exact native unit has the requested identity, including an identical existing mark.</summary>
        Marked = 3
    }

    /// <summary>Immutable exact-unit variant identity. NativeType is the existing simulation carrier, not a new native unit type.</summary>
    public readonly struct UnitIdentitySnapshot
    {
        internal UnitIdentitySnapshot(string ownerGuid, string variantId, int nativeType, int unitId, uint globalId, bool pending)
        { OwnerGuid = ownerGuid; VariantId = variantId; NativeType = nativeType; UnitId = unitId; GlobalId = globalId; IsPendingRecruitment = pending; }
        /// <summary>Registering plugin GUID, compared ordinally.</summary>
        public string OwnerGuid { get; }
        /// <summary>Stable owner-local variant ID, persisted as text.</summary>
        public string VariantId { get; }
        /// <summary>Existing native carrier type expected after recruitment completes.</summary>
        public int NativeType { get; }
        /// <summary>One-based unit slot; slots can be reused.</summary>
        public int UnitId { get; }
        /// <summary>Exact nonzero unsigned native GlobalId.</summary>
        public uint GlobalId { get; }
        /// <summary>True while this exact peasant's native transformation targets NativeType. This is identity evidence, not payment acknowledgement.</summary>
        public bool IsPendingRecruitment { get; }
    }

}
