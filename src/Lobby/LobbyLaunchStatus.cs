using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using APIShared.Events;
using APIShared.Internal;
using APIShared.Localization;
using BepInEx.Logging;
using CrusaderDE;
using SHCDESE.API;
using Steamworks;

namespace APIShared.Lobby
{
    /// <summary>Shared, deduplicated lobby chat announcements explaining why a multiplayer lobby cannot start yet.</summary>
    /// <remarks>
    /// Consumers keep their own launch checks and enforcement; this service only explains them. Providers are
    /// permanent owner/ID registrations that run synchronously on the Unity thread in ordinal owner/ID order whenever
    /// a coalesced refresh runs, and only while the local player is in an active Steam multiplayer lobby outside a
    /// mission. Provider exceptions are isolated and logged.
    /// <para>The host publishes the shared summary. Members relay Lobby-scope reasons to the host. Local-scope
    /// reasons remain private and are displayed outside Coop. The existing Coop system hint opens the collapsed
    /// chat. Ordinary player chat keeps its normal behavior.</para>
    /// <para>Shared loading receives one summary after 1.5 seconds. A blocking result can replace the waiting
    /// phase with one actionable summary. Player messages fit within 280 characters and diagnostic reasons stay
    /// in the logs. Outside Coop, the host announces readiness after a stable empty phase.</para>
    /// </remarks>
    public static class LobbyLaunchStatus
    {
        internal const string Marker = "[Mods] ";
        private static readonly OwnedCallbacks<Func<LobbyLaunchStatusQuery, IEnumerable<LobbyLaunchStatusItem>>> Providers =
            new OwnedCallbacks<Func<LobbyLaunchStatusQuery, IEnumerable<LobbyLaunchStatusItem>>>();
        // Only the host publishes the combined automatic launch status.
        private static readonly LobbyLaunchAnnouncementState Broadcast = new LobbyLaunchAnnouncementState();
        private static readonly LobbyLaunchAnnouncementState LocalOnly = new LobbyLaunchAnnouncementState();
        private static readonly LobbyLaunchReceivedLines Received = new LobbyLaunchReceivedLines();
        private static readonly Dictionary<string, (LobbyLaunchStatusItem Item, DateTime? Until)> Notices =
            new Dictionary<string, (LobbyLaunchStatusItem, DateTime? Until)>(StringComparer.Ordinal);
        private static readonly HashSet<string> LoggedProviders = new HashSet<string>(StringComparer.Ordinal);
        private static string noticeScope;
        private static DateTime? preparationWaitingSince;
        private static readonly object TimerGate = new object();
        private static readonly Lazy<ManualLogSource> EarlyAttemptLog =
            new Lazy<ManualLogSource>(() => Logger.CreateLogSource("APIShared.LobbyLaunch"));
        private static ManualLogSource log;
        private static Timer dueTimer;
        private static int refreshQueued;
        private static string lastReceived = string.Empty;
        private static DateTime lastReceivedUtc;

        /// <summary>Whether the service initialized after LibraryLoaded. Registration is possible earlier.</summary>
        public static bool IsAvailable { get; private set; }

        /// <summary>Registers a permanent provider; invalid or duplicate identities return false.</summary>
        /// <remarks>Return the current entries for the queried lobby, or none. Call <see cref="RequestRefresh"/> when an
        /// input of the provider changes; APIShared also refreshes after <see cref="ReportAttempt"/> and when a loading
        /// entry becomes due.</remarks>
        public static bool TryRegisterProvider(string ownerGuid, string registrationId,
            Func<LobbyLaunchStatusQuery, IEnumerable<LobbyLaunchStatusItem>> provider, out string diagnostic) =>
            Providers.TryAdd(ownerGuid, registrationId, provider, out diagnostic);

        /// <summary>Schedules one coalesced refresh on the Unity thread. Safe from any thread; no effect before initialization.</summary>
        public static void RequestRefresh()
        {
            if (!IsAvailable || Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
            if (!UnityMainThreadDispatch.TryEnqueue(Refresh)) Interlocked.Exchange(ref refreshQueued, 0);
        }

        /// <summary>Shows one local system message in the specified active Steam lobby.</summary>
        /// <remarks>Call on the Unity thread after initialization and outside a mission. Returns false if the
        /// lobby changed, local rendering is unavailable, or the text is empty or longer than Vanilla's 300
        /// character limit after flattening line breaks. This call uses Vanilla's normal chat notification and
        /// does not send network messages, record launch status or deduplicate calls. The caller owns timing and
        /// repeat suppression. Rendering failures are logged and return false.</remarks>
        public static bool TryShowLocalSystemMessage(ulong lobbyId, string text)
        {
            if (!IsAvailable || !UnityMainThreadDispatch.IsMainThread || lobbyId == 0) return false;
            try
            {
                return TryGetLobby(out ulong currentLobbyId, out _, out var view) &&
                    TryRenderLocalSystemMessage(lobbyId, currentLobbyId, text,
                        line => LobbyChatPresentation.TryShowLocal(view, line));
            }
            catch (Exception error)
            {
                Report(false, "LOBBY_LOCAL_SYSTEM_CHAT_FAILED: " + error, null);
                return false;
            }
        }

        internal static bool TryRenderLocalSystemMessage(ulong expectedLobbyId, ulong currentLobbyId,
            string text, Func<string, bool> render)
        {
            if (expectedLobbyId == 0 || expectedLobbyId != currentLobbyId || string.IsNullOrWhiteSpace(text)) return false;
            string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return line.Length <= 300 && render(line);
        }

        /// <summary>Reports a Ready/Start command the owner has just rejected.</summary>
        /// <remarks>Call on Unity while the command still belongs to the active lobby. Start rejections and Coop
        /// Ready rejections are collected with active launch statuses. Outside Coop, Ready still reports immediately.
        /// Calls from other threads can log a Start rejection, but need a current Unity lobby to include it in chat.</remarks>
        public static void ReportAttempt(string ownerGuid, LobbyLaunchOperation operation, LobbyLaunchStatusItem item)
        {
            if (item == null || item.Text.Length == 0) return;
            string text = " owner=" + ownerGuid + ", operation=" + operation + ": " + item.Text;
            if (item.Kind == LobbyLaunchStatusKind.Loading)
                NativeApiLog.Info(log ?? EarlyAttemptLog.Value, "LOBBY_LAUNCH_LOADING" + text + " " + item.Detail);
            else WriteAttemptError(log, "LOBBY_LAUNCH_BLOCKED" + text, item.Detail);
            if (!IsAvailable) return;
            // Lobby and chat state belong to the Unity thread; other callers are marshalled without blocking.
            if (!UnityMainThreadDispatch.IsMainThread)
            {
                if (operation == LobbyLaunchOperation.Ready)
                    UnityMainThreadDispatch.TryEnqueue(() => AnnounceAttempt(operation, item, ownerGuid));
                return;
            }
            AnnounceAttempt(operation, item, ownerGuid);
        }

        // Coordinators own timing, attempt identity and repeat suppression. UI delivery
        // is scoped to the same lobby, including after a queued main-thread handoff.
        internal static void ReportPreparationWaiting(ManualLogSource fallback, string text, string detail, ulong lobbyId,
            bool broadcast, bool showLocal)
        {
            NativeApiLog.Info(log ?? fallback, PreparationLogLine("LOBBY_LAUNCH_LOADING", lobbyId, text) +
                (string.IsNullOrEmpty(detail) ? string.Empty : "; " + detail));
            AnnouncePreparation(text, lobbyId, broadcast, showLocal, LobbyLaunchAnnouncementKind.Loading);
        }

        internal static void ReportPreparationBlocked(ManualLogSource fallback, string text, string detail, ulong lobbyId,
            bool broadcast, bool showLocal)
        {
            WriteAttemptError(log ?? fallback, PreparationLogLine("LOBBY_LAUNCH_BLOCKED", lobbyId, text), detail);
            AnnouncePreparation(text, lobbyId, broadcast, showLocal, LobbyLaunchAnnouncementKind.Blocked);
        }

        internal static void ReportPreparationWarning(ManualLogSource fallback, string text, string detail, ulong lobbyId,
            bool broadcast)
        {
            try
            {
                NativeApiLog.Warning(log ?? fallback, PreparationLogLine("LOBBY_LAUNCH_WARNING", lobbyId, text) + "; " + detail);
                if (broadcast && IsAvailable)
                    SendExplicit(lobbyId, LobbyLaunchChat.Format(UiText.Get("LobbyLaunch.RecordWarning"), new[] { text }),
                        DateTime.UtcNow, hostOnly: true);
            }
            catch { /* An advisory report must not affect admission. */ }
        }

        private static string PreparationLogLine(string kind, ulong lobbyId, string text) =>
            kind + " operation=Start, lobby=" + lobbyId + ": " + text;

        private static void AnnouncePreparation(string text, ulong lobbyId, bool broadcast, bool showLocal,
            LobbyLaunchAnnouncementKind kind)
        {
            if (!IsAvailable || lobbyId == 0 || (!broadcast && !showLocal)) return;
            if (UnityMainThreadDispatch.IsMainThread) AnnouncePreparationCore(text, lobbyId, broadcast, kind);
            else UnityMainThreadDispatch.TryEnqueue(() => AnnouncePreparationCore(text, lobbyId, broadcast, kind));
        }

        private static void AnnouncePreparationCore(string text, ulong expectedLobby, bool broadcast, LobbyLaunchAnnouncementKind kind)
        {
            try
            {
                if (!TryGetLobby(out ulong lobbyId, out bool isHost, out var view) || lobbyId != expectedLobby) return;
                var item = new LobbyLaunchStatusItem(text);
                if (item.Text.Length == 0) return;
                string reason = kind == LobbyLaunchAnnouncementKind.Blocked
                    ? item.Text + " " + UiText.Get("LobbyLaunch.TryAgain") : item.Text;
                if (!broadcast || !isHost)
                {
                    // Local preparation errors can contain machine-specific paths. Keep them out of
                    // the relay. Coop already has the existing local error popup and detailed log.
                    if (!FRONT_Multiplayer.coopGame)
                        ShowLocal(view, new[] { LobbyLaunchChat.FormatSummary(Prefix(kind), new[] { reason }) }, DateTime.UtcNow);
                    return;
                }
                RecordNotice(lobbyId, isHost, "preparation", new LobbyLaunchStatusItem(reason,
                    kind == LobbyLaunchAnnouncementKind.Loading ? LobbyLaunchStatusKind.Loading : LobbyLaunchStatusKind.Blocking,
                    null, LobbyLaunchStatusScope.Lobby), kind == LobbyLaunchAnnouncementKind.Loading);
            }
            catch (Exception error) { Report(false, "LOBBY_LAUNCH_ATTEMPT_FAILED: " + error, null); }
        }

        private static void SetNoticeScope(string scope)
        {
            if (noticeScope == scope) return;
            noticeScope = scope;
            Notices.Clear();
            LoggedProviders.Clear();
            preparationWaitingSince = null;
        }

        private static void RecordNotice(ulong lobbyId, bool isHost, string source, LobbyLaunchStatusItem item, bool persistent = false)
        {
            SetNoticeScope(Scope(lobbyId, isHost));
            DateTime now = DateTime.UtcNow;
            Notices[source] = (item, persistent ? (DateTime?)null : now.AddSeconds(4));
            if (source == "preparation") preparationWaitingSince = persistent
                ? preparationWaitingSince ?? now - LobbyLaunchAnnouncementState.LoadingGrace : (DateTime?)null;
            RequestRefresh();
        }

        // Map and save preparation share the same slot because they are mutually exclusive. A terminal
        // report can already have replaced the wait and must remain visible to the next refresh.
        internal static void ClearPreparationWaiting()
        {
            if (!UnityMainThreadDispatch.IsMainThread) return;
            if (Notices.TryGetValue("preparation", out var notice) && notice.Item.Kind == LobbyLaunchStatusKind.Loading)
            {
                Notices.Remove("preparation");
                preparationWaitingSince = null;
                RequestRefresh();
            }
        }

        internal static void WriteAttemptError(ManualLogSource target, string text, string detail)
        {
            // An explicit rejection is one event per attempt. RuntimeHealth throttles repeating background faults.
            try
            {
                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                string line = string.IsNullOrEmpty(detail) ? text : text + "; " + detail;
                (DebugLogHelper.UnwrapServiceLog(target) ?? EarlyAttemptLog.Value).LogError("[" + timestamp + "] " + line.Replace('\r', ' ').Replace('\n', ' '));
            }
            catch { /* Reporting must not interrupt the rejection. */ }
        }

        private static void AnnounceAttempt(LobbyLaunchOperation operation, LobbyLaunchStatusItem item, string owner)
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                if (TryGetLobby(out ulong lobbyId, out bool isHost, out _))
                {
                    if (operation == LobbyLaunchOperation.Start || FRONT_Multiplayer.coopGame)
                    {
                        // Only the host publishes the compact summary; client reasons reach it through the relay.
                        if (isHost) Broadcast.ReopenForAttempt(Scope(lobbyId, isHost), item.Text);
                        RecordNotice(lobbyId, isHost, "attempt/" + owner, item);
                        return;
                    }
                    Broadcast.MarkAnnounced(Scope(lobbyId, isHost), item.Text);
                    LocalOnly.MarkAnnounced(Scope(lobbyId, isHost), item.Text);
                    // A rejected click is always answered, even if another player has just sent the same line.
                    SendExplicit(lobbyId, LobbyLaunchChat.Format(Prefix(LobbyLaunchAnnouncementKind.Blocked) + " (" + OperationText(operation) + ")",
                        new[] { item.Text }), now);
                }
            }
            catch (Exception error) { Report(false, "LOBBY_LAUNCH_ATTEMPT_FAILED: " + error, null); }
            RequestRefresh();
        }

        /// <summary>Whether a received chat text is a launch status announcement sent by this service.</summary>
        public static bool IsAnnouncement(string chatText) =>
            chatText != null && chatText.StartsWith(Marker, StringComparison.Ordinal);

        internal static void Initialize(ManualLogSource logger)
        {
            if (IsAvailable) return;
            log = logger;
            if (!LobbyChatPresentation.TryRegisterSystemMessageRule(APISharedPlugin.PluginGuid, "LobbyLaunchStatus", Classify, out string diagnostic))
                Report(false, "LOBBY_LAUNCH_SYSTEM_RULE unavailable: " + diagnostic, null);
            dueTimer = new Timer(_ => RequestRefresh(), null, Timeout.Infinite, Timeout.Infinite);
            IsAvailable = true;
        }

        private static bool Classify(LobbyChatMessage message)
        {
            if (!IsAnnouncement(message.Message)) return false;
            DateTime now = DateTime.UtcNow;
            Received.Note(message.Message, now);
            RevealCoopChat();
            // Multi-part announcements and duplicate deliveries are logged once.
            if (message.Message != lastReceived || (now - lastReceivedUtc).TotalSeconds >= 2)
            {
                lastReceived = message.Message; lastReceivedUtc = now;
                NativeApiLog.Info(log, "LOBBY_LAUNCH_RECEIVED sender=" + message.Name + ": " + message.Message);
            }
            return true;
        }

        private static void Refresh()
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            try
            {
                if (!TryGetLobby(out ulong lobbyId, out bool isHost, out FRONT_Multiplayer view))
                {
                    Broadcast.Reset();
                    LocalOnly.Reset();
                    Received.Clear();
                    SetNoticeScope(null);
                    LobbyLaunchStatusRelay.Reset();
                    Schedule(null);
                    return;
                }
                var query = new LobbyLaunchStatusQuery(lobbyId, isHost, view);
                string scope = Scope(lobbyId, isHost);
                SetNoticeScope(scope);
                var currentProviderLogs = new HashSet<string>(StringComparer.Ordinal);
                var items = new List<LobbyLaunchStatusItem>();
                foreach (var entry in Providers.Snapshot)
                {
                    try
                    {
                        IEnumerable<LobbyLaunchStatusItem> provided = entry.Callback(query);
                        if (provided == null) continue;
                        foreach (var item in provided)
                        {
                            if (item == null || item.Text.Length == 0) continue;
                            items.Add(item);
                            string detail = "lobby=" + lobbyId + " owner=" + entry.Owner + "/" + entry.Id +
                                " state=" + item.Kind + " " + item.Text + " " + item.Detail;
                            if (currentProviderLogs.Add(detail) && !LoggedProviders.Contains(detail))
                                NativeApiLog.Info(log, "LOBBY_LAUNCH_STATUS " + detail);
                        }
                    }
                    catch (Exception error) { Report(true, "LOBBY_LAUNCH_PROVIDER_FAILED " + entry.Owner + "/" + entry.Id + ": " + error, null); }
                }
                LoggedProviders.Clear();
                LoggedProviders.UnionWith(currentProviderLogs);
                string context = "lobby=" + lobbyId + ", role=" + (isHost ? "host" : "client");
                DateTime now = DateTime.UtcNow;
                foreach (string key in Notices.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToArray())
                    Notices.Remove(key);
                items.AddRange(Notices.Values.Select(entry => entry.Item));
                DateTime? due = Notices.Values.Min(entry => entry.Until);
                var lobby = Platform_Multiplayer.Instance?.activeLobby;
                if (lobby == null || lobby.id.m_SteamID != lobbyId) return;
                if (isHost)
                {
                    try { items.AddRange(LobbyLaunchStatusRelay.ReadHostItems(lobby)); }
                    catch (Exception error) { Report(true, "LOBBY_LAUNCH_RELAY_READ_FAILED: " + error, null); }
                    // An attempted command is not a continuous readiness observation. In particular,
                    // expiry of the notification must not imply that a rejected start is now possible.
                    bool announceReady = !FRONT_Multiplayer.coopGame && Notices.Count == 0;
                    Publish(Broadcast.Observe(scope, items, now, announceReady,
                        out DateTime? stateDue, compact: true, knownLoadingSince: preparationWaitingSince), items, context, lobbyId, null, now);
                    if (stateDue.HasValue && (!due.HasValue || stateDue.Value < due.Value)) due = stateDue;
                }
                else
                {
                    try { LobbyLaunchStatusRelay.PublishClientItems(lobby, items.Where(item => item.Scope == LobbyLaunchStatusScope.Lobby)); }
                    catch (Exception error) { Report(true, "LOBBY_LAUNCH_RELAY_WRITE_FAILED: " + error, null); }
                    if (!FRONT_Multiplayer.coopGame)
                    {
                        Publish(LocalOnly.Observe(scope, items.Where(item => item.Scope == LobbyLaunchStatusScope.Local), now, false,
                            out DateTime? localDue), items, context, lobbyId, view, now);
                        if (localDue.HasValue && (!due.HasValue || localDue.Value < due.Value)) due = localDue;
                    }
                }
                Schedule(due);
            }
            catch (Exception error) { Report(true, "LOBBY_LAUNCH_REFRESH_FAILED: " + error, null); }
        }

        // localView == null sends to the lobby; otherwise the lines are shown only in the local lobby chat.
        private static void Publish(IReadOnlyList<LobbyLaunchAnnouncement> announcements, List<LobbyLaunchStatusItem> items,
            string context, ulong lobbyId, FRONT_Multiplayer localView, DateTime now)
        {
            foreach (LobbyLaunchAnnouncement announcement in announcements)
            {
                if (announcement.Kind == LobbyLaunchAnnouncementKind.Ready)
                    NativeApiLog.Info(log, "LOBBY_LAUNCH_READY " + context);
                else
                    foreach (string text in announcement.Texts)
                    {
                        string detail = string.Join("; ", items.Where(item => item.Text == text && item.Detail.Length != 0)
                            .Select(item => item.Detail).Distinct(StringComparer.Ordinal));
                        if (announcement.Kind == LobbyLaunchAnnouncementKind.Loading)
                            NativeApiLog.Info(log, "LOBBY_LAUNCH_LOADING " + context + ": " + text + (detail.Length == 0 ? "" : "; " + detail));
                        else Report(false, "LOBBY_LAUNCH_BLOCKED " + context + ": " + text, detail);
                    }
                string[] lines = announcement.Kind == LobbyLaunchAnnouncementKind.Ready
                    ? new[] { Marker + UiText.Get("LobbyLaunch.Ready") }
                    : new[] { LobbyLaunchChat.FormatSummary(Prefix(announcement.Kind), announcement.Texts) };
                if (ReferenceEquals(localView, null)) SendExplicit(lobbyId, lines.Where(line => !Received.Contains(line, now)), now, hostOnly: true);
                else ShowLocal(localView, lines, now);
            }
        }

        private static void ShowLocal(FRONT_Multiplayer view, IEnumerable<string> lines, DateTime now, bool deduplicate = true)
        {
            try
            {
                foreach (string line in lines)
                {
                    if (deduplicate && Received.Contains(line, now)) continue;
                    if (LobbyChatPresentation.TryShowLocal(view, line)) RevealCoopChat();
                    else Report(false, "LOBBY_LAUNCH_LOCAL_UNAVAILABLE: " + line, null);
                }
            }
            catch (Exception error)
            {
                LocalOnly.Reset();
                Report(false, "LOBBY_LAUNCH_LOCAL_FAILED: " + error, null);
            }
        }

        // Coop lobbies collapse their chat by default and only flag new messages. An announcement opens it exactly like
        // Vanilla's "ChatToggle" button (visible flag set, new-message flag cleared). Where Vanilla offers no Coop
        // chat (Show_CoopConnectedChat false), nothing changes.
        private static void RevealCoopChat()
        {
            try
            {
                MainViewModel model = MainViewModel.Instance;
                if (!FRONT_Multiplayer.coopGame || ReferenceEquals(model, null) || !model.Show_CoopConnectedChat ||
                    model._show_CoopConnectedChatVisible) return;
                model.Show_CoopConnectedChatVisible = true;
                model.CoopNewChatVis = false;
            }
            catch (Exception error) { Report(false, "LOBBY_LAUNCH_CHAT_REVEAL_FAILED: " + error, null); }
        }

        private static string Scope(ulong lobbyId, bool isHost) => lobbyId + (isHost ? ":host" : ":member");

        private static void Schedule(DateTime? dueUtc)
        {
            lock (TimerGate)
            {
                if (dueTimer == null) return;
                long delay = dueUtc.HasValue ? Math.Max(1L, (long)Math.Ceiling((dueUtc.Value - DateTime.UtcNow).TotalMilliseconds)) : Timeout.Infinite;
                dueTimer.Change(delay, Timeout.Infinite);
            }
        }

        private static void SendExplicit(ulong lobbyId, IEnumerable<string> messages, DateTime now, bool hostOnly = false) =>
            LobbyLaunchChat.SendOrShowLocal(messages, message => TrySendExplicit(lobbyId, message, now, hostOnly),
                message =>
                {
                    if (TryGetLobby(out ulong current, out bool isHost, out var view) && current == lobbyId && (!hostOnly || isHost))
                        ShowLocal(view, new[] { message }, now, deduplicate: false);
                });

        private static bool TrySendExplicit(ulong lobbyId, string message, DateTime now, bool hostOnly)
        {
            if (!TryGetLobby(out ulong current, out bool isHost, out _) || current != lobbyId || hostOnly && !isHost) return false;
            // Keep Extender's outbound notification. The Vanilla wrapper discards Steam's
            // result, so explicit system hints call the same Steam method directly.
            try { GameNetworkAPI.Instance.HandleSendLobbyChatMessage(message); }
            catch (Exception error) { Report(false, "LOBBY_LAUNCH_SEND_OBSERVER_FAILED: " + error, null); }
            if (!TryGetLobby(out current, out isHost, out _) || current != lobbyId || hostOnly && !isHost) return false;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(message);
                if (SteamMatchmaking.SendLobbyChatMsg(new CSteamID(lobbyId), bytes, bytes.Length))
                {
                    Received.ExpectEcho(message, now);
                    return true;
                }
                Report(false, "LOBBY_LAUNCH_SEND_FAILED: Steam rejected the lobby system message.", null);
            }
            catch (Exception error) { Report(false, "LOBBY_LAUNCH_SEND_FAILED: " + error, null); }
            return false;
        }

        // Same lobby identity rules as Vanilla's chat: a real Steam lobby, not a local skirmish or single-player Coop.
        private static bool TryGetLobby(out ulong lobbyId, out bool isHost, out FRONT_Multiplayer view)
        {
            lobbyId = 0; isHost = false; view = null;
            if (!MainViewModel.viewModelLoaded || MissionLifecycleService.ActiveContext != null) return false;
            view = MainViewModel.Instance?.FRONTMultiplayer;
            Platform_Multiplayer.MPLobby lobby = ReferenceEquals(view, null) ? null : view.currentLobby;
            if (lobby == null || view.singlePlayerCoop || FRONT_Multiplayer.skirmishGame || lobby.id.m_SteamID == 0 ||
                Platform_Multiplayer.Instance?.activeLobby?.id.m_SteamID != lobby.id.m_SteamID) return false;
            lobbyId = lobby.id.m_SteamID;
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby.id);
            isHost = owner.m_SteamID != 0 && owner == SteamUser.GetSteamID();
            return true;
        }

        private static string Prefix(LobbyLaunchAnnouncementKind kind) => UiText.Get(
            kind == LobbyLaunchAnnouncementKind.Loading ? "LobbyLaunch.Loading" : "LobbyLaunch.Blocked");

        private static string OperationText(LobbyLaunchOperation operation) => UiText.Get(
            operation == LobbyLaunchOperation.Ready ? "LobbyLaunch.Operation.Ready" : "LobbyLaunch.Operation.Start");

        // Long details stay complete: the shared health ledger bounds one detail to 4096 characters.
        private static void Report(bool error, string text, string detail)
        {
            string full = string.IsNullOrEmpty(detail) ? text : text + "; " + detail;
            var parts = LobbyLaunchChat.Split(full, 3000);
            for (int index = 0; index < parts.Count; index++)
            {
                string part = (parts.Count == 1 ? "" : "[" + (index + 1) + "/" + parts.Count + "] ") + parts[index];
                if (error) NativeApiLog.Error(log, part); else NativeApiLog.Warning(log, part);
            }
        }
    }
}
