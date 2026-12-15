using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using APIShared.Internal;
using APIShared.Lobby;
using BepInEx.Logging;
using SHCDESE.API;
using Steamworks;

namespace APIShared.Networking
{
    // Steam lobby metadata deliberately bypasses the packet registry being verified.
    internal static class PacketRouteAgreement
    {
        private const string RegistrationId = "network-packet-routes";
        private const string RoundKey = "apishared_route_round";
        private const string ReportKey = "apishared_route_report";
        private const string RequiredReportKey = "apishared_route_required";
        private static ManualLogSource log;
        private static Func<PacketRouteKeys> captureStableKeys;
        private static FieldInfo dynamicTable;
        private static FieldInfo dynamicTableLock;
        private static string bindingFailure;
        private static Callback<LobbyDataUpdate_t> dataUpdates;
        private static Callback<LobbyChatUpdate_t> memberUpdates;
        private static Platform_Multiplayer.MPLobby lobbyInstance;
        private static string roundScope, hostRound, publishedReport, publishedRequiredReport, lastError;

        internal static void Initialize(ManualLogSource logger, Func<PacketRouteKeys> stableKeys)
        {
            if (!UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Packet route agreement requires the initialized Unity thread.");
            log = logger ?? throw new ArgumentNullException(nameof(logger));
            captureStableKeys = stableKeys ?? throw new ArgumentNullException(nameof(stableKeys));
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            dynamicTable = typeof(GameNetworkAPI).GetField("_typeToIdRegistry", fields);
            dynamicTableLock = typeof(GameNetworkAPI).GetField("_registryLock", fields);
            if (dynamicTable?.FieldType != typeof(Dictionary<Type, short>) || dynamicTableLock?.FieldType != typeof(object) ||
                !dynamicTable.IsInitOnly || !dynamicTableLock.IsInitOnly)
            {
                bindingFailure = "Script Extender's dynamic packet table could not be verified.";
                NativeApiLog.Error(log, "PACKET_ROUTE_AGREEMENT: " + bindingFailure);
            }
            if (!LobbyLaunchGuards.TryRegisterReadiness(APISharedPlugin.PluginGuid, RegistrationId,
                Guard, out string error, int.MinValue))
                throw new InvalidOperationException(error);
            if (!ApiShared.Current.TryGetLobbyState(APISharedPlugin.PluginGuid, out var observer, out var diagnostic) ||
                !observer.TryRegisterObserver(RegistrationId, ObserveLobby, out diagnostic))
                throw new InvalidOperationException(diagnostic?.Reason ?? "Packet route lobby state is unavailable.");
        }

        private static void ObserveLobby(LobbyStateSnapshot snapshot)
        {
            if (snapshot?.LobbyId == null && snapshot?.PreserveForMapTransition != true)
                Reset(null, null);
            LobbyLaunchStatus.RequestRefresh();
            RefreshAdvertisement();
        }

        private static void OnDataChanged(LobbyDataUpdate_t update) =>
            UnityMainThreadDispatch.TryEnqueue(() =>
            {
                if (Platform_Multiplayer.Instance?.activeLobby?.id.m_SteamID == update.m_ulSteamIDLobby)
                    RefreshAdvertisement();
            });

        private static void OnMembersChanged(LobbyChatUpdate_t update) =>
            UnityMainThreadDispatch.TryEnqueue(() =>
            {
                var lobby = Platform_Multiplayer.Instance?.activeLobby;
                if (lobby?.id.m_SteamID != update.m_ulSteamIDLobby) return;
                if (SteamMatchmaking.GetLobbyOwner(lobby.id).m_SteamID == SteamUser.GetSteamID().m_SteamID)
                    Reset(null, null);
                RefreshAdvertisement();
            });

        private static void RefreshAdvertisement()
        {
            try
            {
                var lobby = Platform_Multiplayer.Instance?.activeLobby;
                if (lobby == null || bindingFailure != null || MissionLifecycleService.HasContext)
                    return;
                EnsureSteamCallbacks();
                if (TryReadHumans(lobby, out ulong[] humans) && humans.Length > 1)
                    TryPublish(lobby, humans, out _, out _);
            }
            catch (Exception error)
            {
                ReportWhenChanged("Could not advertise the packet routes: " + error, null);
            }
        }

        private static void EnsureSteamCallbacks()
        {
            if (dataUpdates == null) dataUpdates = Callback<LobbyDataUpdate_t>.Create(OnDataChanged);
            if (memberUpdates == null) memberUpdates = Callback<LobbyChatUpdate_t>.Create(OnMembersChanged);
        }

        private static LobbyLaunchGuardResult Guard(LobbyLaunchGuardContext context)
        {
            if (!context.RequiresPeerAgreement) return default;
            var lobby = Platform_Multiplayer.Instance?.activeLobby;
            if (lobby == null) return default;
            if (context.Operation == LobbyLaunchOperation.Ready)
            {
                RefreshAdvertisement();
                return default;
            }
            return CheckStart(lobby);
        }

        internal static LobbyLaunchGuardResult CheckStart(Platform_Multiplayer.MPLobby lobby, bool refreshLocalReport = false)
        {
            if (lobby == null || captureStableKeys == null) return default;
            if (!TryReadHumans(lobby, out ulong[] humans))
                return LobbyLaunchGuardResult.Waiting("Waiting for the multiplayer roster before checking packet routes.");
            if (humans.Length <= 1) return default;
            if (bindingFailure != null)
                return LobbyLaunchGuardResult.Rejected(bindingFailure + " Multiplayer packet compatibility could not be checked.");
            EnsureSteamCallbacks();
            if (!TryPublish(lobby, humans, out string epoch, out RouteSnapshot snapshot, refreshLocalReport))
                return LobbyLaunchGuardResult.Waiting("Waiting for the multiplayer packet route check.");
            if (snapshot.Backend != PacketRouteBackend.Ready)
            {
                string reason = BackendReason(snapshot.Backend, "this player");
                ReportWhenChanged(reason, snapshot.Lines);
                return LobbyLaunchGuardResult.Rejected(reason);
            }

            ulong self = SteamUser.GetSteamID().m_SteamID;
            string waiting = null;
            foreach (ulong peer in humans)
            {
                if (peer == self) continue;
                string name = null;
                var member = new CSteamID(peer);
                string advertisement = SteamMatchmaking.GetLobbyMemberData(lobby.id, member, ReportKey);
                string requiredAdvertisement = SteamMatchmaking.GetLobbyMemberData(lobby.id, member, RequiredReportKey);
                switch (PacketRouteAgreementPolicy.ComparePeer(epoch, snapshot.StableDigest, snapshot.LegacyDigest,
                    snapshot.RequiredStableDigest, advertisement, requiredAdvertisement, out PacketRouteBackend backend))
                {
                    case PacketRouteComparison.Waiting:
                        waiting = waiting ?? "Waiting for the packet route report from " + GetPlayerName(peer) + ".";
                        continue;
                    case PacketRouteComparison.StableMismatch:
                        name = "APIShared packet channels differ for " + GetPlayerName(peer) + ". Check installed mods and their protocol versions.";
                        break;
                    case PacketRouteComparison.LegacyMismatch:
                        name = "Script Extender packet IDs differ for " + GetPlayerName(peer) + ". Compare packet routes in both BepInEx logs.";
                        break;
                    case PacketRouteComparison.BackendUnavailable:
                        name = BackendReason(backend, GetPlayerName(peer));
                        break;
                }
                if (name == null) continue;
                var detail = name + " lobby=" + lobby.id.m_SteamID.ToString(CultureInfo.InvariantCulture) +
                    " peer=" + peer.ToString(CultureInfo.InvariantCulture) + " local=" + publishedReport +
                    " remote=" + advertisement + " localRequired=" + publishedRequiredReport + " remoteRequired=" + requiredAdvertisement;
                ReportWhenChanged(detail, snapshot.Lines);
                return LobbyLaunchGuardResult.Rejected(name);
            }
            if (waiting != null) return LobbyLaunchGuardResult.Waiting(waiting);
            lastError = null;
            return default;
        }

        private static bool TryReadHumans(Platform_Multiplayer.MPLobby lobby, out ulong[] humans)
        {
            humans = LobbyReadinessSupport.ObservedHumans(lobby);
            int steamCount = SteamMatchmaking.GetNumLobbyMembers(lobby.id);
            // The managed lobby can lag Steam, especially immediately before ready or after a kick.
            if (steamCount <= 0 || humans.Length != steamCount ||
                humans.Distinct().Count() != humans.Length) return false;
            for (int index = 0; index < steamCount; index++)
                if (Array.BinarySearch(humans, SteamMatchmaking.GetLobbyMemberByIndex(lobby.id, index).m_SteamID) < 0)
                    return false;
            return true;
        }

        private static string GetPlayerName(ulong peer)
        {
            string name = LobbyReadinessSupport.PlayerName(peer).Replace('\r', ' ').Replace('\n', ' ');
            return name.Length <= 80 ? name : name.Substring(0, 80);
        }

        private static string BackendReason(PacketRouteBackend backend, string player) =>
            (backend == PacketRouteBackend.CarrierUnavailable ? "APIShared packet transport" : "APIShared synchronized Chore transport") +
            " is unavailable for " + player + ". Check that player's BepInEx log.";

        private static bool TryPublish(Platform_Multiplayer.MPLobby lobby, ulong[] humans, out string epoch,
            out RouteSnapshot snapshot, bool refreshLocalReport = false)
        {
            epoch = null;
            snapshot = default;
            ulong self = SteamUser.GetSteamID().m_SteamID;
            ulong host = SteamMatchmaking.GetLobbyOwner(lobby.id).m_SteamID;
            if (lobby.id.m_SteamID == 0 || !humans.Contains(self) || !humans.Contains(host)) return false;

            string scope = PacketRouteAgreementPolicy.Digest(new[] { lobby.id.m_SteamID, host }.Concat(humans)
                .Select(value => value.ToString(CultureInfo.InvariantCulture)), sort: false);
            if (!ReferenceEquals(lobby, lobbyInstance) || scope != roundScope) Reset(lobby, scope);
            if (self == host)
            {
                if (hostRound == null)
                {
                    string candidate = Guid.NewGuid().ToString("N");
                    if (!SteamMatchmaking.SetLobbyData(lobby.id, RoundKey, scope + ":" + candidate))
                        return false;
                    hostRound = candidate;
                }
                epoch = hostRound;
            }
            else
            {
                string challenge = SteamMatchmaking.GetLobbyData(lobby.id, RoundKey);
                if (!PacketRouteAgreementPolicy.TryReadChallenge(scope, challenge, out epoch)) return false;
            }

            snapshot = Capture();
            string report = PacketRouteAgreementPolicy.CreateReport(epoch, snapshot.StableDigest, snapshot.LegacyDigest, snapshot.Backend);
            // Older peers can still compare the original full report. Current peers use the
            // correlated required-route report when the full registered route sets differ.
            string requiredReport = PacketRouteAgreementPolicy.CreateRequiredReport(epoch, snapshot.StableDigest, snapshot.RequiredStableDigest);
            if (refreshLocalReport || requiredReport != publishedRequiredReport)
            {
                SteamMatchmaking.SetLobbyMemberData(lobby.id, RequiredReportKey, requiredReport);
                publishedRequiredReport = requiredReport;
            }
            if (refreshLocalReport || report != publishedReport)
            {
                SteamMatchmaking.SetLobbyMemberData(lobby.id, ReportKey, report);
                publishedReport = report;
            }
            return true;
        }

        private static void Reset(Platform_Multiplayer.MPLobby lobby, string scope)
        {
            lobbyInstance = lobby;
            roundScope = scope;
            hostRound = publishedReport = publishedRequiredReport = lastError = null;
        }

        private static RouteSnapshot Capture()
        {
            var network = GameNetworkAPI.Instance;
            object gate = dynamicTableLock.GetValue(network);
            if (gate == null) throw new InvalidOperationException("Script Extender packet table lock is missing.");
            KeyValuePair<Type, short>[] entries;
            lock (gate)
                entries = ((Dictionary<Type, short>)dynamicTable.GetValue(network)).ToArray();

            var legacy = entries.Select(entry => entry.Value.ToString(CultureInfo.InvariantCulture) + "=" +
                entry.Key.Assembly.GetName().Name + "|" + entry.Key.FullName).ToArray();
            return new RouteSnapshot(captureStableKeys(), legacy, StablePacketRuntime.AgreementBackend);
        }

        private static bool ReportWhenChanged(string detail, string[] lines)
        {
            if (detail == lastError) return false;
            lastError = detail;
            NativeApiLog.Error(log, "PACKET_ROUTE_AGREEMENT: " + detail);
            if (lines != null)
                foreach (string line in lines)
                    NativeApiLog.Info(log, "PACKET_ROUTE_LOCAL: " + line);
            return true;
        }

        private readonly struct RouteSnapshot
        {
            internal readonly string StableDigest, LegacyDigest, RequiredStableDigest;
            internal readonly PacketRouteBackend Backend;
            private readonly string[] stable, requiredStable, legacy;

            internal RouteSnapshot(PacketRouteKeys stable, string[] legacy, PacketRouteBackend backend)
            {
                this.stable = stable.All;
                requiredStable = stable.Required;
                this.legacy = legacy;
                StableDigest = PacketRouteAgreementPolicy.Digest(stable.All);
                RequiredStableDigest = PacketRouteAgreementPolicy.Digest(stable.Required);
                LegacyDigest = PacketRouteAgreementPolicy.Digest(legacy);
                Backend = backend;
            }

            internal string[] Lines
            {
                get
                {
                    string[] required = requiredStable;
                    return legacy.OrderBy(line => line, StringComparer.Ordinal)
                        .Concat(stable.Select(line => DescribeRoute(line) +
                            (Array.BinarySearch(required, line, StringComparer.Ordinal) < 0 ? " optional" : ""))).ToArray();
                }
            }

            private static string DescribeRoute(string identity)
            {
                if (!StablePacketKey.TryDecode(Convert.FromBase64String(identity), out var key)) return "stable=" + identity;
                return "stable=" + key.OwnerGuid + "/" + key.RegistrationId + " " + key.Transport +
                    " v" + key.ProtocolVersion.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    internal enum PacketRouteComparison
    {
        Waiting, Match, StableMismatch, LegacyMismatch, BackendUnavailable
    }

    internal enum PacketRouteBackend
    {
        Ready, CarrierUnavailable, ChoreUnavailable
    }

    internal static class PacketRouteAgreementPolicy
    {
        internal static string Digest(IEnumerable<string> lines, bool sort = true)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            using (var hash = SHA256.Create())
            {
                foreach (string line in sort ? lines.OrderBy(line => line, StringComparer.Ordinal) : lines)
                    writer.Write(line);
                writer.Flush();
                stream.Position = 0;
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
        }

        internal static string CreateReport(string epoch, string stable, string legacy, PacketRouteBackend backend) =>
            "2:" + epoch + ":" + stable + ":" + legacy + ":" + (char)('0' + (int)backend);

        internal static string CreateRequiredReport(string epoch, string stable, string requiredStable) =>
            epoch + ":" + stable + ":" + requiredStable;

        internal static bool TryReadChallenge(string scope, string wire, out string epoch)
        {
            epoch = null;
            if (wire == null || wire.Length != 97 || wire[64] != ':' ||
                !wire.StartsWith(scope, StringComparison.Ordinal) || !IsHex(wire, 65, 32)) return false;
            epoch = wire.Substring(65);
            return true;
        }

        internal static PacketRouteComparison Compare(string epoch, string stable, string legacy, string report,
            out PacketRouteBackend backend)
        {
            backend = PacketRouteBackend.Ready;
            if (report == null || report.Length != 166 || report[0] != '2' || report[1] != ':' ||
                report[34] != ':' || report[99] != ':' || !IsHex(report, 35, 64) || !IsHex(report, 100, 64) ||
                report[164] != ':' || report[165] < '0' || report[165] > '2' ||
                string.CompareOrdinal(report, 2, epoch, 0, 32) != 0)
                return PacketRouteComparison.Waiting;
            backend = (PacketRouteBackend)(report[165] - '0');
            if (backend != PacketRouteBackend.Ready) return PacketRouteComparison.BackendUnavailable;
            if (string.CompareOrdinal(report, 100, legacy, 0, 64) != 0) return PacketRouteComparison.LegacyMismatch;
            return string.CompareOrdinal(report, 35, stable, 0, 64) == 0
                ? PacketRouteComparison.Match : PacketRouteComparison.StableMismatch;
        }

        internal static PacketRouteComparison ComparePeer(string epoch, string stable, string legacy, string requiredStable,
            string report, string requiredReport, out PacketRouteBackend backend)
        {
            var result = Compare(epoch, stable, legacy, report, out backend);
            if (result != PacketRouteComparison.StableMismatch) return result;
            // Member data keys can arrive separately. A prior round or another full
            // inventory cannot show that this peer's mandatory routes are compatible.
            if (requiredReport == null || requiredReport.Length != 162 ||
                requiredReport[32] != ':' || requiredReport[97] != ':' ||
                !requiredReport.StartsWith(epoch, StringComparison.Ordinal) ||
                string.CompareOrdinal(requiredReport, 33, report, 35, 64) != 0 ||
                !IsHex(requiredReport, 98, 64))
                return PacketRouteComparison.Waiting;
            return string.CompareOrdinal(requiredReport, 98, requiredStable, 0, 64) == 0
                ? PacketRouteComparison.Match : PacketRouteComparison.StableMismatch;
        }

        private static bool IsHex(string value, int offset, int length)
        {
            for (int i = offset; i < offset + length; i++)
            {
                char digit = value[i];
                if (!(digit >= '0' && digit <= '9' || digit >= 'a' && digit <= 'f')) return false;
            }
            return true;
        }
    }
}
