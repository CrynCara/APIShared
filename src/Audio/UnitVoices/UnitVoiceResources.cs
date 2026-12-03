using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Events;
using APIShared.Internal;
using SHCDESE.API;
using SHCDESE.Extensions;
using UnityEngine;

namespace APIShared.Audio
{
    /// <summary>Preparation state of one immutable voice-resource registration.</summary>
    public enum UnitVoiceResourceState
    {
        /// <summary>Preparation has been queued and has not completed.</summary>
        Pending,
        /// <summary>Immutable decoded samples are available.</summary>
        Ready,
        /// <summary>Preparation failed; Diagnostic describes the failure.</summary>
        Failed,
        /// <summary>The map generation owning this registration has ended.</summary>
        Invalidated
    }

    /// <summary>Owner-private, prepared voice samples. This is not a Unity clip or a Vanilla sound ID.</summary>
    /// <remarks>Mod handles last until process exit. Map handles belong to the generation in which they
    /// were prepared and never retarget to a later map. Readiness and diagnostics may be read on any thread.</remarks>
    public sealed class UnitVoiceResourceHandle
    {
        private readonly UnitVoiceResourceStore store;
        private UnitVoicePcmData samples;
        private string diagnostic = "Pending";
        private int state;
        internal readonly int Generation;
        internal UnitVoiceResourceHandle(UnitVoiceResourceStore store, string owner, string id, bool map, int generation, float gain)
        { this.store = store; OwnerGuid = owner; RegistrationId = id; MapScoped = map; Generation = generation; BaseVolume = gain; }
        /// <summary>The plugin GUID which owns this prepared resource.</summary>
        public string OwnerGuid { get; }
        /// <summary>The owner's stable resource registration ID.</summary>
        public string RegistrationId { get; }
        /// <summary>True for a resource read from one current map archive.</summary>
        public bool MapScoped { get; }
        /// <summary>Finite, nonnegative resource gain, multiplied with the request's volume factor.</summary>
        public float BaseVolume { get; }
        /// <summary>True after preparation succeeds, until this handle's map generation ends.</summary>
        public bool IsReady => State == UnitVoiceResourceState.Ready && ReadSamples() != null;
        /// <summary>The preparation state, including immediate map-generation invalidation.</summary>
        public UnitVoiceResourceState State => MapScoped && Generation != store.Generation ? UnitVoiceResourceState.Invalidated : (UnitVoiceResourceState)Volatile.Read(ref state);
        /// <summary>Preparation or invalidation diagnostic. Use IsReady for availability decisions.</summary>
        public string Diagnostic => Volatile.Read(ref diagnostic);
        /// <summary>Samples per channel, or zero before preparation or after invalidation.</summary>
        public int SamplesPerChannel => ReadSamples()?.Frames ?? 0;
        /// <summary>Interleaved channel count, or zero while unavailable.</summary>
        public int Channels => ReadSamples()?.Channels ?? 0;
        /// <summary>Sample rate in hertz, or zero while unavailable.</summary>
        public int Frequency => ReadSamples()?.Frequency ?? 0;
        /// <summary>Bytes occupied by decoded float PCM, excluding playback clips and object overhead; zero while unavailable.</summary>
        public long DecodedByteCount { get { var value = ReadSamples(); return value == null ? 0 : checked((long)value.Frames * value.Channels * sizeof(float)); } }
        /// <summary>Prepared duration in seconds, or zero while unavailable.</summary>
        public double DurationSeconds { get { var value = ReadSamples(); return value == null ? 0 : (double)value.Frames / value.Frequency; } }
        internal UnitVoicePcmData ReadSamples() => MapScoped && Generation != store.Generation ? null : Volatile.Read(ref samples);
        internal void Publish(UnitVoicePcmData value) { Volatile.Write(ref samples, value); Volatile.Write(ref diagnostic, "Ready"); Volatile.Write(ref state, (int)UnitVoiceResourceState.Ready); }
        internal void Invalidate(string reason, bool retired = false)
        { Volatile.Write(ref samples, null); Volatile.Write(ref diagnostic, reason); Volatile.Write(ref state, (int)(retired ? UnitVoiceResourceState.Invalidated : UnitVoiceResourceState.Failed)); }
    }

    /// <summary>Prepares immutable PCM for replacement voices without retaining a shared Unity AudioClip.</summary>
    /// <remarks>Indexed resources use the Extender's WAV/OGG decoder: WAV is PCM16, 44100 Hz, mono or stereo;
    /// OGG is mono/stereo Vorbis. Their preparation and completion are deferred on Unity. Owned-memory
    /// PCM16 is copied and converted synchronously; its completion is likewise deferred on Unity.
    /// Successful registration means queued, not ready. Prepare outside voice callbacks; only indexed
    /// resources require an Extender resource index. Playback creates its own clip without resource I/O or decoding.</remarks>
    public static class UnitVoiceResources
    {
        private static readonly UnitVoiceResourceStore store = new UnitVoiceResourceStore();
        private static int initialized;
        private static string diagnostic = "Pending";
        /// <summary>Whether resource preparation and map-lifetime observation are initialized.</summary>
        public static bool IsReady => Volatile.Read(ref initialized) != 0;
        /// <summary>Preparation-service availability, independent of native voice attribution.</summary>
        public static string Diagnostic => Volatile.Read(ref diagnostic);
        /// <summary>Isolated exceptions thrown by preparation completion callbacks.</summary>
        public static long CallbackFailures => store.CallbackFailures;

        internal static void Initialize(IMissionLifecycleCapability lifecycle)
        {
            if (IsReady) return;
            if (lifecycle == null) throw new ArgumentNullException(nameof(lifecycle));
            if (!lifecycle.TryRegisterObserver("Audio.UnitVoiceResources", null, Boundary, Initialization, out var reason))
                throw new InvalidOperationException(reason?.Reason ?? "Unit voice resource lifecycle unavailable.");
            Volatile.Write(ref diagnostic, "Ready");
            Volatile.Write(ref initialized, 1);
        }
        private static void Initialization(MissionLifecycleNotification value)
        { if (value.IsBeforeInitialization) RetireMap(); }
        private static void Boundary(MissionLifecycleNotification value) => RetireMap();
        private static void RetireMap() => store.InvalidateMapResources();
        // Startup failure of the managed voice integration: keep preparation unavailable with a reason.
        internal static void Fail(string reason) { if (!IsReady) Volatile.Write(ref diagnostic, "Unavailable: " + reason); }

        /// <summary>Queues preparation of an indexed owner-private mod resource. A ready handle is process-scoped.</summary>
        /// <remarks>Any thread after APIShared initialization. Completion runs deferred on Unity, including
        /// failures, and exceptions are isolated. Duplicate pending/ready owner-ID registrations are rejected.
        /// Do not wait synchronously for completion or call from UnitVoiceEvents callbacks.</remarks>
        public static bool TryPrepareModResource(string ownerGuid, string registrationId, string relativePath,
            Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason, float baseVolume = 1f)
            => Prepare(ownerGuid, registrationId, relativePath, false, completed, out handle, out reason, baseVolume);

        /// <summary>Queues a resource from the current map archive, with no mod-resource fallback.</summary>
        /// <remarks>Prepare after the map has started. End and initialization boundaries immediately invalidate
        /// the handle and pending preparation; the same owner-ID may be registered for a later generation,
        /// producing a new handle. Already transferred playback clips retain their own lifetime.</remarks>
        public static bool TryPrepareMapResource(string ownerGuid, string registrationId, string archivePath,
            Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason, float baseVolume = 1f)
            => Prepare(ownerGuid, registrationId, archivePath, true, completed, out handle, out reason, baseVolume);

        /// <summary>Copies caller-owned PCM16 little-endian audio into a process-scoped replacement resource.</summary>
        /// <remarks>Any thread after APIShared initialization, outside UnitVoiceEvents callbacks. Input must
        /// contain nonempty whole interleaved frames at 44100 Hz with one or two channels. Keep the array
        /// stable throughout this call; it is not retained and may be reused or changed after return.
        /// Each signed sample is converted exactly to sample / 32768f, without resampling or a preparation
        /// AudioClip. Copy/conversion takes linear caller time and retains four bytes per interleaved sample,
        /// excluding object overhead and later playback clips. No second PCM16 input copy is retained.
        /// Success means queued: publication and the optional completion callback are deferred on Unity.
        /// Handles last until process exit and share the existing owner/ID namespace with indexed resources.
        /// Pending/ready duplicates refuse before conversion; failed registrations may be retried. Invalid
        /// input, conversion or queue failure returns false without a usable handle. No resource index is needed.</remarks>
        public static bool TryPreparePcm16Resource(string ownerGuid, string registrationId, byte[] pcm16LittleEndian,
            int channels, int frequency, Action<UnitVoiceResourceHandle> completed,
            out UnitVoiceResourceHandle handle, out string reason, float baseVolume = 1f)
        {
            handle = null;
            if (!IsReady) { reason = Diagnostic; return false; }
            if (UnitVoiceEvents.InCallback) { reason = "Prepare voice resources outside UnitVoiceEvents callbacks."; return false; }
            return store.TryPreparePcm16(ownerGuid, registrationId, pcm16LittleEndian, channels, frequency,
                baseVolume, action => {
                    if (!UnityMainThreadDispatch.TryEnqueue(action)) throw new InvalidOperationException("Unity dispatch unavailable.");
                }, completed, out handle, out reason);
        }

        private static bool Prepare(string owner, string id, string path, bool map, Action<UnitVoiceResourceHandle> completed,
            out UnitVoiceResourceHandle handle, out string reason, float gain)
        {
            handle = null;
            if (!IsReady) { reason = Diagnostic; return false; }
            if (UnitVoiceEvents.InCallback) { reason = "Prepare voice resources outside UnitVoiceEvents callbacks."; return false; }
            int generation = store.Generation;
            // The lifecycle marks a started mission before any Start observer runs, so an owner may prepare from its own OnStart.
            if (map && !MissionLifecycleService.HasStartedMission) { reason = "Prepare map voice resources after a successful mission start."; return false; }
            return store.TryPrepare(owner, id, path, map, gain, () => Decode(Read(owner, path, map)),
                action => {
                    if (!UnityMainThreadDispatch.TryEnqueue(action)) throw new InvalidOperationException("Unity dispatch unavailable.");
                }, completed, out handle, out reason, map ? (int?)generation : null);
        }
        private static byte[] Read(string owner, string path, bool map)
        {
            if (map) return GameMapArchiveManagerAPI.Instance.TryReadBinaryFile(path) ?? throw new InvalidOperationException("Map voice resource not found: " + path);
            if (!GameAssetManagerAPI.Instance.GetModFileBinaryContent(owner, path, out var bytes))
                throw new InvalidOperationException("Mod voice resource not found: " + path);
            return bytes;
        }
        private static UnitVoicePcmData Decode(byte[] bytes)
        {
            if (!UnityMainThreadDispatch.IsMainThread) throw new InvalidOperationException("Voice decoding requires Unity.");
            UnitVoiceEncodedAudio.Validate(bytes);
            AudioClip temporary = null;
            try
            {
                temporary = AudioClipExtensions.LoadAudioClipFromBytes(bytes);
                if (temporary == null) throw new InvalidOperationException("Voice resource could not be decoded.");
                int frames = temporary.samples, channels = temporary.channels, frequency = temporary.frequency;
                var data = new float[checked(frames * channels)];
                if (!temporary.GetData(data, 0)) throw new InvalidOperationException("Decoded voice samples are unavailable.");
                return UnitVoicePcmData.Take(frames, channels, frequency, data);
            }
            finally { if (temporary != null) UnityEngine.Object.Destroy(temporary); }
        }
        internal static AudioClip CreatePlaybackClip(UnitVoiceResourceHandle handle)
        {
            if (!UnityMainThreadDispatch.IsMainThread) throw new InvalidOperationException("Voice clip creation requires Unity.");
            var data = handle?.ReadSamples() ?? throw new InvalidOperationException("Voice resource is not ready.");
            AudioClip clip = null;
            try
            {
                clip = AudioClip.Create("APIShared.UnitVoice/" + handle.OwnerGuid + "/" + handle.RegistrationId,
                    data.Frames, data.Channels, data.Frequency, false);
                if (clip == null || !data.WriteTo(clip)) throw new InvalidOperationException("Voice playback clip could not be created.");
                if (!ReferenceEquals(handle.ReadSamples(), data)) throw new InvalidOperationException("Map changed during voice clip creation.");
                return clip;
            }
            catch { if (clip != null) UnityEngine.Object.Destroy(clip); throw; }
        }
    }

    internal static class UnitVoiceEncodedAudio
    {
        // Validate the RIFF traversal before entering the Extender decoder, whose WAV reader
        // assumes fixed PCM fmt offsets and advances by the signed chunk size without padding.
        internal static void Validate(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) throw new ArgumentException("Voice audio is empty or truncated.");
            if (Tag(bytes, 0, "OggS")) return;
            if (bytes.Length < 44 || !Tag(bytes, 0, "RIFF") || !Tag(bytes, 8, "WAVE") || !Tag(bytes, 12, "fmt "))
                throw new ArgumentException("Voice audio must be OGG Vorbis or a PCM WAV with a leading fmt chunk.");
            if ((ulong)Read32(bytes, 4) + 8 != (ulong)bytes.Length) throw new ArgumentException("WAV RIFF size does not match its complete payload.");
            uint fmtSize = Read32(bytes, 16);
            int channels = Read16(bytes, 22), alignment = Read16(bytes, 32);
            if (fmtSize < 16 || Read16(bytes, 20) != 1 || (channels != 1 && channels != 2) || Read32(bytes, 24) != 44100 || Read16(bytes, 34) != 16 ||
                alignment != channels * 2 || Read32(bytes, 28) != (uint)(44100 * alignment))
                throw new ArgumentException("WAV voices require complete PCM16, 44100 Hz, mono/stereo headers.");
            int position = 12;
            bool data = false;
            while (position < bytes.Length)
            {
                if (bytes.Length - position < 8) throw new ArgumentException("WAV chunk header is truncated.");
                uint length = Read32(bytes, position + 4);
                if (length > int.MaxValue || (ulong)position + 8 + length > (ulong)bytes.Length)
                    throw new ArgumentException("WAV chunk exceeds its payload.");
                if ((length & 1) != 0) throw new ArgumentException("Odd-sized WAV chunks are not supported by the selected decoder.");
                if (Tag(bytes, position, "data"))
                {
                    if (length == 0 || length % alignment != 0) throw new ArgumentException("WAV PCM data has incomplete sample frames.");
                    data = true;
                }
                position = checked(position + 8 + (int)length);
            }
            if (!data) throw new ArgumentException("WAV audio contains no sample data.");
        }
        private static bool Tag(byte[] bytes, int position, string value) => position + 4 <= bytes.Length &&
            bytes[position] == value[0] && bytes[position + 1] == value[1] && bytes[position + 2] == value[2] && bytes[position + 3] == value[3];
        private static uint Read32(byte[] bytes, int at) => (uint)(bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);
        private static int Read16(byte[] bytes, int at) => bytes[at] | bytes[at + 1] << 8;
    }

    // This immutable data boundary is shared by production preparation and game-independent fixtures.
    internal sealed class UnitVoicePcmData
    {
        internal readonly int Frames, Channels, Frequency;
        private readonly float[] samples;
        internal UnitVoicePcmData(int frames, int channels, int frequency, float[] values) : this(frames, channels, frequency, values, true) { }
        // For a freshly decoded array that nothing else references: avoids a second full copy.
        internal static UnitVoicePcmData Take(int frames, int channels, int frequency, float[] values) =>
            new UnitVoicePcmData(frames, channels, frequency, values, false);
        internal static bool IsPcm16Format(byte[] bytes, int channels, int frequency) =>
            bytes != null && bytes.Length != 0 && (channels == 1 || channels == 2) && frequency == 44100 &&
            bytes.Length % (channels * sizeof(short)) == 0;
        // The input is borrowed only for this synchronous conversion. The result owns one float array;
        // no caller bytes, codec callback, shared clip or platform-endian conversion is retained.
        internal static UnitVoicePcmData FromPcm16(byte[] bytes, int channels, int frequency)
        {
            if (!IsPcm16Format(bytes, channels, frequency)) throw new ArgumentException("Complete PCM16 little-endian frames at 44100 Hz with one or two channels are required.");
            var values = new float[bytes.Length / sizeof(short)];
            for (int i = 0; i < values.Length; i++)
            {
                short sample = unchecked((short)(bytes[i * 2] | (bytes[i * 2 + 1] << 8)));
                values[i] = sample / 32768f;
            }
            return Take(values.Length / channels, channels, frequency, values);
        }
        private UnitVoicePcmData(int frames, int channels, int frequency, float[] values, bool copy)
        {
            if (frames <= 0 || (channels != 1 && channels != 2) || frequency <= 0 || values == null || values.Length != checked(frames * channels))
                throw new ArgumentException("Complete interleaved voice samples are required.");
            foreach (float sample in values) if (float.IsNaN(sample) || float.IsInfinity(sample)) throw new ArgumentException("Voice samples must be finite.");
            Frames = frames; Channels = channels; Frequency = frequency; samples = copy ? (float[])values.Clone() : values;
        }
        internal float[] CopySamples() => (float[])samples.Clone();
        internal bool WriteTo(AudioClip clip) => clip.SetData(samples, 0);
    }

    internal sealed class UnitVoiceResourceStore
    {
        private readonly object sync = new object();
        private readonly Dictionary<string, UnitVoiceResourceHandle> handles = new Dictionary<string, UnitVoiceResourceHandle>(StringComparer.Ordinal);
        private int generation;
        private long callbackFailures;
        internal int Generation => Volatile.Read(ref generation);
        internal long CallbackFailures => Interlocked.Read(ref callbackFailures);
        internal bool TryPrepare(string owner, string id, string path, bool map, float gain, Func<UnitVoicePcmData> decode,
            Action<Action> queue, Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason, int? expectedGeneration = null)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(owner) || owner.IndexOf('\0') >= 0 || string.IsNullOrWhiteSpace(id) || id.IndexOf('\0') >= 0 ||
                !SafePath(path) || float.IsNaN(gain) || float.IsInfinity(gain) || gain < 0 || decode == null || queue == null)
            { reason = "Owner, resource ID, safe relative path and finite nonnegative gain are required."; return false; }
            if (!TryRegister(owner, id, map, gain, expectedGeneration, out var value, out reason)) return false;
            // Own helper-entry allocations as well as queue faults: a compiler may allocate a
            // capturing helper's display class before that helper's lexical try block.
            try { return TryQueue(value, decode, queue, completed, out handle, out reason); }
            catch (Exception error)
            {
                FailAndRemove(value, "Preparation could not be queued: " + error.Message);
                reason = value.Diagnostic; return false;
            }
        }
        internal bool TryPreparePcm16(string owner, string id, byte[] bytes, int channels, int frequency, float gain,
            Action<Action> queue, Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(owner) || owner.IndexOf('\0') >= 0 || string.IsNullOrWhiteSpace(id) || id.IndexOf('\0') >= 0 ||
                float.IsNaN(gain) || float.IsInfinity(gain) || gain < 0 || queue == null || !UnitVoicePcmData.IsPcm16Format(bytes, channels, frequency))
            { reason = "Owner, resource ID, finite nonnegative gain and complete PCM16 little-endian frames at 44100 Hz with one or two channels are required."; return false; }
            // Reserve before allocating the sample buffer. Conversion invokes no caller code and holds
            // no registry monitor. This process-scoped entry uses no fabricated resource path.
            if (!TryRegister(owner, id, false, gain, null, out var value, out reason)) return false;
            try
            {
                UnitVoicePcmData data = UnitVoicePcmData.FromPcm16(bytes, channels, frequency);
                return TryQueueOwned(value, data, queue, completed, out handle, out reason);
            }
            catch (Exception error)
            {
                FailAndRemove(value, "PCM16 preparation failed: " + error.Message);
                reason = value.Diagnostic; return false;
            }
        }
        private bool TryRegister(string owner, string id, bool map, float gain, int? expectedGeneration,
            out UnitVoiceResourceHandle value, out string reason)
        {
            value = null;
            lock (sync)
            {
                if (map && expectedGeneration.HasValue && expectedGeneration.Value != Generation)
                { reason = "Map changed before voice preparation was registered."; return false; }
                string key = owner + "\0" + id;
                // A failed preparation does not block its ID; pending and ready registrations do.
                if (handles.TryGetValue(key, out var old) && old.State != UnitVoiceResourceState.Failed &&
                    (!map || !old.MapScoped || old.Generation == Generation))
                { reason = "This owner already registered that voice resource ID."; return false; }
                value = new UnitVoiceResourceHandle(this, owner, id, map, Generation, gain);
                handles[key] = value;
            }
            reason = string.Empty; return true;
        }
        // Separate scope ensures the deferred decoder captures only already-owned immutable PCM,
        // never the byte[] borrowed by TryPreparePcm16.
        private bool TryQueueOwned(UnitVoiceResourceHandle value, UnitVoicePcmData data, Action<Action> queue,
            Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason) =>
            TryQueue(value, () => data, queue, completed, out handle, out reason);
        private bool TryQueue(UnitVoiceResourceHandle value, Func<UnitVoicePcmData> decode, Action<Action> queue,
            Action<UnitVoiceResourceHandle> completed, out UnitVoiceResourceHandle handle, out string reason)
        {
            handle = null;
            try { queue(() => Complete(value, decode, completed)); }
            catch (Exception error)
            {
                FailAndRemove(value, "Preparation could not be queued: " + error.Message);
                reason = value.Diagnostic; return false;
            }
            handle = value; reason = string.Empty; return true;
        }
        private void FailAndRemove(UnitVoiceResourceHandle value, string reason)
        {
            value.Invalidate(reason);
            lock (sync)
            {
                string key = value.OwnerGuid + "\0" + value.RegistrationId;
                if (handles.TryGetValue(key, out var current) && ReferenceEquals(current, value)) handles.Remove(key);
            }
        }
        private void Complete(UnitVoiceResourceHandle handle, Func<UnitVoicePcmData> decode, Action<UnitVoiceResourceHandle> completed)
        {
            try
            {
                if (handle.MapScoped && handle.Generation != Generation) throw new InvalidOperationException("Map changed before voice preparation.");
                var data = decode() ?? throw new InvalidOperationException("Voice decoder produced no samples.");
                lock (sync)
                {
                    if (handle.MapScoped && handle.Generation != Generation) throw new InvalidOperationException("Map changed during voice preparation.");
                    handle.Publish(data);
                }
            }
            catch (Exception error) { handle.Invalidate(error.Message, handle.MapScoped && handle.Generation != Generation); }
            try { completed?.Invoke(handle); }
            catch (Exception error)
            {
                long count = Interlocked.Increment(ref callbackFailures);
                if (count == 1 || (count & (count - 1)) == 0)
                    InterceptionDiagnostics.Report(handle.OwnerGuid + "/" + handle.RegistrationId + " UnitVoiceResource completion", error);
            }
        }
        internal void InvalidateMapResources()
        {
            lock (sync)
            {
                Interlocked.Increment(ref generation);
                var ended = new List<string>();
                foreach (var pair in handles)
                    if (pair.Value.MapScoped) { pair.Value.Invalidate("Map generation ended.", true); ended.Add(pair.Key); }
                // Owners keep their handles; the store no longer needs entries of an ended generation.
                foreach (string key in ended) handles.Remove(key);
            }
        }
        internal static bool SafePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0 || path.IndexOf(':') >= 0) return false;
            string normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal)) return false;
            foreach (string part in normalized.Split('/')) if (part.Length == 0 || part == "." || part == "..") return false;
            return true;
        }
    }
}
