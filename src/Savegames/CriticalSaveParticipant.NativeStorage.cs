using APIShared.Economy;

namespace APIShared.Savegames
{
    public sealed partial class CriticalSaveParticipant
    {
        /// <summary>Reads an owned 32-byte fingerprint of the NativeStorage payloads frozen for the current protected writer.</summary>
        /// <remarks>Requires this exact participant's NativeStorage enrollment, the owning writer thread,
        /// the actual engine monitor and the unchanged world/source generation. A failed request returns
        /// a null fingerprint and a reason. This content observation grants no stock, publication or
        /// file-commit authority. See the protected save documentation for its stable digest framing.</remarks>
        public bool TryReadFrozenNativeStorageFingerprint(out byte[] fingerprint, out string reason) =>
            NativeStorageRuntime.Instance.TryReadFrozenNativeStorageFingerprint(this, out fingerprint, out reason);
    }
}
