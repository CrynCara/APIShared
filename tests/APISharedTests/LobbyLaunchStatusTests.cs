using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using APIShared.Internal;
using APIShared.Lobby;
using BepInEx.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APISharedTests
{
    [TestClass]
    public sealed class LobbyLaunchStatusTests
    {
        private static readonly DateTime Start = new DateTime(2026, 10, 26, 17, 31, 13, DateTimeKind.Utc);
        private static LobbyLaunchStatusItem Loading(string text) => new LobbyLaunchStatusItem(text, LobbyLaunchStatusKind.Loading);
        private static LobbyLaunchStatusItem Blocking(string text) => new LobbyLaunchStatusItem(text);

        [TestMethod]
        public void ConsecutiveIdenticalLaunchRejectionsEachLogAnError()
        {
            using (var source = new ManualLogSource("launch-attempt-fixture"))
            {
                var lines = new List<string>();
                source.LogEvent += (_, args) =>
                {
                    Assert.AreEqual(LogLevel.Error, args.Level);
                    lines.Add(args.Data.ToString());
                };
                // The game passes a service proxy that normally routes errors through RuntimeHealth.
                var runtimeLogger = DebugLogHelper.ForExternalCode(source);
                Assert.AreNotSame(source, runtimeLogger);
                LobbyLaunchStatus.WriteAttemptError(runtimeLogger, "blocked", "phase=test");
                LobbyLaunchStatus.WriteAttemptError(runtimeLogger, "blocked", "phase=test");
                Assert.AreEqual(2, lines.Count);
                Assert.IsTrue(lines.All(line => Regex.IsMatch(line,
                    @"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}\] blocked; phase=test$")));
            }
        }

        [TestMethod]
        public void ExplicitChatRendersOnlyThePartsSteamRejectedLocally()
        {
            string[] parts = LobbyLaunchChat.Format("Start blocked", new[] { new string('x', 400) });
            Assert.AreEqual(2, parts.Length);
            var tried = new List<string>();
            var local = new List<string>();
            LobbyLaunchChat.SendOrShowLocal(parts, text =>
            {
                tried.Add(text);
                return tried.Count == 1;
            }, local.Add);
            CollectionAssert.AreEqual(parts, tried);
            CollectionAssert.AreEqual(new[] { parts[1] }, local);
            Assert.IsTrue(local.All(LobbyLaunchStatus.IsAnnouncement));
        }

        [TestMethod]
        public void LocalSystemMessageOnlyRendersValidTextForTheExpectedLobby()
        {
            var lines = new List<string>();
            bool Render(string line)
            {
                lines.Add(line);
                return true;
            }

            Assert.IsFalse(LobbyLaunchStatus.TryRenderLocalSystemMessage(42, 43, "stale hint", Render));
            Assert.IsFalse(LobbyLaunchStatus.TryRenderLocalSystemMessage(0, 0, "no lobby", Render));
            Assert.IsFalse(LobbyLaunchStatus.TryRenderLocalSystemMessage(42, 42, "\r\n", Render));
            Assert.IsFalse(LobbyLaunchStatus.TryRenderLocalSystemMessage(42, 42, new string('a', 301), Render));
            Assert.IsTrue(LobbyLaunchStatus.TryRenderLocalSystemMessage(42, 42, " Update\nready ", Render));
            CollectionAssert.AreEqual(new[] { "Update ready" }, lines);
            Assert.IsFalse(LobbyLaunchStatus.TryRenderLocalSystemMessage(42, 42, "unavailable", _ => false));
        }

        // Host perspective: the host is the only participant that announces "ready".
        private static IReadOnlyList<LobbyLaunchAnnouncement> Observe(LobbyLaunchAnnouncementState state, double seconds,
            params LobbyLaunchStatusItem[] items) => state.Observe("lobby", items, Start.AddSeconds(seconds), true, out _);

        [TestMethod]
        public void SharedCoopSummarySurvivesHandoffAndReportsOneTerminalOutcome()
        {
            var state = new LobbyLaunchAnnouncementState();
            IReadOnlyList<LobbyLaunchAnnouncement> At(double seconds, params LobbyLaunchStatusItem[] items) =>
                state.Observe("coop", items, Start.AddSeconds(seconds), false, out _, compact: true);

            Assert.AreEqual(0, At(0, Loading("Trail acknowledgement")).Count);
            Assert.AreEqual(0, At(0.3, Loading("Trail acknowledgement"), Loading("Packages")).Count);
            CollectionAssert.AreEqual(new[] { "Trail acknowledgement", "Packages" },
                At(1.5, Loading("Trail acknowledgement"), Loading("Packages"), Loading("Packages")).Single().Texts);
            Assert.AreEqual(0, At(2, Loading("AIV transfer")).Count);
            Assert.AreEqual(0, At(30, Loading("AIV transfer")).Count, "only actual timeout can report a block");
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, At(31, Blocking("AIV timed out"), Loading("Packages")).Single().Kind);
            Assert.AreEqual(0, At(32, Blocking("AIV timed out again"), Loading("Packages")).Count);
            Assert.AreEqual(0, At(34).Count, "automatic Coop handoff does not announce ready");
        }

        [TestMethod]
        public void SummaryIsOneFlattenedLineAndRetainsBothShortReasons()
        {
            string line = LobbyLaunchChat.FormatSummary("Please wait", new[] { "Trail ACK", "AIV\ntransfer", "Trail ACK" });
            Assert.AreEqual("[Mods] Please wait: Trail ACK · AIV transfer", line);
            string longLine = LobbyLaunchChat.FormatSummary("Please wait", new[] { string.Concat(Enumerable.Repeat("🐍", 180)) });
            Assert.IsTrue(longLine.Length <= 280);
            Assert.IsFalse(char.IsHighSurrogate(longLine[longLine.Length - 2]));
            Assert.IsTrue(longLine.EndsWith("…", StringComparison.Ordinal));
        }

        [TestMethod]
        public void PreparationThatAlreadyWaitedDoesNotPayTheGracePeriodTwice()
        {
            var state = new LobbyLaunchAnnouncementState();
            var result = state.Observe("coop", new[] { Loading("Preparing save") }, Start.AddSeconds(1.5),
                false, out _, compact: true, knownLoadingSince: Start);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Loading, result.Single().Kind);
        }

        [TestMethod]
        public void AnExpiredStartNoticeDoesNotAnnounceReadiness()
        {
            var state = new LobbyLaunchAnnouncementState();
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, state.Observe("lobby", new[] { Blocking("Routes differ") },
                Start, false, out _, compact: true).Single().Kind);
            Assert.AreEqual(0, state.Observe("lobby", Array.Empty<LobbyLaunchStatusItem>(), Start.AddSeconds(4),
                true, out DateTime? due, compact: true).Count);
            Assert.IsNull(due);
        }

        // Regression: after a compact summary, a rejected start with a new reason was only logged.
        [TestMethod]
        public void RejectedAttemptWithNewReasonSendsOneSummaryWhileAutomaticChangesStayCompact()
        {
            var state = new LobbyLaunchAnnouncementState();
            IReadOnlyList<LobbyLaunchAnnouncement> At(double seconds, params LobbyLaunchStatusItem[] items) =>
                state.Observe("lobby", items, Start.AddSeconds(seconds), false, out _, compact: true);

            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, At(0, Blocking("Restart required"), Loading("Packages")).Single().Kind);
            state.ReopenForAttempt("lobby", "Restart required");
            Assert.AreEqual(0, At(1, Blocking("Restart required"), Loading("Packages")).Count, "an announced reason is not repeated");
            state.ReopenForAttempt("lobby", "Packages");
            Assert.AreEqual(0, At(2, Blocking("Restart required"), Loading("Packages")).Count, "a summarized wait is not repeated");

            state.ReopenForAttempt("lobby", "Routes differ");
            var answer = At(3, Blocking("Restart required"), Loading("Packages"), Blocking("Routes differ")).Single();
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, answer.Kind);
            CollectionAssert.AreEqual(new[] { "Restart required", "Routes differ", "Packages" }, answer.Texts);
            state.ReopenForAttempt("lobby", "Routes differ");
            Assert.AreEqual(0, At(4, Blocking("Restart required"), Loading("Packages"), Blocking("Routes differ")).Count);

            // The notice expired: an orphaned attempt does not reopen the summary for an automatic change.
            state.ReopenForAttempt("lobby", "Save missing");
            Assert.AreEqual(0, At(8, Blocking("Restart required")).Count);
            Assert.AreEqual(0, At(9, Blocking("Restart required"), Blocking("Timed out")).Count);

            // The same rejection after its notice expired is answered once again.
            state.ReopenForAttempt("lobby", "Routes differ");
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked,
                At(10, Blocking("Restart required"), Blocking("Routes differ")).Single().Kind);
        }

        [TestMethod]
        public void JoiningPlayerIsAnnouncedAsLoadingAndThenAsReadyWithoutBlockMessages()
        {
            var state = new LobbyLaunchAnnouncementState();
            Assert.AreEqual(0, state.Observe("lobby", new[] { Loading("Loading for: Guest") }, Start, true, out DateTime? due).Count,
                "a loading phase was announced before its grace period");
            Assert.AreEqual(Start + LobbyLaunchAnnouncementState.LoadingGrace, due, "the wait hint was not scheduled");
            var first = Observe(state, 1.5, Loading("Loading for: Guest"));
            Assert.AreEqual(1, first.Count);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Loading, first[0].Kind);
            CollectionAssert.AreEqual(new[] { "Loading for: Guest" }, first[0].Texts);
            Assert.AreEqual(0, Observe(state, 2, Loading("Loading for: Guest")).Count, "an unchanged wait hint was repeated");
            Assert.AreEqual(0, Observe(state, 2.5, Loading("Lord data pending for: Guest")).Count,
                "a changed loading text within the same loading phase was announced again");
            Assert.AreEqual(0, Observe(state, 3).Count, "ready did not wait for a stable empty state");
            var ready = Observe(state, 4.5);
            Assert.AreEqual(1, ready.Count);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Ready, ready[0].Kind);
            Assert.AreEqual(0, Observe(state, 6).Count, "ready was announced twice");
            Assert.AreEqual(0, new LobbyLaunchAnnouncementState().Observe("lobby", new LobbyLaunchStatusItem[0], Start, true, out _).Count,
                "a lobby without previous announcements claimed readiness");
        }

        // Regression for the 2026-10-26 21:44 lobby log: browsing missions produced a "please wait" and a "ready"
        // line per click although each synchronization finished within about a second.
        [TestMethod]
        public void ShortSynchronizationsStaySilent()
        {
            var state = new LobbyLaunchAnnouncementState();
            for (int click = 0; click < 8; click++)
            {
                double at = click * 3;
                Assert.AreEqual(0, Observe(state, at, Loading("Player 2 has not applied the selected Lord data.")).Count);
                Assert.AreEqual(0, Observe(state, at + 0.8, Loading("Player 2 has not applied the selected Lord data.")).Count);
                Assert.AreEqual(0, Observe(state, at + 1.2).Count, "a silent synchronization was followed by a message");
                Assert.AreEqual(0, Observe(state, at + 2.9).Count, "a silent synchronization armed a ready message");
            }
        }

        [TestMethod]
        public void WaitingIsSilentAndPreventsAFalseReadyWhenAPlayerLeaves()
        {
            var state = new LobbyLaunchAnnouncementState();
            var waiting = new LobbyLaunchStatusItem("second player", LobbyLaunchStatusKind.Waiting);
            Assert.AreEqual(0, state.Observe("lobby", new[] { waiting }, Start, true, out DateTime? due).Count, "an obvious wait was announced");
            Assert.IsNull(due, "a waiting entry escalated");
            Assert.AreEqual(0, Observe(state, 60, waiting).Count, "a waiting entry escalated after the loading delay");
            Observe(state, 61, Loading("Loading for: Guest"));
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Loading, Observe(state, 62.5, Loading("Loading for: Guest")).Single().Kind);
            Assert.AreEqual(0, Observe(state, 63, waiting).Count, "a player who left while loading produced a ready message");
            Observe(state, 70, Loading("Loading for: Guest"));
            Assert.AreEqual(0, Observe(state, 72).Count);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Ready, Observe(state, 73.5).Single().Kind);
        }

        [TestMethod]
        public void PersistentLoadingEscalatesOnceAndReportsItsDueTime()
        {
            var state = new LobbyLaunchAnnouncementState();
            state.Observe("lobby", new[] { Loading("Waiting for: Guest") }, Start, true, out DateTime? due);
            Assert.AreEqual(Start + LobbyLaunchAnnouncementState.LoadingGrace, due);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Loading,
                state.Observe("lobby", new[] { Loading("Waiting for: Guest") }, due.Value, true, out due).Single().Kind);
            Assert.AreEqual(Start + LobbyLaunchAnnouncementState.LoadingEscalation, due);
            Assert.AreEqual(0, state.Observe("lobby", new[] { Loading("Waiting for: Guest") }, Start.AddSeconds(19), true, out due).Count);
            var escalated = state.Observe("lobby", new[] { Loading("Waiting for: Guest") }, due.Value, true, out due);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, escalated.Single().Kind);
            Assert.IsNull(due, "an escalated entry kept a timer");
            Assert.AreEqual(0, Observe(state, 40, Loading("Waiting for: Guest")).Count, "escalation repeated");
        }

        [TestMethod]
        public void BlockingEntriesAreDeduplicatedAndReannouncedAfterTheyDisappear()
        {
            var state = new LobbyLaunchAnnouncementState();
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Blocked, Observe(state, 0, Blocking("a"), Blocking("b")).Single().Kind);
            Assert.AreEqual(0, Observe(state, 60, Blocking("b"), Blocking("a")).Count, "reordered entries were repeated");
            var added = Observe(state, 61, Blocking("a"), Blocking("b"), Blocking("c")).Single();
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, added.Texts, "a new entry did not carry the current context");
            Assert.AreEqual(0, Observe(state, 62, Blocking("a")).Count, "a shrinking set produced a message");
            Assert.AreEqual(1, Observe(state, 63, Blocking("a"), Blocking("b")).Count, "a reappearing entry stayed hidden");
            Assert.AreEqual(1, state.Observe("other-lobby", new[] { Blocking("a") }, Start, true, out _).Count, "a new lobby inherited suppression");
        }

        [TestMethod]
        public void RejectedCommandIsNotAnnouncedAgainByTheFollowingRefresh()
        {
            var state = new LobbyLaunchAnnouncementState();
            Observe(state, 0, Blocking("a"));
            state.MarkAnnounced("lobby", "x");
            Assert.AreEqual(0, Observe(state, 1, Blocking("a"), Blocking("x")).Count, "the click reason was sent twice");
            Observe(state, 5);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Ready, Observe(state, 6.5).Single().Kind,
                "the provider entry announced before the click did not end with ready");

            // A member's local view gets the same suppression for the reason it has just sent to the lobby.
            var local = new LobbyLaunchAnnouncementState();
            local.MarkAnnounced("lobby", "x");
            Assert.AreEqual(0, Observe(local, 0, Blocking("x")).Count, "the sent click reason was shown again locally");
        }

        // Regression for the 2026-10-26 lobby log: a rejected Start followed by an empty refresh 4 ms later
        // announced "ready" although the next click was still rejected.
        [TestMethod]
        public void RejectedClickAloneNeverClaimsReadinessAndReadyNeedsAStableEmptyState()
        {
            var state = new LobbyLaunchAnnouncementState();
            state.MarkAnnounced("lobby", "x");
            Assert.AreEqual(0, Observe(state, 0.004).Count, "an empty refresh after a rejected click claimed readiness");
            Assert.AreEqual(0, Observe(state, 30).Count, "a rejected click armed a later ready message");

            Observe(state, 40, Loading("l"));
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Loading, Observe(state, 41.5, Loading("l")).Single().Kind);
            Assert.AreEqual(0, state.Observe("lobby", new LobbyLaunchStatusItem[0], Start.AddSeconds(42), true, out DateTime? due).Count);
            Assert.AreEqual(Start.AddSeconds(42) + LobbyLaunchAnnouncementState.ReadyDelay, due, "the ready check was not scheduled");
            var waiting = new LobbyLaunchStatusItem("partner", LobbyLaunchStatusKind.Waiting);
            Assert.AreEqual(0, Observe(state, 43, waiting).Count);
            Assert.AreEqual(0, Observe(state, 43.6).Count, "a flickering entry did not restart the stable period");
            Assert.AreEqual(0, Observe(state, 44.5).Count, "ready was announced before the restarted period ended");
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Ready, Observe(state, 45.1).Single().Kind);

            // The provider confirms the rejected reason as a short transitional state: no second message with the
            // same reason, but its end is announced because the players saw the reason with their click.
            state.MarkAnnounced("lobby", "Player 2 has not applied the Lord data.");
            Assert.AreEqual(0, Observe(state, 50.01, Loading("Player 2 has not applied the Lord data.")).Count,
                "the rejected reason was repeated as a wait hint");
            Assert.AreEqual(0, Observe(state, 50.3).Count);
            Assert.AreEqual(LobbyLaunchAnnouncementKind.Ready, Observe(state, 51.8).Single().Kind,
                "the end of the confirmed reason was not announced");
        }

        [TestMethod]
        public void MembersAnnounceTheirEntriesButNeverReady()
        {
            var state = new LobbyLaunchAnnouncementState();
            Assert.AreEqual(1, state.Observe("lobby", new[] { Blocking("restart required") }, Start, false, out _).Count);
            Assert.AreEqual(0, state.Observe("lobby", new LobbyLaunchStatusItem[0], Start.AddSeconds(1), false, out DateTime? due).Count);
            Assert.AreEqual(0, state.Observe("lobby", new LobbyLaunchStatusItem[0], Start.AddSeconds(60), false, out _).Count,
                "a lobby member announced ready for the whole lobby");
            Assert.IsNull(due, "a member scheduled a ready check");
        }

        [TestMethod]
        public void LinesFromOtherPlayersSuppressDuplicatesButOwnEchoesDoNot()
        {
            var lines = new LobbyLaunchReceivedLines();
            lines.ExpectEcho("[Mods] own", Start);
            lines.Note("[Mods] own", Start.AddSeconds(0.3));
            Assert.IsFalse(lines.Contains("[Mods] own", Start.AddSeconds(2)), "the sender's own echo suppressed its retry");
            lines.Note("[Mods] own", Start.AddSeconds(2.5));
            Assert.IsTrue(lines.Contains("[Mods] own", Start.AddSeconds(3)), "an identical line from another player was not recognized");
            Assert.IsFalse(lines.Contains("[Mods] own", Start.AddSeconds(2.5) + LobbyLaunchReceivedLines.Window),
                "a received line suppressed later announcements indefinitely");
            lines.Note("[Mods] other", Start);
            lines.Clear();
            Assert.IsFalse(lines.Contains("[Mods] other", Start), "leaving the lobby kept received lines");
        }

        [TestMethod]
        public void BlockingAndLoadingWithTheSameTextAreShownOnceAsBlocking()
        {
            var state = new LobbyLaunchAnnouncementState();
            var blocked = Observe(state, 0, Loading("same"), Blocking("same"), Loading("other"));
            CollectionAssert.AreEqual(new[] { "same" }, blocked.Single(item => item.Kind == LobbyLaunchAnnouncementKind.Blocked).Texts);
            var hint = Observe(state, 1.5, Loading("same"), Blocking("same"), Loading("other"));
            CollectionAssert.AreEqual(new[] { "other" }, hint.Single(item => item.Kind == LobbyLaunchAnnouncementKind.Loading).Texts);
        }

        [TestMethod]
        public void ChatPartsKeepEveryWordWithinTheVanillaLimit()
        {
            string emojiWord = string.Concat(Enumerable.Repeat("\U0001F40D", 10));
            string reason = string.Join(" ", Enumerable.Repeat(emojiWord, 15)) + " " +
                string.Join(" ", Enumerable.Repeat("synchronized", 40)) + " complete final reason";
            string[] messages = LobbyLaunchChat.Format("Start blocked", new[] { reason, "other failure", reason });
            Assert.IsTrue(messages.Length > 1 && messages.All(message => message.Length <= LobbyLaunchChat.MaximumMessageLength));
            Assert.IsTrue(messages.All(LobbyLaunchStatus.IsAnnouncement));
            Assert.IsTrue(messages.All(message => !char.IsHighSurrogate(message[message.Length - 1])), "a part split a surrogate pair");
            string[] bodies = messages.Select(message => Regex.Replace(message.Substring(LobbyLaunchStatus.Marker.Length), @"^\[\d+/\d+\] ", "")).ToArray();
            Assert.IsTrue(bodies.Skip(1).All(body => !body.StartsWith("ynchronized", StringComparison.Ordinal)), "a word was split");
            string joined = Regex.Replace(string.Join(" ", bodies), @"\s+", " ");
            Assert.AreEqual(Regex.Replace("Start blocked: " + reason + "; other failure", @"\s+", " "), joined,
                "a text was lost, reordered or repeated");
            // Text without spaces is split hard, but never inside a surrogate pair and without loss.
            string unbroken = string.Concat(Enumerable.Repeat("\U0001F40D", 150));
            List<string> hard = LobbyLaunchChat.Split(unbroken, 101);
            Assert.IsTrue(hard.All(part => part.Length <= 101 && !char.IsHighSurrogate(part[part.Length - 1])));
            Assert.AreEqual(unbroken, string.Concat(hard));
            Assert.IsFalse(LobbyLaunchStatus.IsAnnouncement("ordinary chat"));
            Assert.IsFalse(LobbyLaunchStatus.IsAnnouncement(null));
        }

        [TestMethod]
        public void ItemsNormalizeLineBreaksAndKeepDetailsLocal()
        {
            var item = new LobbyLaunchStatusItem(" line\r\nbreak ", detail: null);
            Assert.AreEqual("line  break", item.Text);
            Assert.AreEqual(string.Empty, item.Detail);
            Assert.AreEqual(LobbyLaunchStatusKind.Blocking, item.Kind);
            Assert.AreEqual(LobbyLaunchStatusScope.Local, item.Scope, "member entries are shown only locally by default");
        }
    }
}
