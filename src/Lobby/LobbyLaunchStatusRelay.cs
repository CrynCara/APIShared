using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using APIShared.Internal;
using Steamworks;

namespace APIShared.Lobby
{
    // Steam attributes each metadata value to a member. These are presentation snapshots only.
    internal static class LobbyLaunchStatusRelay
    {
        private const string EpochKey = "apishared_launch_status_epoch";
        private const string ReportKey = "apishared_launch_status_report";
        private const int MaximumMembers = 8;
        private static Callback<LobbyDataUpdate_t> dataUpdates;
        private static Callback<LobbyChatUpdate_t> memberUpdates;
        private static long trackedLobby;
        private static int membershipChanged;
        private static Platform_Multiplayer.MPLobby observedLobby;
        private static ulong observedOwner;
        private static ulong[] observedMembers = Array.Empty<ulong>();
        private static string epoch, published;

        internal static void EnsureCallbacks()
        {
            if (!UnityMainThreadDispatch.IsMainThread) return;
            if (dataUpdates == null) dataUpdates = Callback<LobbyDataUpdate_t>.Create(update =>
            {
                if (IsTracked(update.m_ulSteamIDLobby)) LobbyLaunchStatus.RequestRefresh();
            });
            if (memberUpdates == null) memberUpdates = Callback<LobbyChatUpdate_t>.Create(update =>
            {
                if (!IsTracked(update.m_ulSteamIDLobby)) return;
                // A leave/rejoin can produce the same final roster. Retire that metadata epoch too.
                Interlocked.Exchange(ref membershipChanged, 1);
                LobbyLaunchStatus.RequestRefresh();
            });
        }

        private static bool IsTracked(ulong lobbyId) =>
            lobbyId != 0 && Volatile.Read(ref trackedLobby) == unchecked((long)lobbyId);

        internal static void Reset()
        {
            Volatile.Write(ref trackedLobby, 0);
            Interlocked.Exchange(ref membershipChanged, 0);
            observedLobby = null;
            observedOwner = 0;
            observedMembers = Array.Empty<ulong>();
            epoch = published = null;
        }

        internal static IEnumerable<LobbyLaunchStatusItem> ReadHostItems(Platform_Multiplayer.MPLobby lobby)
        {
            if (!TryObserve(lobby, out ulong self, out ulong owner) || owner != self || !lobby.isHost)
                return Array.Empty<LobbyLaunchStatusItem>();
            if (epoch == null)
            {
                string candidate = Guid.NewGuid().ToString("N");
                if (!SteamMatchmaking.SetLobbyData(lobby.id, EpochKey, candidate))
                    return Array.Empty<LobbyLaunchStatusItem>();
                epoch = candidate;
            }

            var result = new List<LobbyLaunchStatusItem>();
            foreach (ulong peer in observedMembers)
            {
                if (peer == self) continue;
                string wire = SteamMatchmaking.GetLobbyMemberData(lobby.id, new CSteamID(peer), ReportKey);
                string detail = "peer=" + peer.ToString(CultureInfo.InvariantCulture);
                foreach (LobbyLaunchStatusItem reason in LobbyLaunchStatusReport.Decode(epoch, wire))
                    result.Add(new LobbyLaunchStatusItem(reason.Text, reason.Kind, detail, LobbyLaunchStatusScope.Lobby));
            }
            return result;
        }

        internal static void PublishClientItems(Platform_Multiplayer.MPLobby lobby, IEnumerable<LobbyLaunchStatusItem> items)
        {
            if (!TryObserve(lobby, out ulong self, out ulong owner) || owner == self || lobby.isHost) return;
            string hostEpoch = SteamMatchmaking.GetLobbyData(lobby.id, EpochKey);
            if (!LobbyLaunchStatusReport.IsEpoch(hostEpoch)) return;
            string wire = LobbyLaunchStatusReport.Encode(hostEpoch, items);
            if (string.Equals(published, wire, StringComparison.Ordinal)) return;
            SteamMatchmaking.SetLobbyMemberData(lobby.id, ReportKey, wire);
            published = wire;
        }

        private static bool TryObserve(Platform_Multiplayer.MPLobby lobby, out ulong self, out ulong owner)
        {
            self = owner = 0;
            if (!UnityMainThreadDispatch.IsMainThread || lobby == null || lobby.id.m_SteamID == 0 ||
                Platform_Multiplayer.Instance?.activeLobby?.id.m_SteamID != lobby.id.m_SteamID) return false;
            EnsureCallbacks();
            Volatile.Write(ref trackedLobby, unchecked((long)lobby.id.m_SteamID));
            bool changed = Interlocked.Exchange(ref membershipChanged, 0) != 0;
            if (changed) epoch = published = null;
            ulong[] humans = LobbyReadinessSupport.ObservedHumans(lobby);
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby.id);
            if (count < 2 || count > MaximumMembers || humans.Length != count || humans.Distinct().Count() != count)
            {
                epoch = published = null;
                return false;
            }
            var steam = new ulong[count];
            for (int index = 0; index < count; index++)
                steam[index] = SteamMatchmaking.GetLobbyMemberByIndex(lobby.id, index).m_SteamID;
            Array.Sort(steam);
            if (!humans.SequenceEqual(steam))
            {
                epoch = published = null;
                return false;
            }
            self = SteamUser.GetSteamID().m_SteamID;
            owner = SteamMatchmaking.GetLobbyOwner(lobby.id).m_SteamID;
            if (Array.BinarySearch(humans, self) < 0 || Array.BinarySearch(humans, owner) < 0) return false;
            if (!ReferenceEquals(observedLobby, lobby) || observedOwner != owner || !observedMembers.SequenceEqual(humans))
            {
                observedLobby = lobby;
                observedOwner = owner;
                observedMembers = humans;
                epoch = published = null;
            }
            return true;
        }
    }

    // Only short displayable reasons go over the wire. The origin retains technical log detail.
    internal static class LobbyLaunchStatusReport
    {
        internal const int MaximumWireLength = 768;
        private const int MaximumReasons = 4;
        private const int MaximumReasonLength = 120;
        private const string Version = "1|";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static bool IsEpoch(string value) => value != null && value.Length == 32 &&
            Guid.TryParseExact(value, "N", out Guid parsed) && parsed != Guid.Empty;

        internal static string Encode(string epoch, IEnumerable<LobbyLaunchStatusItem> items)
        {
            if (!IsEpoch(epoch)) throw new ArgumentException("Expected a lobby status epoch.", nameof(epoch));
            var wire = new StringBuilder(Version).Append(epoch);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (LobbyLaunchStatusItem item in (items ?? Enumerable.Empty<LobbyLaunchStatusItem>())
                    .Where(IsShared).OrderBy(item => item.Kind))
            {
                string reason = Sanitize(item.Text);
                if (reason.Length == 0 || seen.Contains(reason)) continue;
                string encoded = Convert.ToBase64String(Utf8.GetBytes(reason));
                if (wire.Length + 2 + encoded.Length > MaximumWireLength) continue;
                wire.Append('|').Append((char)('0' + (int)item.Kind)).Append(encoded);
                seen.Add(reason);
                if (seen.Count == MaximumReasons) break;
            }
            return wire.ToString();
        }

        internal static LobbyLaunchStatusItem[] Decode(string epoch, string wire)
        {
            if (!IsEpoch(epoch) || wire == null || wire.Length > MaximumWireLength)
                return Array.Empty<LobbyLaunchStatusItem>();
            string[] parts = wire.Split('|');
            if (parts.Length < 2 || parts.Length > MaximumReasons + 2 || parts[0] != "1" || parts[1] != epoch)
                return Array.Empty<LobbyLaunchStatusItem>();
            var items = new List<LobbyLaunchStatusItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 2; index < parts.Length; index++)
            {
                string part = parts[index];
                if (part.Length < 2 || part[0] < '0' || part[0] > '2') return Array.Empty<LobbyLaunchStatusItem>();
                string reason;
                try { reason = Sanitize(Utf8.GetString(Convert.FromBase64String(part.Substring(1)))); }
                catch (FormatException) { return Array.Empty<LobbyLaunchStatusItem>(); }
                catch (DecoderFallbackException) { return Array.Empty<LobbyLaunchStatusItem>(); }
                if (reason.Length != 0 && seen.Add(reason))
                    items.Add(new LobbyLaunchStatusItem(reason, (LobbyLaunchStatusKind)(part[0] - '0'), null, LobbyLaunchStatusScope.Lobby));
            }
            return items.ToArray();
        }

        private static bool IsShared(LobbyLaunchStatusItem item) => item != null && item.Scope == LobbyLaunchStatusScope.Lobby &&
            item.Kind >= LobbyLaunchStatusKind.Blocking && item.Kind <= LobbyLaunchStatusKind.Waiting;

        private static string Sanitize(string value)
        {
            var text = new StringBuilder(Math.Min(value.Length, MaximumReasonLength));
            for (int index = 0; index < value.Length && text.Length < MaximumReasonLength; index++)
            {
                char character = value[index];
                if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(value, index) != UnicodeCategory.Format)
                    {
                        if (text.Length + 2 > MaximumReasonLength) break;
                        text.Append(character).Append(value[index + 1]);
                    }
                    index++;
                }
                else if (char.IsWhiteSpace(character)) text.Append(' ');
                else if (!char.IsControl(character) && !char.IsSurrogate(character) &&
                    char.GetUnicodeCategory(character) != UnicodeCategory.Format) text.Append(character);
            }
            return text.ToString().Trim();
        }
    }
}
