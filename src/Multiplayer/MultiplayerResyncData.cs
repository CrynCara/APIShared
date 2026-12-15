using System;

namespace APIShared.Multiplayer
{
    /// <summary>How the host selects an authoritative result for a record.</summary>
    public enum MultiplayerResyncRepairPolicy
    {
        /// <summary>Capture must supply the host state, including a valid empty state if applicable.</summary>
        HostStateRequired,
        /// <summary>Capture can explicitly select a deterministic reset or rebuild on every peer.</summary>
        ResetOrRebuild
    }

    /// <summary>Registration options sampled once on the Unity thread.</summary>
    public sealed class MultiplayerResyncRecordOptions<TPrepared>
    {
        /// <summary>Capture a frozen snapshot at repair start instead of after native repair.</summary>
        public bool CaptureAtStart { get; set; }
        /// <summary>Optional pure, canonical snapshot for periodic comparisons outside repair.</summary>
        public Func<byte[]> CaptureCheckpoint { get; set; }
        /// <summary>Defaults to requiring the authoritative host snapshot.</summary>
        public MultiplayerResyncRepairPolicy RepairPolicy { get; set; }
        /// <summary>Builds a detached replacement from the repaired world when the host selects a reset.</summary>
        public Func<TPrepared> PrepareReset { get; set; }
    }

    /// <summary>Registers simulation records that travel alongside an executed Vanilla multiplayer repair.</summary>
    public static class MultiplayerResyncData
    {
        /// <summary>Whether the shared channel and native repair boundaries are available.</summary>
        public static bool IsAvailable => MultiplayerResyncDataRuntime.IsAvailable;

        /// <summary>Checks the live shared hooks for startup or multiplayer admission.</summary>
        public static bool CheckIntegrity() => IsAvailable && MultiplayerResyncNativeRuntime.CheckDataIntegrity();

        /// <summary>Registers one required, versioned record on the Unity thread after native initialization and before
        /// the first multiplayer lobby roster of this process resolves; registration then closes for the process.</summary>
        /// <remarks>
        /// The owner GUID and record ID must each contain 1 to 96 ASCII letters, digits, periods,
        /// underscores or hyphens. For example, use <c>auto-send-rules</c> for a feature record.
        /// Register the same records on all peers. Capture returns a private canonical byte array, including an
        /// empty array for inactive data. Prepare validates host bytes against the repaired world and returns
        /// an owned, fully prepared replacement. It must not mutate simulation or retain native pointers.
        /// Each record may declare up to 16 MiB. The shared 128 MiB snapshot cache spills to a private
        /// temporary file for larger repairs. Provide adequate temporary storage and keep prepared state compact.
        /// Commit only publishes that replacement. It must not allocate, block or throw.
        /// Callbacks run under the engine monitor on the native caller thread; never dispatch Unity work from
        /// them or enter a nested load, save or engine run. APIShared retains registrations for the process.
        /// </remarks>
        public static bool TryRegister<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare,
            Action<TPrepared> commit, out string reason) =>
            Register(ownerGuid, recordId, schemaVersion, maximumBytes, capture, prepare, commit, false, out reason);

        /// <summary>Registers a record whose authoritative bytes are already frozen at executed repair start.</summary>
        /// <remarks>
        /// Use this on all peers only if capture reads a private snapshot that remains identical through native
        /// repair, such as metadata whose writers are suspended by the resync Started callback. Use
        /// <see cref="TryRegister{TPrepared}"/> when capture depends on repaired tiles, units or other changing state.
        /// Host capture runs after Started and before Vanilla executes Chore54, under the engine monitor. Client
        /// capture has the same timing as ordinary registration. Each peer prepares against its repaired world and
        /// publishes only at the existing completion gate. Capture, prepare and commit follow the threading,
        /// ownership and failure contract of ordinary registration, including the same owner GUID and record ID rules.
        /// The host can advertise the manifest early when every registered record uses early capture.
        /// </remarks>
        public static bool TryRegisterEarlyCapture<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare,
            Action<TPrepared> commit, out string reason) =>
            Register(ownerGuid, recordId, schemaVersion, maximumBytes, capture, prepare, commit, true, out reason);

        /// <summary>Registers a record with an optional checkpoint and deterministic reset policy.</summary>
        /// <remarks>
        /// Timing and ownership follow the original <c>TryRegister</c> overload.
        /// Under ResetOrRebuild only, returning null from Capture expressly selects PrepareReset on all peers,
        /// including the host. An empty array still goes to Prepare. The bound includes one policy byte.
        /// The checkpoint callback must always supply bytes and must not rely on an active repair.
        /// Transport or validation failures cannot select a reset. Register matching options on all peers.
        /// </remarks>
        public static bool TryRegister<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare,
            Action<TPrepared> commit, MultiplayerResyncRecordOptions<TPrepared> options, out string reason)
        {
            if (!TryCreateRecord(ownerGuid, recordId, schemaVersion, maximumBytes, capture, prepare, commit,
                options, out var record, out reason)) return false;
            if (record.CaptureCheckpoint != null && !Simulation.SimulationTickEvents.Registry.TryActivateAfterPublication(out reason))
                return false;
            return MultiplayerResyncDataRuntime.TryRegister(record, out reason);
        }

        internal static bool TryCreateRecord<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare,
            Action<TPrepared> commit, MultiplayerResyncRecordOptions<TPrepared> options,
            out MultiplayerResyncDataRuntime.Record record, out string reason)
        {
            record = null;
            if (capture == null || prepare == null || commit == null || options == null)
            { reason = "Capture, prepare, commit and options are required."; return false; }
            var policy = options.RepairPolicy;
            var reset = options.PrepareReset;
            bool canReset = policy == MultiplayerResyncRepairPolicy.ResetOrRebuild;
            if ((!canReset && policy != MultiplayerResyncRepairPolicy.HostStateRequired) || canReset != (reset != null))
            { reason = "The repair policy and reset callback do not agree."; return false; }
            if (canReset)
            {
                var captureState = capture;
                var prepareState = prepare;
                capture = () => CaptureWithPolicy(captureState, maximumBytes);
                prepare = bytes => PrepareWithPolicy(bytes, prepareState, reset);
            }
            record = new MultiplayerResyncDataRuntime.Record(ownerGuid, recordId, schemaVersion, maximumBytes,
                capture, bytes => prepare(bytes), value => commit((TPrepared)value), options.CaptureAtStart,
                options.CaptureCheckpoint, canReset);
            reason = string.Empty;
            return true;
        }

        private static byte[] CaptureWithPolicy(Func<byte[]> capture, int maximumBytes)
        {
            byte[] state = capture();
            if (state == null) return new byte[] { 0 };
            if (state.Length >= maximumBytes) throw new InvalidOperationException("Resync snapshot exceeds its limit.");
            var result = new byte[state.Length + 1];
            result[0] = 1;
            state.CopyTo(result, 1);
            return result;
        }

        private static TPrepared PrepareWithPolicy<TPrepared>(ReadOnlyMemory<byte> bytes,
            Func<ReadOnlyMemory<byte>, TPrepared> prepare, Func<TPrepared> reset)
        {
            if (bytes.Length == 1 && bytes.Span[0] == 0) return reset();
            if (bytes.Length != 0 && bytes.Span[0] == 1) return prepare(bytes.Slice(1));
            throw new System.IO.InvalidDataException("Invalid resync repair policy value.");
        }

        internal static bool TryRegisterWithCheckpoint<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare, Action<TPrepared> commit,
            Func<byte[]> captureCheckpoint, out string reason)
        {
            if (!Simulation.SimulationTickEvents.Registry.TryActivateAfterPublication(out reason)) return false;
            return Register(ownerGuid, recordId, schemaVersion, maximumBytes, capture, prepare, commit, false, out reason, captureCheckpoint);
        }

        private static bool Register<TPrepared>(string ownerGuid, string recordId, int schemaVersion,
            int maximumBytes, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, TPrepared> prepare,
            Action<TPrepared> commit, bool captureAtStart, out string reason, Func<byte[]> captureCheckpoint = null)
        {
            if (capture == null || prepare == null || commit == null)
            { reason = "Capture, prepare and commit callbacks are required."; return false; }
            return MultiplayerResyncDataRuntime.TryRegister(new MultiplayerResyncDataRuntime.Record(
                ownerGuid, recordId, schemaVersion, maximumBytes, capture, bytes => prepare(bytes),
                value => commit((TPrepared)value), captureAtStart, captureCheckpoint), out reason);
        }
    }
}
