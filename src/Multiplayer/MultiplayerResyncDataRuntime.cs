using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using APIShared.Internal;
using APIShared.Networking;
using BepInEx.Logging;
using static APIShared.Multiplayer.MultiplayerResyncDataPacket;

namespace APIShared.Multiplayer
{
    // Process-lifetime adapters and registration. All repair flow is the same
    // instantiable session implementation exercised by the multi-peer fixtures.
    internal static partial class MultiplayerResyncDataRuntime
    {
        internal sealed class Record
        {
            internal Record(string owner, string id, int schema, int maximum,
                Func<byte[]> capture, Func<ReadOnlyMemory<byte>, object> prepare, Action<object> commit, bool captureAtStart,
                Func<byte[]> captureCheckpoint = null, bool hasResetPolicy = false)
            {
                Owner = owner; Id = id; Schema = schema; Maximum = maximum;
                Capture = capture; Prepare = prepare; Commit = commit;
                CaptureAtStart = captureAtStart;
                CaptureCheckpoint = captureCheckpoint;
                HasResetPolicy = hasResetPolicy;
            }
            internal readonly string Owner, Id;
            internal readonly int Schema, Maximum;
            internal bool Automatic;
            internal int LifecycleOrder, LifecycleFlags;
            internal readonly bool CaptureAtStart, HasResetPolicy;
            internal readonly Func<byte[]> Capture;
            internal readonly Func<byte[]> CaptureCheckpoint;
            internal readonly Func<ReadOnlyMemory<byte>, object> Prepare;
            internal readonly Action<object> Commit;
        }

        private static readonly object Gate = new object();
        private static readonly List<Record> Providers = new List<Record>();
        private static StableMessageChannel<MultiplayerResyncDataPacket> channel;
        private static ManualLogSource log;
        private static bool frozen;
        private static string manifestDigest;
        private static MultiplayerResyncDataSession session;
        private static Presentation.IUiFrameWorkRegistration progressFrame;
        private static string progressText;
        private static long shownMiB = -1, shownExpected;
        internal static bool IsAvailable => channel != null && MultiplayerResyncNativeRuntime.IsDataAvailable;
        // An elected world rejects completion even before its local attempt has opened.
        internal static bool HasActiveAttempt => SimulationAgreement.IsResyncCohortAdmitted;

        internal static void Initialize(ManualLogSource logger)
        {
            log = logger;
            session = new MultiplayerResyncDataSession(Providers, new MultiplayerResyncDataSession.Services
            {
                GetWorld = SimulationAgreement.GetAdmittedResyncWorld,
                BindWorld = SimulationAgreement.TryBindAdmittedResyncWorld,
                IsWorldCurrent = SimulationAgreement.IsAdmittedResyncWorldCurrent,
                VerifyRoster = SimulationAgreement.VerifyLiveResyncRoster,
                IsCohortAdmitted = () => HasActiveAttempt,
                IsFaulted = () => Economy.WorkerProductionWorldSafety.IsFaulted,
                IsHost = () => MultiplayerResyncNativeRuntime.IsNativeHost,
                IsClientReady = () => MultiplayerResyncNativeRuntime.IsNativeClientReady,
                HoldsEngineMonitor = () => MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor,
                NativeRepairState = () => MultiplayerResyncNativeRuntime.NativeRepairState,
                NativeRosterMatches = MultiplayerResyncDataNativeRuntime.NativeRosterMatches,
                HasFreeQueueSlot = NativeChoreContext.HasFreeQueueSlot,
                Timestamp = Stopwatch.GetTimestamp,
                SampleFaultTick = SampleFaultTick,
                Frequency = Stopwatch.Frequency,
                NewNonce = NewNonce,
                EnqueueUnity = UnityMainThreadDispatch.TryEnqueue,
                Send = (recipient, packet) => channel.SendToSteamPeer(packet, recipient),
                UnderEngineMonitor = RunUnderEngineMonitor,
                ReportFault = ReportFault,
                Completed = Completed
            });
            channel = ApiShared.ForMod(APISharedPlugin.PluginGuid).Network.RegisterStableMessage<MultiplayerResyncDataPacket>(
                "multiplayer-resync-data-v1", 1, Receive, new MessageChannelOptions<MultiplayerResyncDataPacket>
                {
                    MaximumBodyBytes = MaximumBody,
                    Snapshot = packet => packet, // Formatter makes an immutable, private packet.
                    IsEnabled = () => HasActiveAttempt
                });
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).Ui.TryRegisterBeforeRender(
                "resync-transfer", RenderProgress, out progressFrame, out string reason))
                NativeApiLog.Warning(log, "Resync progress unavailable: " + reason);
        }
        internal static bool TryRegister(Record record, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || !MultiplayerResyncData.CheckIntegrity())
            { reason = "The shared resync service is unavailable or registration is outside Unity startup."; return false; }
            if (!ValidKey(record.Owner) || !ValidKey(record.Id) || record.Schema < 1 ||
                record.Maximum < 1 || record.Maximum > MaxRecordBytes)
            { reason = "Invalid resync record identity, schema or size limit."; return false; }
            lock (Gate)
            {
                if (frozen || Providers.Count >= MaxRecords)
                { reason = "The resync record manifest is closed or full."; return false; }
                foreach (var prior in Providers)
                {
                    if (prior.Owner == record.Owner && prior.Id == record.Id)
                    { reason = "Duplicate resync record identity."; return false; }
                }
                if (Providers.Count == 0 &&
                    !SimulationAgreement.TryRegisterResyncCohort(FreezeManifest, MultiplayerResyncData.CheckIntegrity,
                        ApplyAgreement, out reason)) return false;
                Providers.Add(record);
            }
            reason = string.Empty;
            return true;
        }

        private static bool ValidKey(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 96) return false;
            foreach (char c in value)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
                    c == '.' || c == '_' || c == '-')) return false;
            return true;
        }

        private static string FreezeManifest()
        {
            lock (Gate)
            {
                if (frozen) return manifestDigest;
                Providers.Sort((a, b) =>
                {
                    int owner = string.CompareOrdinal(a.Owner, b.Owner);
                    return owner == 0 ? string.CompareOrdinal(a.Id, b.Id) : owner;
                });
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    WriteManifest(writer, Providers);
                    writer.Flush();
                    manifestDigest = BitConverter.ToString(Hash(stream.ToArray())).Replace("-", "").ToLowerInvariant();
                    checkpointProviders = Providers.Where(record => record.CaptureCheckpoint != null).ToArray();
                }
                frozen = true;
                try { log?.LogInfo($"RESYNC_MANIFEST records={Providers.Count}/{MaxRecords} declared={Providers.Sum(r => (long)r.Maximum)} bufferBudget={BufferBudget}"); }
                catch { /* Logging must not alter admission. */ }
                return manifestDigest;
            }
        }

        internal static void WriteManifest(BinaryWriter writer, IReadOnlyList<Record> providers)
        {
            writer.Write(Protocol);
            writer.Write(providers.Count);
            writer.Write(MultiplayerResyncDataNativeRuntime.TriggerEnabled);
            foreach (var provider in providers)
            {
                writer.Write(provider.Owner); writer.Write(provider.Id);
                writer.Write(provider.Schema); writer.Write(provider.Maximum);
                writer.Write(provider.CaptureAtStart); writer.Write(provider.CaptureCheckpoint != null);
                writer.Write(provider.HasResetPolicy); writer.Write(provider.Automatic);
                writer.Write(provider.LifecycleOrder); writer.Write(provider.LifecycleFlags);
            }
        }

        private static void ApplyAgreement(bool enabled)
        {
            session?.Reset();
            progressFrame?.Request();
            ResetCheckpoints();
        }
        internal static long? ActiveRepair => session?.ActiveRepair;
        internal static void OnNativeStart()
        {
            session?.OnNativeStart();
            progressFrame?.SetContinuous(true);
        }

        // Vanilla resets the progress label in HUD_MPResync.Update. Use its existing
        // text binding only. Never intercept ESC, change hit testing or cover other messages.
        private static void RenderProgress()
        {
            if (session.ActiveRepair == null)
            {
                progressFrame.SetContinuous(false);
                // A new native start can race the last frame of the previous repair.
                if (session.ActiveRepair != null) progressFrame.SetContinuous(true);
                var previous = CrusaderDE.MainViewModel.Instance;
                if (progressText != null && previous != null && previous.MP_ResyncInfo == progressText)
                    previous.MP_ResyncInfo = string.Empty;
                progressText = null;
                shownMiB = -1;
                return;
            }
            if (!session.TryObserveTransfer(out long bytes, out long expected)) return;
            const long unit = 1024 * 1024;
            if (bytes < unit && expected < unit) return;
            var view = CrusaderDE.MainViewModel.Instance;
            if (view == null || !view.Show_HUD_MPResync ||
                (!string.IsNullOrEmpty(view.MP_ResyncInfo) && view.MP_ResyncInfo != progressText)) return;
            long mib = bytes / unit;
            if (shownMiB != mib || shownExpected != expected)
            {
                shownMiB = mib;
                shownExpected = expected;
                progressText = expected < 0 ? $"Mods  ↑ {mib} MiB" :
                    $"Mods  ↓ {(bytes == expected ? (expected + unit - 1) / unit : mib)} / {(expected + unit - 1) / unit} MiB";
            }
            view.MP_ResyncInfo = progressText;
        }
        internal static void OnEngineRun() => session?.OnEngineRun();
        internal static bool AllowHostCompletion(long manager) => session?.AllowHostCompletion(manager) ?? !HasActiveAttempt;
        internal static bool AllowRemoteRepairPacket(int sender) => session?.AllowRemoteRepairPacket(sender) == true;
        internal static bool AllowRemoteCompletion(long manager, int sender) => session?.AllowRemoteCompletion(manager, sender) ?? !HasActiveAttempt;
        internal static bool BeforeNativeComplete() => session?.BeforeNativeComplete() ?? !HasActiveAttempt;
        internal static void OnNativeCompleted() => session?.OnNativeCompleted();
        private static void ReportFault(MultiplayerResyncDataSession.Fault fault)
        {
            var owner = fault.ProviderFailure ? fault.Record.Owner : APISharedPlugin.PluginGuid;
            var feature = fault.ProviderFailure ? fault.Record.Id : "multiplayer-resync-data";
            try { SimulationAgreement.ReportFault(owner, feature, fault.Code, fault.Diagnostic, fault.Exception, fault.Tick); }
            finally
            {
                if (!Economy.WorkerProductionWorldSafety.IsFaulted)
                    Economy.WorkerProductionWorldSafety.Fault(fault.Diagnostic);
            }
        }
        internal static long? SampleFaultTick(long? expectedSession = null)
        {
            if (!MultiplayerResyncDataNativeRuntime.HoldsEngineMonitor) return null;
            var context = MissionLifecycleService.ActiveContext;
            if (context == null || expectedSession.HasValue && expectedSession.Value != context.SessionId) return null;
            return Simulation.SimulationClock.TryGetCurrentTick(context, out int tick) ? (long?)tick : null;
        }
        private static void RunUnderEngineMonitor(Action action)
        {
            lock (Economy.WorkerProductionWorldSafety.EngineGate) action();
        }
        private static void Completed(long repair, int records, int requested, long transferred)
        {
            CompleteCheckpointGeneration(repair);
            NativeApiLog.Info(log, $"RESYNC_DATA_COMPLETED repair={repair} records={records} " +
                $"requestedRecords={requested} transferredBytes={transferred}");
        }
        private static byte[] Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }
        private static ulong NewNonce()
        {
            var bytes = new byte[sizeof(ulong)];
            using (var rng = RandomNumberGenerator.Create())
                do { rng.GetBytes(bytes); } while (BitConverter.ToUInt64(bytes, 0) == 0);
            return BitConverter.ToUInt64(bytes, 0);
        }
    }
}
