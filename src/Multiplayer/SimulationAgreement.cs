using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using APIShared.Buildings;
using APIShared.Internal;
using APIShared.Lobby;
using APIShared.Networking;
using BepInEx.Logging;
using MessagePack;
using MessagePack.Formatters;
using Steamworks;

namespace APIShared.Multiplayer
{
    /// <summary>Agrees on native simulation feature readiness before a multiplayer world runs.</summary>
    public static class SimulationAgreement
    {
        private sealed class Feature
        {
            internal string Key;
            internal string CatalogPrefix;
            internal bool Required;
            internal Func<bool> Ready;
            internal Func<bool> ReadyOnRestart;
            internal Action<bool> Apply;
        }

        internal sealed class Receipt
        {
            internal string Enabled, Roster;
            internal ulong[] Peers;
            internal IReadOnlyDictionary<int, ulong> LobbyPlayers;
            internal ulong Lobby, Host, Local;
            internal long Round;
        }

        internal sealed class Attempt
        {
            internal Receipt Decision;
            internal long Epoch, Session;
            internal string PreparationToken;
            internal int Faulted;
            // Written and read only by the Unity receiver, for this admitted attempt.
            internal Dictionary<ulong, string> PeerFaultDetails;
            internal bool ResyncCohortEnabled;
            internal AdmittedResyncWorld ResyncWorld;
            internal AiBuildingAccessSelection AiBuildingAccess;
            internal bool AiBuildingAccessCaptured, AiBuildingAccessEnabled;
        }

        internal sealed class AdmittedResyncWorld
        {
            internal AdmittedResyncWorld(Attempt attempt, Dictionary<int, ulong> players, string digest)
            {
                var decision = attempt.Decision;
                Lobby = decision.Lobby;
                Round = decision.Round;
                Epoch = attempt.Epoch;
                Host = decision.Host;
                Local = decision.Local;
                Peers = new ReadOnlyDictionary<int, ulong>(players);
                HostPlayerId = players.Single(peer => peer.Value == Host).Key;
                LocalPlayerId = players.Single(peer => peer.Value == Local).Key;
                Session = attempt.Session;
                ManifestDigest = digest;
            }

            internal ulong Lobby { get; }
            internal long Round { get; }
            internal long Epoch { get; }
            internal ulong Host { get; }
            internal ulong Local { get; }
            internal IReadOnlyDictionary<int, ulong> Peers { get; }
            internal int HostPlayerId { get; }
            internal int LocalPlayerId { get; }
            internal long Session { get; }
            internal string ManifestDigest { get; }
        }

        private static readonly List<Feature> Features = new List<Feature>();
        private static readonly Dictionary<ulong, string> Reports = new Dictionary<ulong, string>();
        private static readonly HashSet<ulong> Acknowledged = new HashSet<ulong>();
        private static LobbyStateSnapshot roster;
        private static StableMessageChannel<SimulationAgreementPacket> channel;
        private static ManualLogSource log;
        private static string rosterKey = "", localManifest = "";
        private static ulong host, self;
        private static long round, nextRound, consumedRound;
        private static long retryAfter;
        private static string rejectedDecision;
        private static Receipt proposal, accepted;
        private static Attempt world;
        private static bool manifestCaptured;
        private static Feature resyncCohort;
        private static Func<string> freezeResyncManifest;
        private static string resyncDigest;
        private const string NativeAdmissionFaultReason = "A multiplayer peer could not admit the agreed AI building access rules.";

        /// <summary>
        /// Registers a process-lifetime feature on the Unity thread during plug-in startup.
        /// A required feature rejects unequal readiness reports or missing registrations. An optional
        /// feature enables only when all peers register it and report ready.
        /// The readiness callback must be side-effect free. The synchronous apply callback runs at
        /// native admission or retirement and must only publish the supplied logical activation.
        /// </summary>
        public static void Register(string ownerGuid, string featureId, bool required, Func<bool> isReady, Action<bool> apply)
            => Register(ownerGuid, featureId, required, isReady, apply, null);

        // A restart reuses the accepted rules of the retired world. Opted-in features
        // revalidate technical readiness independently of requests for the next lobby.
        internal static void Register(string ownerGuid, string featureId, bool required, Func<bool> isReady,
            Action<bool> apply, Func<bool> readyOnRestart)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Simulation agreement registration requires the Unity thread.");
            if (!SimulationAgreementPolicy.ValidId(ownerGuid) || !SimulationAgreementPolicy.ValidId(featureId)) throw new ArgumentException("Invalid simulation feature identity.");
            if (isReady == null) throw new ArgumentNullException(nameof(isReady));
            if (apply == null) throw new ArgumentNullException(nameof(apply));
            string key = ownerGuid + "/" + featureId;
            if (Features.Count == 32 || Features.Any(item => item.Key == key) ||
                key.StartsWith(SimulationAgreementPolicy.ResyncCohortKeyPrefix, StringComparison.Ordinal) ||
                SimulationAgreementPolicy.IsAiBuildingAccess(key))
                throw new InvalidOperationException("Simulation feature registration refused: " + key);
            Features.Add(new Feature { Key = key, Required = required, Ready = isReady,
                ReadyOnRestart = readyOnRestart, Apply = apply });
            Features.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        }

        // One required feature whose key ends in a digest of an owner's catalog, so that peers with
        // different catalogs report different keys and the lobby is refused. Replaces the owner's
        // previous key with the same prefix; a null digest removes it. Unity thread, plug-in startup.
        internal static void RegisterCatalog(string ownerGuid, string featurePrefix, string digest, Func<bool> isReady)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Simulation agreement registration requires the Unity thread.");
            if (!SimulationAgreementPolicy.ValidId(ownerGuid) || !SimulationAgreementPolicy.ValidId(featurePrefix) ||
                digest != null && !SimulationAgreementPolicy.ValidId(featurePrefix + digest))
                throw new ArgumentException("Invalid simulation feature identity.");
            if (isReady == null) throw new ArgumentNullException(nameof(isReady));
            if (manifestCaptured)
                throw new InvalidOperationException("The simulation agreement manifest is already frozen.");
            string prefix = ownerGuid + "/" + featurePrefix;
            int existing = Features.FindIndex(item => item.CatalogPrefix == prefix);
            string key = prefix + digest;
            if (digest != null && ((existing < 0 && Features.Count >= 32) ||
                Features.Exists(item => item.CatalogPrefix != prefix && item.Key == key) ||
                key.StartsWith(SimulationAgreementPolicy.ResyncCohortKeyPrefix, StringComparison.Ordinal) ||
                SimulationAgreementPolicy.IsAiBuildingAccess(key)))
                throw new InvalidOperationException("Simulation catalog registration refused: " + prefix);
            if (existing >= 0) Features.RemoveAt(existing);
            if (digest == null) return;
            Features.Add(new Feature { Key = key, CatalogPrefix = prefix, Required = true, Ready = isReady, Apply = _ => { } });
            Features.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        }

        internal static bool TryRegisterResyncCohort(Func<string> freezeManifestDigest, Func<bool> isReady,
            Action<bool> apply, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread || freezeManifestDigest == null || isReady == null || apply == null)
            {
                reason = "Resync cohort registration requires the Unity thread and all callbacks.";
                return false;
            }
            if (manifestCaptured || resyncCohort != null || Features.Count == 32)
            {
                reason = "The simulation agreement cannot admit another resync cohort.";
                return false;
            }
            resyncCohort = new Feature
            {
                Key = SimulationAgreementPolicy.ResyncCohortKeyPrefix,
                Required = true,
                Ready = () => resyncDigest != null && isReady(),
                Apply = apply
            };
            freezeResyncManifest = freezeManifestDigest;
            Features.Add(resyncCohort);
            Features.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
            reason = null;
            return true;
        }

        /// <summary>
        /// Stops the active agreed world using the terminal engine boundary and notifies the
        /// roster. Safe from the simulation thread. Stale notifications cannot stop a replacement world.
        /// </summary>
        public static void ReportFault(string message) => ReportFault(null, null, null, message);

        /// <summary>
        /// Stops the current agreed world and reports a stable mod, feature and cause identifier.
        /// Like the message-only overload, this may be called on the simulation thread.
        /// </summary>
        /// <remarks>
        /// Use 1–96 ASCII letters, digits, dots, underscores or hyphens per identifier.
        /// The feature ID can also contain slashes. Unsupported mod or feature identifiers are reported as unknown.
        /// Only those identifiers are sent to peers. The message, exception and known map tick
        /// are local diagnostics. Missing or invalid identifiers do not prevent the stop.
        /// </remarks>
        public static void ReportFault(string ownerGuid, string featureId, string causeCode, string message,
            Exception error = null, long? tick = null)
        {
            var active = Volatile.Read(ref world);
            var context = MissionLifecycleService.ActiveContext;
            if (active == null || context?.SessionId != active.Session ||
                Interlocked.Exchange(ref active.Faulted, 1) != 0) return;

            var receipt = active.Decision;
            string reference = FaultReference(active, receipt.Local);
            string details = SimulationAgreementPolicy.EncodeFaultDetails(active.Epoch, ownerGuid, featureId, causeCode);
            string identifiers = SimulationAgreementPolicy.ReadFaultDetails(active.Epoch, details) ??
                "owner=unknown feature=unknown reasonCode=unspecified";
            string reason = message ?? "Multiplayer simulation capability failed.";
            string origin = $"SIMULATION_FAULT_ORIGIN {reference} {FaultContext(active, context)} " +
                $"tick={tick?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} {identifiers} detail={reason}";
            bool queued = UnityMainThreadDispatch.TryEnqueue(() =>
            {
                try { NativeApiLog.Error(log, origin + FormatFaultException(error)); }
                finally
                {
                    if (ReferenceEquals(active, Volatile.Read(ref world)))
                        SendRuntimeFault(active, details, reference);
                }
            });
            if (ReferenceEquals(active, Volatile.Read(ref world)))
                Economy.WorkerProductionWorldSafety.Fault(queued ? reason :
                    origin + " dispatch=unavailable" + FormatFaultException(error));
        }

        internal static string FormatFaultException(Exception error)
        {
            if (error == null) return string.Empty;
            try { return Environment.NewLine + error.ToString(); }
            catch
            {
                // A consumer controls ToString (including inner exceptions). Rendering
                // the diagnostic must not keep this process or its peers running.
                return Environment.NewLine + "exception=" + error.GetType().FullName + " (formatting failed)";
            }
        }

        private static void SendRuntimeFault(Attempt active, string details, string reference)
        {
            var receipt = active.Decision;
            string epoch = active.Epoch.ToString(CultureInfo.InvariantCulture);
            foreach (ulong peer in receipt.Peers)
            {
                if (peer == receipt.Local) continue;
                // Older receivers accept the wire shape and ignore the non-epoch Data value.
                // Always send the plain epoch even if the optional diagnostic submission fails.
                if (details != null) SendFaultPacket(peer, receipt, details, reference, "details");
                SendFaultPacket(peer, receipt, epoch, reference, "stop");
            }
        }

        private static void SendFaultPacket(ulong peer, Receipt receipt, string data, string reference, string kind)
        {
            string failure = $"SIMULATION_FAULT_SEND_FAILED {reference} " +
                $"recipientLobbySlot={LobbySlot(receipt, peer)} packet={kind}";
            try
            {
                if (Send(peer, SimulationAgreementPacket.Fault, receipt.Round, data, receipt)) return;
            }
            catch (Exception error)
            {
                failure += Environment.NewLine + error;
            }

            if (kind == "stop") NativeApiLog.Error(log, failure);
            else NativeApiLog.Warning(log, failure);
        }

        private static string LobbySlot(Receipt receipt, ulong player)
        {
            if (receipt.LobbyPlayers != null)
                foreach (var slot in receipt.LobbyPlayers)
                    if (slot.Value == player) return slot.Key.ToString(CultureInfo.InvariantCulture);
            return "unknown";
        }

        private static string FaultReference(Attempt active, ulong sender) =>
            FormattableString.Invariant($"faultRef={active.Decision.Round}/{active.Epoch}/{LobbySlot(active.Decision, sender)}");

        private static string FaultContext(Attempt active, MissionContext context) =>
            FormattableString.Invariant($"session={active.Session} role={(active.Decision.Local == active.Decision.Host ? "host" : "client")} ") +
            $"start={context?.StartKind} map={context?.MapName ?? "unknown"} " +
            $"missionIndex={context?.MissionIndex?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} " +
            $"mode={context?.Mode.ToDiagnosticString() ?? "unknown"}";

        // Native admission may reject before publishing a world. Use the already acknowledged
        // attempt, before the launch owner retires it, so a peer already waiting for Vanilla's
        // start acknowledgements can terminate even after its preparation scope has ended.
        internal static void SendNativeAdmissionFault(Attempt attempt)
        {
            if (channel == null || !UnityMainThreadDispatch.IsMainThread || attempt?.Decision == null) return;
            string identity = SimulationAgreementPolicy.NativeAdmissionFaultIdentity(attempt.Epoch, attempt.PreparationToken);
            if (identity == null) return;
            var receipt = attempt.Decision;
            foreach (ulong peer in receipt.Peers)
                if (peer != receipt.Local && !Send(peer, SimulationAgreementPacket.NativeAdmissionFault, receipt.Round, identity, receipt))
                    NativeApiLog.Warning(log, "Native simulation admission failure could not be sent to a multiplayer peer.");
        }

        internal static void Initialize(ManualLogSource logger)
        {
            log = logger;
            channel = ApiShared.ForMod(APISharedPlugin.PluginGuid).Network.RegisterStableMessage<SimulationAgreementPacket>(
                "simulation-capability-agreement", 1, Receive, new MessageChannelOptions<SimulationAgreementPacket> { MaximumBodyBytes = 8192 });
            if (!LobbyLaunchGuards.TryRegisterReadiness(APISharedPlugin.PluginGuid, "simulation-capability-agreement", Guard, out string error))
                throw new InvalidOperationException(error);
            if (!ApiShared.Current.TryGetLobbyState(APISharedPlugin.PluginGuid, out var state, out var diagnostic) ||
                !state.TryRegisterObserver("simulation-capability-agreement", Observe, out diagnostic))
                throw new InvalidOperationException(diagnostic?.Reason ?? "Simulation capability lobby state unavailable.");
            if (!ApiShared.Current.TryGetMissionLifecycle(APISharedPlugin.PluginGuid, out var lifecycle, out diagnostic) ||
                !lifecycle.TryRegisterObserver("simulation-capability-agreement", null,
                    note => Retire(note.Context.SessionId), null, out diagnostic))
                throw new InvalidOperationException(diagnostic?.Reason ?? "Simulation capability mission lifecycle unavailable.");
        }

        private static bool HasAgreementParticipants => Features.Count != 0 ||
            AiBuildingAccessExemptions.CaptureRequested()?.Digest != null;

        private static string CaptureManifest(AiBuildingAccessSelection aiBuildingAccess, bool restarting = false)
        {
            string manifest = string.Join(";", Features.Select(item =>
                item.Key + "=" + (item.Required ? "r" : "o") +
                ((restarting && item.ReadyOnRestart != null ? item.ReadyOnRestart() : item.Ready()) ? "1" : "0")));
            string accessKey = SimulationAgreementPolicy.AiBuildingAccessKey(aiBuildingAccess?.Digest);
            if (accessKey == null) return manifest;
            return (manifest.Length == 0 ? "" : manifest + ";") + accessKey +
                (AiBuildingAccessExemptions.IsAvailable ? "=o1" : "=o0");
        }

        // Freeze only when a resolved multiplayer roster can actually capture a manifest.
        private static void FreezeResyncCohort()
        {
            if (manifestCaptured) return;
            manifestCaptured = true;
            if (resyncCohort == null) return;
            try
            {
                string digest = freezeResyncManifest();
                if (!SimulationAgreementPolicy.IsResyncDigest(digest))
                    throw new InvalidOperationException("Invalid resync cohort manifest digest.");
                resyncDigest = digest;
            }
            catch (Exception error)
            {
                NativeApiLog.Error(log, "Could not freeze the multiplayer resync manifest: " + error);
            }
            resyncCohort.Key += resyncDigest ?? new string('0', 64);
            freezeResyncManifest = null;
        }

        private static void Observe(LobbyStateSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.LobbyId.HasValue && snapshot.PreserveForMapTransition) return;
            roster = snapshot;
            Refresh();
        }

        private static void Refresh()
        {
            if (channel == null) return;
            ulong currentHost = 0, currentSelf = 0;
            string key = "";
            if (roster?.LobbyId != null && !roster.HasUnresolvedPlayers && roster.Error.Length == 0 &&
                roster.Players.TryGetValue(roster.LocalPlayerId, out currentSelf))
            {
                currentHost = SteamMatchmaking.GetLobbyOwner(new CSteamID(roster.LobbyId.Value)).m_SteamID;
                if (roster.Players.Values.Contains(currentHost))
                    key = string.Join(",", roster.Players.OrderBy(item => item.Key).Select(item =>
                        item.Key.ToString(CultureInfo.InvariantCulture) + ":" + item.Value.ToString(CultureInfo.InvariantCulture)));
            }
            if (key.Length != 0) FreezeResyncCohort();
            var aiBuildingAccess = AiBuildingAccessExemptions.CaptureRequested();
            if (Features.Count == 0 && aiBuildingAccess?.Digest == null && localManifest.Length == 0) return;
            string manifest = key.Length != 0 || resyncCohort == null ? CaptureManifest(aiBuildingAccess) : "";
            bool rosterChanged = key != rosterKey || currentHost != host || currentSelf != self ||
                roster?.LobbyId != observedLobby;
            if (rosterChanged || manifest != localManifest)
            {
                if (rosterChanged) round = 0;
                observedLobby = roster?.LobbyId;
                rosterKey = key;
                host = currentHost;
                self = currentSelf;
                localManifest = manifest;
                proposal = accepted = null;
                rejectedDecision = null;
                Reports.Clear();
                Acknowledged.Clear();
                if (key.Length != 0 && host == self) BeginRound();
                else if (key.Length != 0) Send(host, SimulationAgreementPacket.Hello, 0, "");
            }
        }

        private static ulong? observedLobby;

        private static void BeginRound()
        {
            round = Math.Max(nextRound + 1, DateTime.UtcNow.Ticks);
            nextRound = round;
            proposal = accepted = null;
            Reports.Clear();
            Acknowledged.Clear();
            Reports[self] = localManifest;
            DeferRetry();
            foreach (ulong peer in roster.Players.Values)
                if (peer != self) Send(peer, SimulationAgreementPacket.Challenge, round, "");
            if (roster.Players.Count == 1) TryPropose(false);
        }

        private static LobbyLaunchGuardResult Guard(LobbyLaunchGuardContext context)
        {
            if (!context.RequiresPeerAgreement) return default;
            if (context.Operation == LobbyLaunchOperation.Ready) { Refresh(); return default; }
            return EvaluateStart();
        }

        // File acknowledgement on the client itself requires the simulation decision.
        // Drive the existing exchange while the host still awaits those file acknowledgements.
        internal static LobbyLaunchGuardResult AdvancePreparedSaveExchange(ulong lobbyId)
        {
            if (!HasAgreementParticipants) return default;
            if (roster?.LobbyId != lobbyId)
                return Waiting("Simulation capability agreement is waiting for the multiplayer roster.");
            var result = EvaluateStart(allowMissingReports: false);
            // Host save settings can be published before the client receives them. Let that
            // existing exchange converge; release still requires a matching, acknowledged list.
            return result.Reason == SimulationAgreementPolicy.AiBuildingAccessMismatch ? Waiting(result.Reason) : result;
        }

        private static LobbyLaunchGuardResult EvaluateStart(bool allowMissingReports = true)
        {
            if (!HasAgreementParticipants) return default;
            Refresh();
            if (rosterKey.Length == 0) return Waiting("Simulation capability agreement is waiting for the multiplayer roster.");
            if (host != self)
            {
                if (accepted != null && accepted.Round != consumedRound) return default;
                return rejectedDecision != null
                    ? new LobbyLaunchGuardResult(LobbyLaunchGuardState.Rejected, rejectedDecision)
                    : Waiting("Waiting for the host's simulation capability agreement.");
            }

            if (round == 0 || round == consumedRound) BeginRound();
            var result = TryPropose(allowMissingReports);
            RetryOutstanding();
            if (proposal == null) return result;
            if (Acknowledged.Count != proposal.Peers.Length)
                return Waiting("Waiting for every player to acknowledge the simulation capability agreement.");
            accepted = proposal;
            return default;
        }

        private static LobbyLaunchGuardResult Waiting(string reason) =>
            new LobbyLaunchGuardResult(LobbyLaunchGuardState.Waiting, reason);

        private static void DeferRetry() => retryAfter = Stopwatch.GetTimestamp() + Stopwatch.Frequency;

        private static void RetryOutstanding()
        {
            if (Stopwatch.GetTimestamp() < retryAfter) return;
            DeferRetry();
            foreach (ulong peer in roster.Players.Values)
            {
                if (!Reports.ContainsKey(peer)) Send(peer, SimulationAgreementPacket.Challenge, round, "");
                if (proposal != null && !Acknowledged.Contains(peer))
                    Send(peer, SimulationAgreementPacket.Decision, round, proposal.Enabled);
            }
        }

        private static LobbyLaunchGuardResult TryPropose(bool allowMissing)
        {
            if (proposal != null) return default;
            if (!SimulationAgreementPolicy.TryDecide(localManifest, roster.Players.Values.Select(peer =>
                Reports.TryGetValue(peer, out string manifest) ? manifest : null), out string enabled, out string reason, out bool waiting))
                return new LobbyLaunchGuardResult(waiting ? LobbyLaunchGuardState.Waiting : LobbyLaunchGuardState.Rejected, reason);
            if (!allowMissing && Reports.Count != roster.Players.Count)
                return Waiting("Waiting for all players to report simulation capabilities.");
            proposal = CreateReceipt(enabled);
            Acknowledged.Add(self);
            DeferRetry();
            foreach (ulong peer in proposal.Peers)
                if (peer != self) Send(peer, SimulationAgreementPacket.Decision, round, enabled);
            return default;
        }

        private static void Receive(NetworkMessage<SimulationAgreementPacket> message)
        {
            var packet = message.Packet;
            if (packet == null || !HasAgreementParticipants && Volatile.Read(ref world) == null) return;
            if (packet.Operation == SimulationAgreementPacket.Fault || packet.Operation == SimulationAgreementPacket.NativeAdmissionFault)
            {
                var active = Volatile.Read(ref world);
                var context = MissionLifecycleService.ActiveContext;
                ulong sender = message.SenderSteamId;
                bool nativeAdmissionFault = packet.Operation == SimulationAgreementPacket.NativeAdmissionFault;
                if (!nativeAdmissionFault)
                {
                    string detailsLog = RecordPeerFaultDetails(active, context?.SessionId, packet, sender);
                    if (detailsLog != null)
                    {
                        NativeApiLog.Warning(log, detailsLog + " " + FaultContext(active, context));
                        return;
                    }
                }
                if (MatchesBoundFault(active, context?.SessionId, packet, sender))
                {
                    if (Interlocked.Exchange(ref active.Faulted, 1) == 0)
                    {
                        bool recoveryQueued = nativeAdmissionFault && MissionLifecycleService.QueueAiBuildingAccessLaunchRecovery(
                            active.Session, active.PreparationToken, NativeAdmissionFaultReason);
                        string diagnostic = nativeAdmissionFault ? NativeAdmissionFaultReason : PeerStopDiagnostic(active, sender);
                        if (!nativeAdmissionFault)
                            NativeApiLog.Error(log, "SIMULATION_FAULT_REMOTE_STOP " + diagnostic + " " + FaultContext(active, context));
                        Economy.WorkerProductionWorldSafety.Fault(diagnostic, showMessage: nativeAdmissionFault && !recoveryQueued);
                    }
                }
                else if (nativeAdmissionFault)
                    RejectPendingNativeAdmission(packet, message.SenderSteamId);
                return;
            }

            Refresh();
            if (rosterKey.Length == 0 || packet.Lobby != observedLobby || packet.Roster != rosterKey ||
                !roster.Players.Values.Contains(message.SenderSteamId)) return;
            if (host == self)
            {
                if (message.SenderSteamId == self) return;
                if (packet.Operation == SimulationAgreementPacket.Hello)
                {
                    if (proposal != null) BeginRound();
                    else Send(message.SenderSteamId, SimulationAgreementPacket.Challenge, round, "");
                }
                else if (packet.Round == round && packet.Operation == SimulationAgreementPacket.Report)
                {
                    if (proposal != null && (Reports.TryGetValue(message.SenderSteamId, out string previous)
                        ? previous != packet.Data
                        : SimulationAgreementPolicy.HaveDifferentAiBuildingAccessReports(localManifest, packet.Data)))
                    {
                        BeginRound();
                        return;
                    }
                    Reports[message.SenderSteamId] = packet.Data;
                    TryPropose(false);
                }
                else if (packet.Round == round && packet.Operation == SimulationAgreementPacket.Acknowledge &&
                         proposal != null && proposal.Enabled == packet.Data)
                {
                    Acknowledged.Add(message.SenderSteamId);
                    if (Acknowledged.Count == proposal.Peers.Length) accepted = proposal;
                }
                return;
            }

            if (message.SenderSteamId != host || packet.Round < round) return;
            if (packet.Operation == SimulationAgreementPacket.Challenge)
            {
                if (packet.Round > round) { accepted = null; rejectedDecision = null; }
                round = packet.Round;
                Send(host, SimulationAgreementPacket.Report, round, localManifest);
            }
            else if (packet.Operation == SimulationAgreementPacket.Decision && packet.Round == round)
            {
                if (accepted != null && accepted.Enabled != packet.Data) return;
                if (!SimulationAgreementPolicy.Accepts(localManifest, packet.Data))
                {
                    rejectedDecision = SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(localManifest, packet.Data)
                        ? "The host's simulation capability decision differs from the local capabilities."
                        : SimulationAgreementPolicy.AiBuildingAccessMismatch;
                    return;
                }
                rejectedDecision = null;
                if (Send(host, SimulationAgreementPacket.Acknowledge, round, packet.Data))
                    accepted = CreateReceipt(packet.Data);
            }
        }

        internal static string RecordPeerFaultDetails(Attempt active, long? mission, SimulationAgreementPacket packet, ulong sender)
        {
            var receipt = active?.Decision;
            if (packet.Operation != SimulationAgreementPacket.Fault || !MatchesReceipt(receipt, packet, sender) ||
                mission != active.Session || sender == receipt.Local)
                return null;

            string details = SimulationAgreementPolicy.ReadFaultDetails(active.Epoch, packet.Data);
            if (details == null) return null;
            var reports = active.PeerFaultDetails ?? (active.PeerFaultDetails = new Dictionary<ulong, string>());
            if (reports.ContainsKey(sender)) return null;
            reports.Add(sender, details);
            return $"SIMULATION_FAULT_PEER_DETAILS {FaultReference(active, sender)} {details}";
        }

        internal static string PeerStopDiagnostic(Attempt active, ulong sender)
        {
            string details = "details=unavailable; see the reporting peer's BepInEx/LogOutput.log";
            if (active.PeerFaultDetails != null && active.PeerFaultDetails.TryGetValue(sender, out string reported))
                details = reported;
            return $"A multiplayer peer reported a simulation capability fault. {FaultReference(active, sender)} {details}";
        }

        internal static bool MatchesBoundFault(Attempt active, long? mission, SimulationAgreementPacket packet, ulong sender)
        {
            var receipt = active?.Decision;
            if (!MatchesReceipt(receipt, packet, sender) || mission != active.Session) return false;
            if (packet.Operation == SimulationAgreementPacket.NativeAdmissionFault)
                return sender != receipt.Local && SimulationAgreementPolicy.MatchesNativeAdmissionFault(
                    packet.Data, active.Epoch, active.PreparationToken);
            return packet.Operation == SimulationAgreementPacket.Fault &&
                packet.Data == active.Epoch.ToString(CultureInfo.InvariantCulture);
        }

        private static bool MatchesReceipt(Receipt receipt, SimulationAgreementPacket packet, ulong sender) =>
            receipt != null && packet.Lobby == receipt.Lobby && packet.Round == receipt.Round &&
            packet.Roster == receipt.Roster && receipt.Peers.Contains(sender);

        private static void RejectPendingNativeAdmission(SimulationAgreementPacket packet, ulong sender)
        {
            var receipt = accepted;
            string token = PendingFaultToken(receipt, consumedRound, packet, sender);
            var lobby = Platform_Multiplayer.Instance?.activeLobby;
            if (token == null || lobby?.id.m_SteamID != receipt.Lobby || lobby.isHost != (receipt.Local == receipt.Host) ||
                SteamMatchmaking.GetLobbyOwner(lobby.id).m_SteamID != receipt.Host ||
                !LobbyReadinessSupport.ObservedHumans(lobby).SequenceEqual(receipt.Peers.OrderBy(peer => peer))) return;
            // The sender also uses the normal coordinator cancellation. Handle both
            // sides of the transition here so a local native start cannot run between
            // ignoring the admission fault and receiving that separate cancellation.
            if (!SavegameLoadCoordinator.RejectNativeAdmission(token, NativeAdmissionFaultReason, receivedFromPeer: true))
                MapRecordLoadCoordinator.RejectNativeAdmission(token, NativeAdmissionFaultReason, receivedFromPeer: true);
        }

        internal static string PendingFaultToken(Receipt receipt, long consumed, SimulationAgreementPacket packet, ulong sender)
        {
            return packet.Operation == SimulationAgreementPacket.NativeAdmissionFault && MatchesReceipt(receipt, packet, sender) &&
                sender != receipt.Local && receipt.Round != consumed
                ? SimulationAgreementPolicy.FirstAdmissionFaultToken(packet.Data)
                : null;
        }

        private static Receipt CreateReceipt(string enabled) => new Receipt
        {
            Lobby = roster.LobbyId.Value, Host = host, Local = self, Roster = rosterKey, Round = round,
            Enabled = enabled, LobbyPlayers = roster.Players, Peers = roster.Players.Values.ToArray()
        };

        private static bool Send(ulong peer, int operation, long epoch, string data, Receipt receipt = null)
        {
            ulong lobby = receipt?.Lobby ?? observedLobby.GetValueOrDefault();
            if (lobby == 0 || epoch < 0) return false;
            var result = channel.SendToSteamPeer(new SimulationAgreementPacket
            {
                Lobby = lobby, Roster = receipt?.Roster ?? rosterKey, Round = epoch, Operation = operation, Data = data
            }, peer);
            return result.Submitted;
        }

        internal static Attempt PrepareAttempt(long? restartedFrom, string preparationToken)
        {
            var previous = Volatile.Read(ref world);
            var decision = restartedFrom.HasValue
                ? previous != null && restartedFrom == previous.Session && Volatile.Read(ref previous.Faulted) == 0
                    ? previous.Decision : null
                : accepted?.Round == consumedRound ? null : accepted;
            return decision == null ? null : new Attempt
            {
                Decision = decision, Epoch = restartedFrom.HasValue ? previous.Epoch + 1 : 1,
                PreparationToken = restartedFrom.HasValue ? previous.PreparationToken : preparationToken,
                AiBuildingAccess = restartedFrom.HasValue ? previous.AiBuildingAccess : null,
                AiBuildingAccessCaptured = restartedFrom.HasValue
            };
        }

        internal static string Admit(MissionContext context, Attempt attempt, out bool aiBuildingAccessRejected)
        {
            aiBuildingAccessRejected = false;
            if (!HasAgreementParticipants && attempt?.Decision == null) return null;
            if (!context.Mode.IsRealMultiplayer) { Retire(); return null; }
            Receipt decision = attempt?.Decision;
            if (decision == null)
                return "The multiplayer simulation capability agreement is missing or has changed.";
            try
            {
                if (!attempt.AiBuildingAccessCaptured)
                {
                    attempt.AiBuildingAccess = AiBuildingAccessExemptions.CaptureRequested();
                    attempt.AiBuildingAccessCaptured = true;
                }
                string manifest = CaptureManifest(attempt.AiBuildingAccess, attempt.Epoch > 1);
                var enabled = new HashSet<string>(decision.Enabled.Split(';'), StringComparer.Ordinal);
                string accessKey = SimulationAgreementPolicy.AiBuildingAccessKey(attempt.AiBuildingAccess?.Digest);
                if (!SimulationAgreementPolicy.Accepts(manifest, decision.Enabled))
                {
                    bool matchingRules = SimulationAgreementPolicy.MatchesAiBuildingAccessDecision(manifest, decision.Enabled);
                    aiBuildingAccessRejected = !matchingRules || enabled.Contains(accessKey) && !AiBuildingAccessExemptions.IsAvailable;
                    return matchingRules
                        ? "Local simulation capability readiness changed after the multiplayer agreement."
                        : SimulationAgreementPolicy.AiBuildingAccessMismatch;
                }
                if (enabled.Any(key => key.Length != 0 && !SimulationAgreementPolicy.IsVanillaAiBuildingAccessDecision(key)) &&
                    !Economy.WorkerProductionWorldSafety.IsAvailable)
                    return "The multiplayer simulation safety boundary is unavailable.";
                foreach (var feature in Features) feature.Apply(enabled.Contains(feature.Key));
                attempt.ResyncCohortEnabled = resyncCohort != null && enabled.Contains(resyncCohort.Key);
                attempt.AiBuildingAccessEnabled = enabled.Contains(accessKey);
            }
            catch (Exception error)
            {
                Retire();
                return "Multiplayer simulation capability activation failed: " + error.Message;
            }
            attempt.Session = context.SessionId;
            Volatile.Write(ref world, attempt);
            consumedRound = decision.Round;
            return null;
        }

        // Native callbacks read a managed publication only. The cohort is already required
        // during the window before Vanilla makes the final slot mapping visible on Unity.
        internal static bool IsResyncCohortAdmitted => Volatile.Read(ref world)?.ResyncCohortEnabled == true;

        internal static AdmittedResyncWorld GetAdmittedResyncWorld()
        {
            var active = Volatile.Read(ref world);
            if (active == null || Volatile.Read(ref active.Faulted) != 0) return null;
            return Volatile.Read(ref active.ResyncWorld);
        }

        internal static bool IsAdmittedResyncWorldCurrent(AdmittedResyncWorld snapshot) =>
            snapshot != null && ReferenceEquals(snapshot, GetAdmittedResyncWorld());

        internal static AdmittedResyncWorld TryBindAdmittedResyncWorld()
        {
            if (!UnityMainThreadDispatch.IsMainThread) return null;
            var active = Volatile.Read(ref world);
            if (active == null || !active.ResyncCohortEnabled || Volatile.Read(ref active.Faulted) != 0) return null;
            var bound = Volatile.Read(ref active.ResyncWorld);
            if (bound != null) return bound;

            // A loaded save can change native player slots after admission. Bind the Steam
            // identities from the receipt to Vanilla's active game roster only after remapping.
            Platform_Multiplayer platform = Platform_Multiplayer.Instance;
            if (!HasLiveResyncRoster(platform) ||
                !PlayerIdentityHelper.TryCaptureHumanRoster(out var players, out _) ||
                players.Count != active.Decision.LobbyPlayers.Count) return null;
            foreach (ulong steamId in players.Values)
                if (!active.Decision.Peers.Contains(steamId)) return null;
            var candidate = new AdmittedResyncWorld(active, players, resyncDigest);
            if (!MatchesLiveResyncRoster(platform, candidate) ||
                !ReferenceEquals(active, Volatile.Read(ref world)) || Volatile.Read(ref active.Faulted) != 0) return null;
            Volatile.Write(ref active.ResyncWorld, candidate);
            return IsAdmittedResyncWorldCurrent(candidate) ? candidate : null;
        }

        internal static bool VerifyLiveResyncRoster(AdmittedResyncWorld snapshot)
        {
            if (!UnityMainThreadDispatch.IsMainThread || !IsAdmittedResyncWorldCurrent(snapshot)) return false;
            Platform_Multiplayer platform = Platform_Multiplayer.Instance;
            return HasLiveResyncRoster(platform) && MatchesLiveResyncRoster(platform, snapshot);
        }

        // Reviewed 2026-11-24, intentionally kept: no binding while a lobby is still active. CastlePlanner keeps
        // the lobby during castle selection, but also keeps the game paused, so no desync repair can occur before
        // it leaves the lobby and binding succeeds.
        private static bool HasLiveResyncRoster(Platform_Multiplayer platform) =>
            Platform_Multiplayer.MPGameActive && platform != null &&
            platform.GetActiveLobby() == null && platform.gameMembers != null;

        private static bool MatchesLiveResyncRoster(Platform_Multiplayer platform, AdmittedResyncWorld snapshot)
        {
            if (platform.IsHost != (snapshot.Local == snapshot.Host)) return false;
            int seenSlots = 0, matched = 0;
            foreach (var member in platform.gameMembers)
            {
                if (member == null || member.kicked || member.skirmishAI) continue;
                if (!snapshot.Peers.TryGetValue(member.playerID, out ulong steamId) || steamId != member.steamID ||
                    member.isHost != (steamId == snapshot.Host) || member.isSelf != (steamId == snapshot.Local))
                    return false;
                int slot = 1 << (member.playerID - PlayerSlots.FirstPlayerId);
                if ((seenSlots & slot) != 0) return false;
                seenSlots |= slot;
                matched++;
            }
            return matched == snapshot.Peers.Count;
        }

        internal static void Retire(long sessionId = 0)
        {
            if (sessionId != 0 && sessionId != Volatile.Read(ref world)?.Session) return;
            Volatile.Write(ref world, null);
            foreach (var feature in Features)
                try { feature.Apply(false); }
                catch (Exception error) { NativeApiLog.Error(log, "Could not retire simulation capability " + feature.Key + ": " + error); }
        }
    }

    [MessagePackFormatter(typeof(SimulationAgreementPacketFormatter))]
    internal sealed class SimulationAgreementPacket
    {
        internal const int Hello = 0, Challenge = 1, Report = 2, Decision = 3, Acknowledge = 4, Fault = 5, NativeAdmissionFault = 6;
        internal ulong Lobby;
        internal long Round;
        internal int Operation;
        internal string Roster, Data;
    }

    internal sealed class SimulationAgreementPacketFormatter : IMessagePackFormatter<SimulationAgreementPacket>
    {
        public SimulationAgreementPacketFormatter() { }

        public void Serialize(ref MessagePackWriter writer, SimulationAgreementPacket value, MessagePackSerializerOptions options)
        {
            writer.WriteArrayHeader(6);
            writer.Write(1);
            writer.Write(value.Operation);
            writer.Write(value.Lobby);
            writer.Write(value.Round);
            writer.Write(value.Roster);
            writer.Write(value.Data);
        }

        public SimulationAgreementPacket Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.ReadArrayHeader() != 6 || reader.ReadInt32() != 1)
                throw new InvalidOperationException("Unsupported simulation agreement packet.");
            var packet = new SimulationAgreementPacket
            {
                Operation = reader.ReadInt32(), Lobby = reader.ReadUInt64(), Round = reader.ReadInt64(),
                Roster = reader.ReadString(), Data = reader.ReadString()
            };
            if (packet.Operation < 0 || packet.Operation > SimulationAgreementPacket.NativeAdmissionFault || packet.Round < 0 ||
                packet.Lobby == 0 || packet.Roster == null || packet.Roster.Length > 256 ||
                packet.Data == null || packet.Data.Length > 7000)
                throw new InvalidOperationException("Invalid simulation agreement packet.");
            return packet;
        }
    }
}
