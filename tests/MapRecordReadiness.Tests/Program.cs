using APIShared;
using APIShared.Maps;
using APIShared.Localization;
using APIShared.Savegames;
using MessagePack;
using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static class Program
{
    private static int checks;
    private static void Check(bool value, string reason) { checks++; if (!value) throw new Exception(reason); }
    private static Platform_Multiplayer Mp => Platform_Multiplayer.Instance;
    private static SavegameLoadPacket RequestPacket => Boundary.Sent.OfType<MapRecordReadinessPacket>().Last(packet => packet.Value.Operation == 0).Value;
    private static SavegameRecordDigest Present(byte value) => new SavegameRecordDigest("foreign.mod", "foreign-record", SavegameRecordState.Present, Enumerable.Repeat(value, 32).ToArray());
    private static void Reset(bool solo = false, bool client = false)
    {
        MapRecordLoadCoordinator.FinishLoad(); SavegameLoadCoordinator.FinishLoad();
        Boundary.DecideMapLoad = null;
        APIShared.Economy.WorkerProductionAgreement.Waiting=APIShared.Economy.WorkerProductionAgreement.Blocked=false;
        APIShared.Economy.WorkerProductionAgreement.Checks=0;
        Boundary.MainThread = Boundary.Prepare = Boundary.SendOk = true; Boundary.SaveVeto = Boundary.SaveGuardWaiting = false; Boundary.Local = client ? 2002UL : 2001UL; Boundary.Host = 2001;
        Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Ready;
        Boundary.MapStarts = Boundary.SaveStarts = Boundary.Captures = Boundary.Popups = Boundary.StartWithdrawals = 0;Boundary.LookupHeader=null;
        Boundary.SaveExchangeChecks = Boundary.SaveRouteRefreshes = 0;
        Boundary.Settings = "host-settings"; Boundary.Records = Boundary.SaveRecords = Array.Empty<SavegameRecordDigest>(); Boundary.DuringCapture = Boundary.DuringPrepare = null;
        Boundary.UnknownSaveRecords = Array.Empty<string>(); Boundary.HostSaveRecord = Boundary.AutoTradeSaveRecord = null;
        Boundary.Logs.Clear(); Boundary.Sent.Clear(); Boundary.Broadcast.Clear(); Boundary.LocalChat.Clear();
        Boundary.WaitingBroadcast.Clear(); Boundary.WaitingLocal.Clear();
        Boundary.Presented.Clear();
        Boundary.Path = Path.Combine(AppContext.BaseDirectory, "readiness.map"); File.WriteAllText(Boundary.Path, "native map and versioned records");
        var lobby = new Platform_Multiplayer.MPLobby { id = new Steamworks.CSteamID(99), isHost = !client };
        lobby.members.Add(new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(2001) });
        if (!solo) lobby.members.Add(new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(2002) });
        Platform_Multiplayer.Instance = new Platform_Multiplayer { activeLobby = lobby };
    }
    private static void Start() => Boundary.MapHook.DynamicInvoke(Mp);
    private static bool ValidateMapStart() => MapRecordLoadCoordinator.ValidateStart(Boundary.Path, true, false, out _);
    private static bool Refresh()
    {
        object[] arguments = { Mp, null, false, false, false };
        return (bool)Boundary.RefreshHook.DynamicInvoke(arguments);
    }
    // Vanilla's selected save name is the basename of its real local file. The
    // production coordinator now rechecks that same identity after observers run.
    private static void Save() => Boundary.SaveHook.DynamicInvoke(Mp, Path.GetFileNameWithoutExtension(Boundary.Path));
    private static void Tick() => APIShared.Presentation.UiWorkRuntime.Ticks["internal/21-map-record-readiness"]();
    private static void SaveTick() => APIShared.Presentation.UiWorkRuntime.Ticks["internal/20-save-load"]();
    private static SavegameLoadPacket Reply(SavegameLoadPacket packet, int operation = 1) => new SavegameLoadPacket {
        Version = packet.Version, Operation = operation, Lobby = packet.Lobby, Token = packet.Token, SaveName = packet.SaveName, Checksum = packet.Checksum,
        Fingerprint = packet.Fingerprint, Roster = packet.Roster, Records = packet.Records,
        Metadata = operation == 0 ? packet.Metadata : null
    };
    private static void Receive(SavegameLoadPacket packet, ulong sender = 2002) => Boundary.Receive(new MapRecordReadinessPacket { Value = packet }, sender);

    private static void TestAiHostRecordOverlay()
    {
        byte[] source = Enumerable.Range(0, 50007).Select(i => (byte)(i % 251)).ToArray();
        byte[] hostDigest = System.Security.Cryptography.SHA256.HashData(source);
        SavegameRecordDigest Record(byte[] hash, string comparable = null) => new SavegameRecordDigest(
            APISharedPlugin.PluginGuid, SavegameLoadCoordinator.AiHostRecordIdentifier, SavegameRecordState.Present, hash, comparable);
        SavegameLoadPacket Packet(SavegameLoadPacket proposal, int operation, byte[] metadata = null)
        { var packet = Reply(proposal, operation); packet.Time = proposal.Time; packet.Metadata = metadata; return packet; }
        byte[] Request(int offset) => new byte[] { 0 }.Concat(BitConverter.GetBytes(offset)).ToArray();
        byte[] Confirmation() => SavegameLoadCoordinator.HostRecordAcknowledgementDigest(new[] { Record(hostDigest), null });
        Reset();
        Boundary.SaveRecords = new[] { Record(hostDigest) };
        Boundary.HostSaveRecord = source;
        Save();
        var proposed = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
        var firstRequest = Packet(proposed, 4, Request(0));
        Boundary.Receive(firstRequest, 3009);
        Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 5), "a nonparticipant cannot request saved record bytes");
        Boundary.Receive(firstRequest, 2002);
        Boundary.Receive(Packet(proposed, 4, Request(48 * 1024)), 2002);
        var chunks = Boundary.Sent.OfType<SavegameLoadPacket>().Where(packet => packet.Operation == 5).ToArray();
        Check(chunks.Length == 2, "the host slices its authoritative record on request");
        var ready = Packet(proposed, 1, Confirmation());
        byte[] localDigest = System.Security.Cryptography.SHA256.HashData(new byte[] { 5 });
        ready.Records = new[] { Record(localDigest) };
        Boundary.Receive(ready, 2002);
        Check(Boundary.SaveStarts == 1, "the host releases the original native entry after a digest-confirmed peer acknowledgement");

        Reset(client: true);
        proposed.Token = Guid.NewGuid().ToString("N");
        foreach (var chunk in chunks) chunk.Token = proposed.Token;
        Boundary.SaveRecords = new[] { Record(localDigest) };
        Boundary.UnknownSaveRecords = new[] { "foreign.unknown" };
        byte[] original = File.ReadAllBytes(Boundary.Path);
        Boundary.Receive(proposed, 2001);
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Count(packet => packet.Operation == 4) == 1 &&
            !Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 1), "the differing client waits for the host record before confirming");
        Boundary.Receive(chunks[0], 3009);
        Boundary.Receive(chunks[1], 2001);
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Count(packet => packet.Operation == 4) == 1, "foreign and out-of-order chunks do not advance the transfer");
        Boundary.Receive(chunks[0], 2001);
        Boundary.Receive(chunks[0], 2001);
        Boundary.Receive(chunks[1], 2001);
        var acknowledged = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 1);
        Check(acknowledged.Metadata.SequenceEqual(Confirmation()) && Boundary.Sent.OfType<SavegameLoadPacket>().Count(packet => packet.Operation == 4) == 2,
            "duplicate chunks are harmless and verified completion confirms only once");
        Check(SavegameLoadCoordinator.GetAiHostRecordForLoad(Boundary.Path) == null, "received bytes are unavailable before native admission");
        SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); // Steam start may arrive before the channel Release.
        Check(SavegameLoadCoordinator.GetAiHostRecordForLoad(Boundary.Path).SequenceEqual(source) &&
            File.ReadAllBytes(Boundary.Path).SequenceEqual(original) && Boundary.Logs.Any(line => line.Contains("SAVE_UNKNOWN_MOD_RECORD")),
            "the admitted attempt exposes only a staged overlay and warns about unknown records while retaining the original archive");
        SavegameLoadCoordinator.FinishLoad();
        Check(SavegameLoadCoordinator.GetAiHostRecordForLoad(Boundary.Path) == null, "the completed attempt retires its overlay");

        Reset(client: true);
        proposed.Token = Guid.NewGuid().ToString("N");
        Boundary.SaveRecords = new[] { Record(localDigest, new string('A', 64)) };
        proposed.Records = new[] { Record(hostDigest) };
        proposed.Reason = SavegameRecordDigest.ComparisonHint(new[] { Record(hostDigest, new string('A', 64)) });
        Boundary.Receive(proposed, 2001);
        Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 4) &&
            Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 1).Metadata == null,
            "equal semantic records need no host-body request or receipt");
    }

    private static void TestAutoTradeHostRecordSelection()
    {
        const string autoTrade = SavegameLoadCoordinator.AutoTradeHostRecordIdentifier;
        SavegameRecordDigest Record(string identifier, byte[] bytes) => new SavegameRecordDigest(APISharedPlugin.PluginGuid,
            identifier, bytes == null ? SavegameRecordState.Absent : SavegameRecordState.Present,
            bytes == null ? null : System.Security.Cryptography.SHA256.HashData(bytes));
        SavegameLoadPacket Proposal(params SavegameRecordDigest[] records) => new SavegameLoadPacket
        {
            Operation = 0, Lobby = Mp.activeLobby.id.m_SteamID, Token = Guid.NewGuid().ToString("N"),
            SaveName = Path.GetFileNameWithoutExtension(Boundary.Path), Checksum = 1, Time = 2,
            Fingerprint = SavegameModSettings.CaptureHostFingerprint(), Roster = "2001,2002", Records = records
        };
        SavegameLoadPacket Chunk(SavegameLoadPacket proposal, byte index, byte value)
        {
            var chunk = Reply(proposal, 5); chunk.Time = proposal.Time;
            chunk.Metadata = new byte[] { index }.Concat(BitConverter.GetBytes(1)).Concat(BitConverter.GetBytes(0)).Append(value).ToArray();
            return chunk;
        }

        Reset(client: true);
        Boundary.AutoTradeSaveRecord = new byte[] { 0 };
        var localAutoTrade = Record(autoTrade, Boundary.AutoTradeSaveRecord);
        const string ai = SavegameLoadCoordinator.AiHostRecordIdentifier;
        Boundary.SaveRecords = new[] { localAutoTrade, Record(ai, new byte[] { 4 }) };
        var hostAutoTrade = Record(autoTrade, new byte[] { 1 });
        var hostAi = Record(ai, new byte[] { 6 });
        var proposal = Proposal(hostAutoTrade, hostAi);
        Boundary.Receive(proposal, 2001);
        Boundary.Receive(Chunk(proposal, 0, 6), 2001);
        Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(p => p.Operation == 1) &&
            Boundary.Sent.OfType<SavegameLoadPacket>().Last(p => p.Operation == 4).Metadata[0] == 1,
            "one completed download does not acknowledge the independent host record");
        Boundary.Receive(Chunk(proposal, 1, 1), 2001);
        byte[] confirmed = Boundary.Sent.OfType<SavegameLoadPacket>().Single(p => p.Operation == 1).Metadata;
        Check(confirmed.SequenceEqual(SavegameLoadCoordinator.HostRecordAcknowledgementDigest(new[] { hostAi, hostAutoTrade })) &&
            !confirmed.SequenceEqual(SavegameLoadCoordinator.HostRecordAcknowledgementDigest(new[] { hostAi, null })),
            "the acknowledgement binds both selected records together");
        SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
        SavegameLoadCoordinator.BindAutoTradeHostRecordToArchive(Boundary.Path, 14);
        Check(SavegameLoadCoordinator.TryGetAutoTradeHostRecordForLoad(14, Boundary.Path, out bool? permission) && permission == true &&
            SavegameLoadCoordinator.GetAiHostRecordForLoad(Boundary.Path).SequenceEqual(new byte[] { 6 }),
            "the agreed AutoTrade permission resolves separately from the native AI overlay and local AutoTrade value");

        Reset(client: true);
        Boundary.AutoTradeSaveRecord = new byte[] { 0 }; Boundary.SaveRecords = new[] { localAutoTrade };
        var absent = Record(autoTrade, null);
        proposal = Proposal(absent);
        Boundary.Receive(proposal, 2001);
        Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(p => p.Operation == 4) &&
            Boundary.Sent.OfType<SavegameLoadPacket>().Single(p => p.Operation == 1).Metadata.SequenceEqual(
                SavegameLoadCoordinator.HostRecordAcknowledgementDigest(new[] { null, absent })),
            "explicit host absence is acknowledged without a payload");
        SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
        SavegameLoadCoordinator.BindAutoTradeHostRecordToArchive(Boundary.Path, 17);
        Check(SavegameLoadCoordinator.TryGetAutoTradeHostRecordForLoad(17, Boundary.Path, out permission) && !permission.HasValue,
            "explicit host absence wins over a local permission and leaves native defaults in effect");

        foreach (var corrupt in new[] {
            Record(autoTrade, new byte[] { 2 }),
            new SavegameRecordDigest(APISharedPlugin.PluginGuid, autoTrade, SavegameRecordState.Unreadable, null)
        })
        {
            Reset(client: true);
            Boundary.AutoTradeSaveRecord = new byte[] { 2 };
            Boundary.SaveRecords = new[] { corrupt };
            proposal = Proposal(hostAutoTrade);
            Boundary.Receive(proposal, 2001);
            Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(p => p.Operation == 1) &&
                Boundary.Sent.OfType<SavegameLoadPacket>().Single(p => p.Operation == 4).Metadata[0] == 1,
                "a corrupt local AutoTrade entry requests the authoritative value instead of confirming the local fallback");
            Boundary.Receive(Chunk(proposal, 1, 1), 2001);
            Check(Boundary.Sent.OfType<SavegameLoadPacket>().Single(p => p.Operation == 1).Metadata.SequenceEqual(
                SavegameLoadCoordinator.HostRecordAcknowledgementDigest(new[] { null, hostAutoTrade })),
                "only the verified host body permits confirmation");
            SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
            SavegameLoadCoordinator.BindAutoTradeHostRecordToArchive(Boundary.Path, 18);
            Check(SavegameLoadCoordinator.TryGetAutoTradeHostRecordForLoad(18, Boundary.Path, out permission) && permission == true,
                "a corrupt local entry does not override the confirmed host permission");
        }

        Reset();
        Boundary.AutoTradeSaveRecord = new byte[] { 2 };
        Boundary.SaveRecords = new[] { Record(autoTrade, Boundary.AutoTradeSaveRecord) };
        Save();
        Check(!Boundary.Sent.OfType<SavegameLoadPacket>().Any(p => p.Operation == 0) && MultiplayerSavePreparation.Current == null,
            "a malformed authoritative AutoTrade entry cannot be offered to peers");
    }

    private static void TestSavePreparingDispatch()
    {
        bool enabled = false, backendBound = true, earlyTickSafe = true, releaseBeforeOriginal = true, nativeDelivered = false, throwNext = false;
        int mode = 0, backendCalls = 0;
        string first = null, second = null;
        var bound = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        var state = MultiplayerSavePreparation.State;
        Check(state.TryRegister("fixture.save-dispatch", "early", snapshot => {
            if (!enabled) return;
            if (snapshot.Phase == MultiplayerSavePreparationPhase.Preparing)
            {
                if (MultiplayerSavePreparation.Current?.OperationId != snapshot.OperationId) return;
                if (first == null) first = snapshot.OperationId;
                else if (second == null && snapshot.OperationId != first) second = snapshot.OperationId;
                if (mode == 1)
                {
                    int before = backendCalls;
                    SaveTick(); earlyTickSafe &= before == backendCalls && Boundary.SaveStarts == 0;
                    Save(); // Duplicate request must not invalidate the admitted generation.
                }
                if (mode == 2) { mode = 0; SavegameLoadCoordinator.CancelSelection(); }
                else if (mode == 3) { mode = 0; SavegameLoadCoordinator.CancelSelection(); Save(); }
            }
            else if (snapshot.Phase == MultiplayerSavePreparationPhase.Ended)
            {
                if ((mode == 4 || mode == 7) && snapshot.OperationId == first)
                { if (mode == 7) throwNext = true; Save(); }
                else if (mode == 7 && snapshot.OperationId == second)
                { mode = 0; Save(); }
            }
            else if (snapshot.Phase == MultiplayerSavePreparationPhase.Released)
            {
                releaseBeforeOriginal &= Boundary.SaveStarts == 0;
                if (mode == 5) Mp.activeLobby = null;
            }
            else if (snapshot.Phase == MultiplayerSavePreparationPhase.NativeLoading)
            {
                nativeDelivered = true;
                if (mode == 6) Mp.activeLobby = null;
            }
        }, out _, replay: false, order: -100), "early dispatch observer registers");
        Check(state.TryRegister("fixture.save-dispatch", "binder", snapshot => {
            if (enabled && snapshot.Phase == MultiplayerSavePreparationPhase.Preparing &&
                MultiplayerSavePreparation.Current?.OperationId == snapshot.OperationId) bound.Add(snapshot.OperationId);
        }, out _, replay: false, order: 100), "late dispatch binder registers");
        Action<bool> beginCase = solo => {
            enabled = false; Reset(solo: solo);
            bound.Clear(); first = second = null; backendCalls = 0;
            backendBound = earlyTickSafe = releaseBeforeOriginal = true; nativeDelivered = throwNext = false;
            Boundary.DuringPrepare = () => {
                backendCalls++; backendBound &= bound.Contains(MultiplayerSavePreparation.Current?.OperationId ?? "");
                if (throwNext) { throwNext = false; throw new IOException("fixture B preparation failed"); }
            };
            enabled = true;
        };
        try
        {
            beginCase(true); mode = 1; Save();
            Check(earlyTickSafe && backendBound && releaseBeforeOriginal && Boundary.SaveStarts == 1,
                "normal solo delivery precedes even a synchronous observer Tick; duplicate request keeps one continuation");
            SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
            Check(nativeDelivered && SavegameLoadCoordinator.IsLoadingMultiplayerSave,
                "NativeLoading observers return synchronously before actual admission returns");

            beginCase(true); mode = 4; Boundary.SaveGuardWaiting = true; Save();
            Check(Boundary.SaveStarts == 0, "source save waits before reentrant replacement");
            Boundary.SaveGuardWaiting = false; SavegameLoadCoordinator.CancelSelection();
            Check(second != null && backendBound && releaseBeforeOriginal && Boundary.SaveStarts == 1 &&
                MultiplayerSavePreparation.Current?.OperationId == second,
                "Ended observer's actual HostLoadGame binds B before its first guard and synchronously delivers Released before Vanilla");

            beginCase(true); mode = 2; Save();
            Check(Boundary.SaveStarts == 0 && backendCalls == 0 && MultiplayerSavePreparation.Current == null,
                "cancelled Preparing never executes its queued continuation");

            beginCase(true); mode = 3; Save();
            Check(second != null && backendBound && Boundary.SaveStarts == 1 &&
                MultiplayerSavePreparation.Current?.OperationId == second,
                "replacement during Preparing drops A and executes only B's bound continuation");

            beginCase(true); mode = 5; Save();
            Check(Boundary.SaveStarts == 0 && MultiplayerSavePreparation.Current == null,
                "Released observer lobby mutation is checked before Vanilla dispatch");

            beginCase(true); mode = 6; Save();
            bool failed = false;
            try { SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); } catch (InvalidOperationException) { failed = true; }
            Check(nativeDelivered && failed && !SavegameLoadCoordinator.IsLoadingMultiplayerSave && MultiplayerSavePreparation.Current == null,
                "NativeLoading observer mutation fails final admission and retires that operation");

            beginCase(true); mode = 7; Boundary.SaveGuardWaiting = true; Save();
            Boundary.SaveGuardWaiting = false; SavegameLoadCoordinator.CancelSelection();
            Check(first != null && second != null && MultiplayerSavePreparation.Current != null &&
                MultiplayerSavePreparation.Current.OperationId != first && MultiplayerSavePreparation.Current.OperationId != second &&
                backendBound && releaseBeforeOriginal && Boundary.SaveStarts == 1 &&
                Boundary.Logs.Any(text => text.Contains("fixture B preparation failed")),
                "failed B continuation cannot abort C installed by its terminal observer");

            beginCase(false); mode = 0; Save();
            Check(Boundary.SaveStarts == 0 && bound.Contains(MultiplayerSavePreparation.Current.OperationId),
                "two-peer save remains asynchronous after synchronous Preparing delivery");
            var proposal = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
            var acknowledgement = Reply(proposal); acknowledgement.Time = proposal.Time;
            Boundary.Receive(acknowledgement, 2002); SaveTick();
            Check(backendBound && releaseBeforeOriginal && Boundary.SaveStarts == 1,
                "later peer acknowledgement releases exactly one normally bound save");
        }
        finally { enabled = false; Reset(solo: true); }
    }

    private static void TestManualRepeatedLoadsWithoutConsumer()
    {
        // This fixture links only SDK coordinators and controlled external game/Steam
        // boundaries. There is no restart/testmod consumer or worker barrier in it.
        foreach (bool client in new[] { false, true })
        {
            string previousToken = null;
            string originalHash = null, originalFingerprint = null;
            var retainedPlatform = new Platform_Multiplayer();
            for (int iteration = 0; iteration < 3; iteration++)
            {
                Reset(client: client);
                retainedPlatform.activeLobby = Mp.activeLobby;
                Platform_Multiplayer.Instance = retainedPlatform;
                Mp.activeLobby.id = new Steamworks.CSteamID((ulong)(100 + iteration + (client ? 10 : 0)));
                string hash = Sha256Hex.Of(File.ReadAllBytes(Boundary.Path));
                string fingerprint = SavegameModSettings.CaptureHostFingerprint();
                if (iteration == 0) { originalHash = hash; originalFingerprint = fingerprint; }
                Check(ReferenceEquals(Mp, retainedPlatform) && hash == originalHash && fingerprint == originalFingerprint,
                    "manual repeated loads retain the same Platform singleton, unchanged save bytes and identical host fingerprint");
                SavegameLoadPacket proposal;
                if (client)
                {
                    proposal = new SavegameLoadPacket { Operation = 0, Lobby = Mp.activeLobby.id.m_SteamID,
                        Token = Guid.NewGuid().ToString("N"), SaveName = Path.GetFileNameWithoutExtension(Boundary.Path),
                        Checksum = 1, Time = 2, Fingerprint = SavegameModSettings.CaptureHostFingerprint(), Roster = "2001,2002" };
                    Boundary.Receive(proposal, 2001);
                    Check(Boundary.Sent.OfType<SavegameLoadPacket>().Count(packet => packet.Operation == 1) == 1,
                        "manual client load acknowledges the selected save in every fresh lobby");
                    if (iteration % 2 == 0)
                    { var release = Reply(proposal, 2); release.Time = proposal.Time; Boundary.Receive(release, 2001); }
                }
                else
                {
                    Save(); proposal = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
                    var acknowledgement = Reply(proposal); acknowledgement.Time = proposal.Time;
                    Boundary.Receive(acknowledgement, 2002);
                    Check(Boundary.SaveStarts == 1, "manual host save releases once in every fresh lobby");
                }
                Check(proposal.Token != previousToken && MultiplayerSavePreparation.Current?.OperationId == proposal.Token,
                    "same-file manual reload owns a fresh operation rather than a stale scope");
                SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
                if (client && iteration % 2 != 0)
                { var release = Reply(proposal, 2); release.Time = proposal.Time; Boundary.Receive(release, 2001); }
                Check(SavegameLoadCoordinator.IsLoadingMultiplayerSave &&
                    MultiplayerSavePreparation.Current?.Phase == MultiplayerSavePreparationPhase.NativeLoading,
                    "repeated manual save passes native admission, including late client release");
                SavegameLoadCoordinator.FinishLoad();
                Check(!SavegameLoadCoordinator.IsLoadingMultiplayerSave && MultiplayerSavePreparation.Current == null &&
                    APIShared.Economy.WorkerProductionAgreement.PreparedDataPath == null,
                    "normal manual load completion retires only its preparation and production path");
                var late = client ? proposal : Reply(proposal); late.Time = proposal.Time;
                Boundary.Receive(late, client ? 2001UL : 2002UL);
                Check(MultiplayerSavePreparation.Current == null, "late packets cannot resurrect a completed manual save");
                previousToken = proposal.Token;
            }

            // A normal new game after the same-file load sequence still needs all
            // record, peer, production and final immutable file admission checks.
            Reset();
            if (!client) { retainedPlatform.activeLobby = Mp.activeLobby; Platform_Multiplayer.Instance = retainedPlatform; }
            Start();
            var mapProposal = Reply(RequestPacket, 0);
            if (client)
            {
                mapProposal.Token = Guid.NewGuid().ToString("N"); // Another process has its own retired-token set.
                Reset(client: true); retainedPlatform.activeLobby = Mp.activeLobby; Platform_Multiplayer.Instance = retainedPlatform;
                Receive(mapProposal, 2001); Receive(Reply(mapProposal, 2), 2001);
            }
            else Receive(Reply(mapProposal));
            Check(ReferenceEquals(Mp, retainedPlatform) && ValidateMapStart() && MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true),
                "normal new game remains admissible after repeated manual save loads without any consumer");
            MapRecordLoadCoordinator.FinishLoad();
        }
    }

    private static void TestMapLobbyPacketAuthority()
    {
        Reset();
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _),
            "handshake staging has no authority before a coordinated map request");
        Start(); int captures = Boundary.Captures;
        Check(MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out string token, out ulong lobby, out ulong host, out var humans) &&
            token == RequestPacket.Token && lobby == Mp.activeLobby.id.m_SteamID && host == 2001 && humans.SequenceEqual(new ulong[] { 2001, 2002 }) &&
            Boundary.Captures == captures && Boundary.MapStarts == 0,
            "map handshake authority is a detached authenticated pending proposal even before P2P release, without archive access");
        Boundary.Host = 2002;
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _), "owner migration invalidates map packet authority");
        Boundary.Host = 2001; Mp.activeLobby.members[1].dummyToBeKicked = true;
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _) && humans[1] == 2002,
            "changing roster invalidates packet authority without mutating an already captured roster");
        Mp.activeLobby.members[1].dummyToBeKicked = false; Mp.activeLobby.id = new Steamworks.CSteamID(100);
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _), "different lobby cannot inherit a pending map token");
        Mp.activeLobby.id = new Steamworks.CSteamID(99); Boundary.MainThread = false;
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _), "packet authority is not inspected from a worker");
        Boundary.MainThread = true; MapRecordLoadCoordinator.FinishLoad();
        Check(!MapRecordLoadCoordinator.TryGetLobbyPacketAdmission(out _, out _, out _, out _), "retired map token cannot authorize staged lobby packets");
    }

    private static void TestMapLoadPolicy()
    {
        const string rejection = "The selected Workshop map exceeds the filename limit.";
        const string alias = "short-map.map";
        Reset(solo: true);
        Boundary.DecideMapLoad = (_, _) => MapLoadDecision.Reject(rejection);
        Start();
        Check(Boundary.MapStarts == 0 && Boundary.Captures == 0 && Boundary.Popups == 1 &&
            Boundary.Logs.Any(message => message.Contains(rejection)), "path veto prevents GO and archive access and reports the reason");

        Reset(solo: true); Start();
        Boundary.DecideMapLoad = (_, _) => MapLoadDecision.Reject(rejection);
        Check(!MapRecordLoadCoordinator.ValidateStart(Boundary.Path, true, false, out var chosen) &&
            chosen == null && !MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true) &&
            Boundary.StartWithdrawals == 1, "a new path veto after GO withdraws the start and never grants a native ticket");

        Reset(solo: true);
        string lastPolicyPath = null;
        bool aliasSupported = false;
        Boundary.DecideMapLoad = (path, supported) =>
        {
            lastPolicyPath = path;
            aliasSupported = supported;
            return MapLoadDecision.UseNativeFileName(alias);
        };
        Start();
        Check(Boundary.MapStarts == 1 &&
            MapRecordLoadCoordinator.ValidateStart(Boundary.Path, true, false, out chosen) && chosen == alias &&
            MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true),
            "alias changes only the native basename; the original map remains the admission target");
        Check(aliasSupported && lastPolicyPath == Boundary.Path, "the provider sees the original local path and hook support");
        Check(!MapRecordLoadCoordinator.ValidateNativeAdmission(Path.Combine(Path.GetDirectoryName(Boundary.Path), alias), true),
            "a native basename is never a substitute for the verified local path");

        Boundary.MapAliasHookAvailable = false;
        try
        {
            Check(MapLoadPolicy.Evaluate(Boundary.Path).Rejection != null && !aliasSupported,
                "the broker rejects a replacement filename if the native alias hook is unavailable");
        }
        finally { Boundary.MapAliasHookAvailable = true; }

        Boundary.DecideMapLoad = (_, _) => throw new InvalidOperationException("provider should not run for saves");
        Check(MapLoadPolicy.Evaluate(Path.ChangeExtension(Boundary.Path, ".sav")).Rejection == null,
            "regular map policy does not evaluate saved games");
        Boundary.DecideMapLoad = (_, _) => MapLoadDecision.UseNativeFileName("subfolder/wrong.map");
        Check(MapLoadPolicy.Evaluate(Boundary.Path).Rejection != null, "provider may return only a usable native basename");
        Boundary.DecideMapLoad = (_, _) => throw new IOException("provider failed");
        Check(MapLoadPolicy.Evaluate(Boundary.Path).Rejection?.Contains("provider failed") == true,
            "an exception in the provider becomes a rejection");
    }

    private static void TestSaveWaitingNotification()
    {
        Reset();
        Save();
        typeof(SavegameLoadCoordinator).GetField("waitNoticeAt", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, DateTime.UtcNow.AddSeconds(-1));
        SaveTick();
        SaveTick();
        Check(Boundary.SaveStarts == 0 &&
            Boundary.WaitingBroadcast.SequenceEqual(new[] { "Waiting for confirmation from peer-2002." }),
            "The save wait reports its unconfirmed peer once without releasing the load.");
    }

    public static void Main()
    {
        UiText.Configure(() => "en-US");
        SavegameLoadCoordinator.Initialize(null); MapRecordLoadCoordinator.Initialize(null);
        MapLoadPolicy.Initialize("test native image", new BepInEx.Logging.ManualLogSource());
        Check(MapLoadPolicy.TryRegister("fixture.map-policy",
            (path, supported) => Boundary.DecideMapLoad?.Invoke(path, supported) ?? MapLoadDecision.Allow(), out _),
            "test provider registers for the duration of this process");
        TestMapLoadPolicy();
        TestSaveWaitingNotification();
        Reset(solo: true); Start();
        Check(Boundary.MapStarts == 1 && Boundary.Captures == 1 && Boundary.Sent.Count == 0, "solo MP captures own map but needs no network echo");
        Check(!MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true), "GO publication alone never grants a native ticket");
        Check(ValidateMapStart(), "solo platform start creates a verified admission ticket");
        var sourceFile = MapRecordLoadCoordinator.CurrentAdmission;
        Boundary.MainThread = false;
        Check(MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true), "native admission is independent of Unity/Steam access");
        Boundary.MainThread = true;
        File.AppendAllText(Boundary.Path, "changed");
        Check(!MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true), "native admission rejects a file changed after platform start");
        MapRecordLoadCoordinator.FinishLoad();
        Check(!MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true) && MapRecordLoadCoordinator.ValidateNativeAdmission("unused", false), "finished ticket cannot be replayed; SP needs none");
        Check(!MapRecordLoadCoordinator.MatchesFile(sourceFile, Boundary.Path),
            "a source mission cannot confirm a changed map file for a later restart");
        Reset(solo: true); Start(); Check(ValidateMapStart(), "restart fixture obtains a confirmed source file");
        sourceFile = MapRecordLoadCoordinator.CurrentAdmission;
        MapRecordLoadCoordinator.FinishLoad();
        Check(MapRecordLoadCoordinator.MatchesFile(sourceFile, Boundary.Path) &&
            !MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true),
            "a completed mission can verify its original file without reviving the consumed lobby admission");
        Reset(solo: true); Start(); Check(ValidateMapStart(), "worker failure fixture has a native ticket");
        Boundary.MainThread = false; MapRecordLoadCoordinator.Abort("native file failure");
        Check(Boundary.Popups == 0 && !MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true), "worker failure revokes the ticket without UI or lobby processing");
        Boundary.MainThread = true; while (Boundary.Presented.Count != 0) Boundary.Presented.Dequeue()();
        Check(Boundary.Popups == 1, "worker failure retires its transaction on the presentation thread");
        Reset(solo: true); Start(); Check(ValidateMapStart(), "worker cleanup fixture has a ticket");
        Boundary.MainThread = false; MapRecordLoadCoordinator.FinishLoad();
        Check(!MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true), "worker cleanup immediately revokes native admission");
        var oldCleanup = Boundary.Presented.Dequeue();
        Boundary.MainThread = true; Reset(solo: true); Start(); oldCleanup();
        Check(ValidateMapStart(), "a later cleanup cannot revoke a replacement transaction");

        Reset(); Start(); var request = RequestPacket;
        Check(Boundary.MapStarts == 0 && Boundary.Captures == 1, "even all-empty MP record sets wait for every human peer");
        Receive(Reply(request), 3001); Check(Boundary.MapStarts == 0, "foreign transport sender cannot acknowledge");
        var stale = Reply(request); stale.Token = Guid.NewGuid().ToString("N"); Receive(stale);
        Check(Boundary.MapStarts == 0, "a stale token cannot acknowledge");
        Receive(Reply(request)); Receive(Reply(request));
        Check(Boundary.MapStarts == 1, "matching peers release the actual original exactly once");
        Check(ValidateMapStart(), "host native start requires current context and same file");
        Mp.activeLobby.Aiv = "changed AIV";
        Check(!ValidateMapStart(), "AIV selection changing after release revokes start");

        Reset(); Start(); request = RequestPacket;
        Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Waiting;
        Receive(Reply(request));
        Check(Boundary.MapStarts == 0, "map acknowledgements cannot release GO while packet routes are pending");
        Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Ready;
        Tick(); Tick();
        Check(Boundary.MapStarts == 1, "confirmed packet routes release the already prepared map exactly once");

        Reset(); Start(); request = RequestPacket;
        Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Rejected;
        Receive(Reply(request));
        Check(Boundary.MapStarts == 0 && Boundary.Logs.Any(text => text.Contains("fixture packet route agreement")),
            "a packet route mismatch blocks GO and reports the reason");

        Reset(); Start(); request = RequestPacket;
        var different = Reply(request); different.Records = new[] { Present(1) }; Receive(different);
        Check(Boundary.MapStarts == 1 && Boundary.Broadcast.Single().Contains("declared by peer-2002"),
            "a client-only record declaration warns without blocking an empty host list");
        Reset(); Boundary.Records = new[] { Present(1) }; Start(); request = RequestPacket;
        different = Reply(request); different.Records = new[] { Present(2) }; Receive(different);
        Check(Boundary.MapStarts == 1 && Boundary.Popups == 0 && Boundary.Broadcast.Single().Contains("foreign-record"),
            "different stored record bytes warn without blocking GO");
        Reset(); Start(); request = RequestPacket; File.AppendAllText(Boundary.Path, "changed"); Receive(Reply(request));
        Check(Boundary.MapStarts == 0, "host rehashes its own complete file immediately before GO");
        Reset(); Boundary.DuringCapture = () => File.AppendAllText(Boundary.Path, "changed while reading"); Start();
        Check(Boundary.MapStarts == 0 && Boundary.Logs.Any(text => text.Contains("changed while")), "hash brackets archive record reads");
        Reset(); Start(); request = RequestPacket;
        typeof(MapRecordLoadCoordinator).GetField("deadline", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, DateTime.UtcNow.AddSeconds(-1)); Tick();
        Check(Boundary.MapStarts == 0 && Boundary.Broadcast.Single().Contains("Map preparation timed out. Waiting for confirmation from peer-2002.") &&
            Boundary.Logs.Any(text => text.Contains("phase=timeout") && text.Contains("last observed:") && text.Contains(request.Token)),
            "timeout must name the missing participant; chat was " + string.Join(" | ", Boundary.Broadcast));
        Reset(); Start(); request = RequestPacket; Mp.activeLobby.settings = "different native settings"; Receive(Reply(request));
        Check(Boundary.MapStarts == 0 && Boundary.Logs.Any(text => text.Contains(UiText.English("LobbyLaunch.MapCategory.Vanilla"))), "changed native setup invalidates waiting preparation");
        Reset(); Start(); Boundary.Host = 2002; Tick();
        Check(Boundary.MapStarts == 0 && Boundary.Logs.Any(text => text.Contains("owner")), "changed transport lobby owner invalidates preparation");
        Reset(); Start(); Mp.activeLobby.members[1].dummyToBeKicked = true; Tick();
        Check(Boundary.MapStarts == 0 && Boundary.Popups > 0, "pending-kick roster is never accepted");

        Reset(); Start(); request = RequestPacket; Boundary.SendOk = false; Receive(Reply(request));
        Check(Boundary.MapStarts == 0, "release send failure never publishes GO");

        Reset(); Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Receive(request, 2002);
        Check(!Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(), "client ignores a preparation from a non-host transport sender");
        Receive(request, 2001);
        Check(Boundary.Sent.OfType<MapRecordReadinessPacket>().Count(packet => packet.Value.Operation == 1) == 1, "client acknowledges its own current file and matching fingerprint");
        Check(ValidateMapStart(), "client may see Vanilla GO before the auxiliary release packet");
        MapRecordLoadCoordinator.FinishLoad(); Receive(request, 2001);
        Check(!ValidateMapStart(), "retired preparation cannot be replayed");
        int announced = Boundary.LocalChat.Count + Boundary.Broadcast.Count;
        Check(!ValidateMapStart() && Boundary.LocalChat.Count + Boundary.Broadcast.Count == announced &&
            Boundary.StartWithdrawals == 0, "a client reports a start without preparation once per published GO and never writes lobby data");
        // Only the host can withdraw the published GO. The rejected client hides it from its own
        // lobby Update, so Vanilla does not call StartGame again; a new proposal lifts the mask.
        Boundary.PublishedStart = "GO!aiv";
        Check(!Refresh() && Mp.activeLobby.startGame == string.Empty, "a rejected client no longer sees the published GO of that attempt");
        var nextProposal = Reply(request, 0); nextProposal.Token = Guid.NewGuid().ToString("N"); Receive(nextProposal, 2001);
        Check(!Refresh() && Mp.activeLobby.startGame == "GO!aiv", "the host's next proposal makes its published GO visible again");
        Boundary.PublishedStart = null;

        Reset(); Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Boundary.Records = new[] { Present(1) }; Receive(request, 2001);
        Check(Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(packet => packet.Value.Operation == 1) &&
            Boundary.Logs.Any(text => text.Contains("MAP_RECORD_MISMATCH") && text.Contains("role=client")),
            "client logs the advisory declaration mismatch and acknowledges");

        Reset(); Start(); Save();
        Check(Boundary.MapStarts == 0 && Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(packet => packet.Value.Operation == 3) &&
            Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 0), "save selection cancels an unpublished map preparation");
        Reset(solo: true); Start(); Save(); Check(Boundary.MapStarts == 1 && Boundary.SaveStarts == 0, "published map start cannot be replaced by a save selection");
        Reset(solo: true); Save(); Start(); Check(Boundary.SaveStarts == 1 && Boundary.MapStarts == 0, "published save start cannot be replaced by a map selection");
        Reset(); Save(); Start();
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 3) && Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(packet => packet.Value.Operation == 0), "map selection cancels an unpublished save preparation");

        Reset(); Mp.activeLobby.AIPlayers = null;
        Mp.activeLobby.coopTrailID = -1;
        Mp.activeLobby.coopSelectedMission = 3;
        Mp.activeLobby.coopOrderSwapped = true;
        Mp.activeLobby.members.Add(new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(3), SkirmishMember = true });
        Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Mp.activeLobby.AIPlayers = "1";
        Mp.activeLobby.members.Add(new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(3), SkirmishMember = true });
        Receive(request, 2001);
        Check(Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(x => x.Value.Operation == 1),
            "actual AI occupancy and inactive trail match across host and client despite Vanilla's different caches");

        Reset(); Mp.activeLobby.coopTrailGame = true; Mp.activeLobby.coopTrailID = 1;
        Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Mp.activeLobby.coopTrailGame = true; Mp.activeLobby.coopTrailID = 2;
        Receive(request, 2001);
        var status = Boundary.Sent.OfType<MapRecordReadinessPacket>().Single().Value;
        Check(status.Operation == MapRecordReadinessPacket.ObservationOperation &&
            Boundary.Logs.Any(x => x.Contains("changed=Coop")) && Boundary.Captures == 0,
            "an active Trail mismatch reports Coop without acknowledging or reading the file");

        Reset(); Start();
        typeof(MapRecordLoadCoordinator).GetField("waitNoticeAt", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, DateTime.UtcNow.AddSeconds(-1));
        Tick(); Tick();
        Check(Boundary.WaitingBroadcast.Count == 1 && Boundary.WaitingBroadcast[0].Contains("peer-2002"),
            "a prolonged wait names the unconfirmed client once");
        var observation = Reply(RequestPacket, MapRecordReadinessPacket.ObservationOperation);
        observation.Records = Array.Empty<SavegameRecordDigest>();
        observation.Metadata = new byte[RequestPacket.Metadata.Length + 1];
        Array.Copy(RequestPacket.Metadata, 0, observation.Metadata, 1, RequestPacket.Metadata.Length);
        observation.Metadata[observation.Metadata.Length - 1] ^= 1;
        Receive(observation, 3001);
        var staleLegacy = Reply(RequestPacket, 3);
        staleLegacy.Version = MapRecordReadinessPacket.PreviousVersion;
        staleLegacy.Token = Guid.NewGuid().ToString("N");
        Receive(staleLegacy);
        Receive(new SavegameLoadPacket { Version = 99, Operation = -1 });
        Check(Boundary.Popups == 0, "stale legacy packets and unscoped version notices cannot abort a current host attempt");
        var staleObservation = Reply(RequestPacket, MapRecordReadinessPacket.ObservationOperation);
        staleObservation.Metadata = observation.Metadata; staleObservation.Token = Guid.NewGuid().ToString("N");
        Receive(staleObservation);
        Check(Boundary.WaitingBroadcast.Count == 1, "foreign and stale status cannot change chat");
        Receive(observation); Receive(observation);
        Check(Boundary.WaitingBroadcast.Count == 2 && Boundary.WaitingBroadcast.Last().Contains(UiText.English("LobbyLaunch.MapCategory.Mods")) &&
            Boundary.Logs.Any(x => x.Contains("fixture.mod") && x.Contains("HostSetting") && x.Contains(RequestPacket.Token)) &&
            Boundary.MapStarts == 0, "authenticated mod mismatch updates chat and logs host property hashes but cannot admit a start");
        Receive(Reply(RequestPacket));
        Check(Boundary.MapStarts == 1, "an actual acknowledgement resolves an observed mismatch");

        Reset(); Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Mp.activeLobby.mapFileName = "previous.map"; Mp.activeLobby.crc = "";
        Mp.activeLobby.members.RemoveAt(0); Boundary.Settings = "not synchronized";
        Receive(request, 2001);
        Check(Boundary.Captures == 0 && Boundary.Popups == 0 &&
            Boundary.Logs.Any(x => x.Contains("changed=Map,Slots,Mods")) &&
            Boundary.Logs.Any(x => x.Contains("property=HostSetting")),
            "a proposal arriving before map, roster and mod settings logs all differences and waits");
        Mp.activeLobby.mapFileName = "readiness.map"; Mp.activeLobby.crc = "17";
        Mp.activeLobby.members.Insert(0, new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(2001) });
        Boundary.Settings = "host-settings";
        typeof(MapRecordLoadCoordinator).GetField("fingerprintCheckedAt", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, 0L);
        Tick();
        Check(Boundary.Sent.OfType<MapRecordReadinessPacket>().Last().Value.Operation == 1 && Boundary.Captures == 1,
            "delayed map, roster and host settings can converge and then acknowledge");

        Reset(); Mp.activeLobby.mapFileName = "Arena.v1"; Mp.activeLobby.crc = "0"; Start();
        request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Mp.activeLobby.mapFileName = "Arena.v2"; Mp.activeLobby.crc = "0"; Receive(request, 2001);
        Check(Boundary.Captures == 0 && Boundary.Sent.OfType<MapRecordReadinessPacket>().Single().Value.Operation ==
            MapRecordReadinessPacket.ObservationOperation && Boundary.Logs.Any(x => x.Contains("changed=Map")),
            "distinct published map names with a dot cannot alias at CRC zero");

        Reset(); Start(); request = Reply(RequestPacket, 0); request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Boundary.Settings = "mismatch"; Boundary.SendOk = false;
        Receive(request, 2001);
        typeof(MapRecordLoadCoordinator).GetField("waitNoticeAt", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, DateTime.UtcNow.AddSeconds(-1));
        Tick();
        Check(Boundary.WaitingLocal.Single().Contains(UiText.English("LobbyLaunch.MapCategory.Mods")), "client explains the wait locally if the status send fails");

        Reset(); Start(); request = RequestPacket;
        Mp.activeLobby.members.Add(new Platform_Multiplayer.MPLobbyMember { id = new Steamworks.CSteamID(3), SkirmishMember = true });
        Receive(Reply(request));
        Check(Boundary.MapStarts == 0 && Boundary.Broadcast.Single().Contains(UiText.English("LobbyLaunch.MapCategory.Ai")) &&
            Boundary.Logs.Any(text => text.Contains(request.Token) && text.Contains("ai=0") && text.Contains("ai=1")),
            "actual AI changes block GO and log both states under the shared attempt id");

        Reset(); Start(); request = RequestPacket; Boundary.Settings = "changed"; Receive(Reply(request));
        Check(Boundary.Broadcast.Single().Contains(UiText.English("LobbyLaunch.MapCategory.Mods")) &&
            Boundary.Logs.Any(text => text.Contains("fixture.mod.HostSetting: ") && text.Contains(" -> ") && text.Contains(request.Token)),
            "mod drift identifies the owner and property in the correlated error");
        Boundary.Settings = "host-settings"; Start(); request = RequestPacket; Boundary.Settings = "changed"; Receive(Reply(request));
        Check(Boundary.Broadcast.Count == 2 && Boundary.Logs.Count(text => text.Contains("MAP_RECORD_LOAD_BLOCKED")) == 2,
            "two equal rejected attempts each reach error logging and chat");

        Reset(); Start(); request = RequestPacket;
        var clientCancel = Reply(request, 3); clientCancel.Reason = "client rejected a record";
        Receive(clientCancel, 2001);
        Check(Boundary.Broadcast.Count == 0, "a host packet echo cannot masquerade as a client rejection");
        Receive(clientCancel); Receive(clientCancel);
        Check(Boundary.Broadcast.Single().Contains("peer-2002 could not prepare the map: client rejected a record.") &&
            Boundary.Logs.Any(text => text.Contains(request.Token)),
            "host reports the rejecting client once in lobby chat");
        request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Receive(request, 2001);
        var hostCancel = Reply(request, 3); hostCancel.Reason = "host rejected start";
        Mp.activeLobby.crc = "18"; Receive(hostCancel, 2001);
        Check(Boundary.Broadcast.Count == 0 && Boundary.LocalChat.Count == 0 &&
            Boundary.Logs.Any(text => text.Contains(request.Token) && text.Contains("host cancellation")),
            "authenticated host cancellation still logs after map metadata changed and does not echo chat");
        request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Boundary.SendOk = false; Boundary.DuringCapture = () => throw new IOException("fixture local read failed"); Receive(request, 2001);
        Check(Boundary.LocalChat.Count == 1, "client displays its rejection locally if forwarding fails");
        request.Token = Guid.NewGuid().ToString("N");
        Reset(client: true); Boundary.DuringCapture = () => throw new IOException("fixture local read failed"); Receive(request, 2001);
        Check(Boundary.LocalChat.Count == 0 && Boundary.Broadcast.Count == 0 &&
            Boundary.Sent.OfType<MapRecordReadinessPacket>().Single().Value.Operation == 3,
            "successful client rejection forwards only to the host");

        Reset(client: true); var legacy = Reply(request, 0); legacy.Token = Guid.NewGuid().ToString("N"); legacy.Version = MapRecordReadinessPacket.PreviousVersion; legacy.Metadata = null;
        Receive(legacy, 2001);
        Check(Boundary.LocalChat.Single().Contains("protocol " + MapRecordReadinessPacket.PreviousVersion) &&
            Boundary.Sent.OfType<MapRecordReadinessPacket>().Single().Value.Version == MapRecordReadinessPacket.PreviousVersion,
            "client rejects a v2 host and returns a scoped v2 cancellation");

        Reset(solo: true); Start(); Boundary.DuringPrepare = () => Boundary.Settings = "changed at final preparation";
        Check(!ValidateMapStart() && Boundary.Broadcast.Single().Contains(UiText.English("LobbyLaunch.MapCategory.Mods")),
            "final admission checks the fingerprint after applying configuration");
        Reset(solo: true); Start(); Boundary.Prepare = false;
        Check(!ValidateMapStart() && Boundary.Broadcast.Single().Contains(UiText.English("LobbyLaunch.MapConfigurationWaiting")),
            "pending configuration gets its own start-blocking reason");

        Reset(); Boundary.SaveRecords = new[] { Present(1) }; Save();
        var saveRequest = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
        var saveReply = Reply(saveRequest);
        saveReply.Time = saveRequest.Time;
        saveReply.Records = new[] { Present(2) };
        Boundary.Receive(saveReply, 2002);
        string hostRecordHash = Sha256Hex.Format(saveRequest.Records[0].Hash);
        string peerRecordHash = Sha256Hex.Format(saveReply.Records[0].Hash);
        string saveWarningLog = Boundary.Logs.Single(text => text.Contains("SAVE_RECORD_MISMATCH"));
        Check(Boundary.SaveStarts == 1 && saveWarningLog.Contains(saveRequest.Token) &&
            saveWarningLog.Contains("role=host") && saveWarningLog.Contains("phase=peer-comparison") &&
            saveWarningLog.Contains(Path.GetFileName(Boundary.Path)) &&
            saveWarningLog.Contains("localSaveSha256=" + Sha256Hex.Of(File.ReadAllBytes(Boundary.Path))) &&
            saveWarningLog.Contains("expectedSettingsFingerprint=" + saveRequest.Fingerprint) &&
            saveWarningLog.Contains("observedSettingsFingerprint=" + saveRequest.Fingerprint) &&
            saveWarningLog.Contains("peerSteamId=2002") && saveWarningLog.Contains("foreign.mod") &&
            saveWarningLog.Contains("foreign-record") && saveWarningLog.Contains("hostState=Present") &&
            saveWarningLog.Contains("peerState=Present") &&
            saveWarningLog.Contains("hostRecordSha256=" + hostRecordHash) &&
            saveWarningLog.Contains("peerRecordSha256=" + peerRecordHash),
            "save record mismatch logs both stored record hashes separately from matching settings");
        Check(!Boundary.Broadcast.Single().Contains(hostRecordHash) &&
            !Boundary.Broadcast.Single().Contains(peerRecordHash) &&
            !Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 3),
            "record hash diagnostics are local and an advisory difference does not cancel the save");

        Reset(solo: true); Boundary.SaveVeto = true; Save();
        Check(Boundary.SaveStarts == 0 && Boundary.Broadcast.Single().Contains("fixture save veto") &&
            Boundary.Logs.Any(text => text.Contains("SAVE_SETTINGS_LOAD_BLOCKED")),
            "prepared save veto logs and announces through the same lobby status boundary");

        Reset(solo: true); Save(); Boundary.SaveVeto = true;
        for (int retry = 0; retry < 2; retry++)
        {
            bool retryRejected = false;
            try { SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); }
            catch (InvalidOperationException) { retryRejected = true; }
            Check(retryRejected, "an automatic save retry still fails closed");
        }
        Check(Boundary.Broadcast.Count == 1 && Boundary.Logs.Count(text => text.Contains("SAVE_SETTINGS_LOAD_BLOCKED")) == 1,
            "automatic retries of a rejected save admission produce one announcement");
        Boundary.PublishedStart = "confirmed-save";
        Check(!Refresh() && Mp.activeLobby.startGame == string.Empty, "a rejected multiplayer save no longer exposes its published start value");
        Boundary.PublishedStart = null;

        // Peers classify a mission from their own launch-origin provider, so the origin is part of
        // the compared lobby state; an ordinary lobby keeps the fingerprint it had without it.
        Reset(); Start(); string plainFingerprint = RequestPacket.Fingerprint;
        Boundary.Origin = new APIShared.GameModes.CustomizedLaunchOrigin(APIShared.GameModes.CustomizedLaunchOriginKind.CoopTrail, -1, 2, 5, false, true, false);
        Reset(); Start(); string customizedFingerprint = RequestPacket.Fingerprint;
        Boundary.Origin = new APIShared.GameModes.CustomizedLaunchOrigin(APIShared.GameModes.CustomizedLaunchOriginKind.CoopTrail, -1, 2, 6, false, true, false);
        Reset(); Start(); string otherMissionFingerprint = RequestPacket.Fingerprint;
        Boundary.Origin = default;
        Reset(); Start();
        Check(customizedFingerprint != plainFingerprint && otherMissionFingerprint != customizedFingerprint &&
            RequestPacket.Fingerprint == plainFingerprint,
            "a customized launch origin is part of the lobby agreement and absent from an ordinary lobby's fingerprint");

        Reset(); Start(); request = RequestPacket; Receive(Reply(request));
        var releasedCancel = Reply(request, 3); releasedCancel.Reason = "peer rejection after GO";
        Receive(releasedCancel);
        Check(!ValidateMapStart() && Boundary.Broadcast.Count == 1,
            "a GO already published for a cancelled map does not log or announce a second rejection");
        Check(Boundary.StartWithdrawals == 1, "the host withdraws its published GO when the released map is cancelled before loading");

        Reset(solo: true); Save();
        Boundary.Settings = "changed after save publication";
        typeof(SavegameLoadCoordinator).GetField("fingerprintCheckedAt", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, 0L);
        APIShared.Presentation.UiWorkRuntime.Ticks["internal/20-save-load"]();
        bool rejectedPublishedSave = false;
        try { SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); }
        catch (InvalidOperationException) { rejectedPublishedSave = true; }
        Check(rejectedPublishedSave && Boundary.Broadcast.Count == 1,
            "a save start value already published for a cancelled attempt does not announce a second rejection");

        Reset(); Start();
        var envelope = new MapRecordReadinessPacket { Value = RequestPacket };
        var wire = MessagePackSerializer.Serialize(envelope);
        Check(wire.SequenceEqual(MessagePackSerializer.Serialize(envelope.Value)), "separate packet identity reuses the common readiness wire layout");
        var roundTrip = MessagePackSerializer.Deserialize<MapRecordReadinessPacket>(wire);
        Check(roundTrip.Value.Token == envelope.Value.Token && roundTrip.Value.Fingerprint == envelope.Value.Fingerprint, "actual explicit formatter round trip");
        Reset(solo:true);
        APIShared.Economy.WorkerProductionAgreement.SetPreparedSavePath("previous-save.sav");
        MapRecordLoadCoordinator.PrepareSelectedProductionData(null,true);
        Check(APIShared.Economy.WorkerProductionAgreement.PreparedDataPath==Path.GetFullPath(Boundary.Path),
            "The actual selected map replaces a previous save before Ready/Play");
        var selectedView=new CrusaderDE.FRONT_Multiplayer{currentLobby=Mp.activeLobby};
        selectedView.Select(new FileHeader{fileName="local-selected",filePath=Boundary.Path,crc=456});
        Mp.activeLobby.crc=null;Mp.activeLobby.mapFileName="stale-network-name";
        Check(MapRecordLoadCoordinator.PrepareSelectedProductionData(selectedView,false) &&
            APIShared.Economy.WorkerProductionAgreement.PreparedDataPath==Path.GetFullPath(Boundary.Path),
            "Solo Play and solo Coop use the exact receiver selection even though their dummy lobby never publishes CRC");
        Check(!MapRecordLoadCoordinator.PrepareSelectedProductionData(selectedView,true) &&
            APIShared.Economy.WorkerProductionAgreement.PreparedDataPath==null,
            "Early network Ready without CRC waits and never substitutes the solo receiver header");
        Mp.activeLobby.mapFileName="readiness.map";Mp.activeLobby.crc="17";
        Check(MapRecordLoadCoordinator.PrepareSelectedProductionData(selectedView,true),
            "A subsequently published network name/CRC resumes canonical selection preparation");
        Boundary.LookupHeader=new FileHeader{fileName="readiness.map",filePath=Boundary.Path,crc=18};
        bool rejected=false;try{MapRecordLoadCoordinator.PrepareSelectedProductionData(selectedView,true);}catch(InvalidDataException){rejected=true;}
        Check(rejected,"A valid network CRC is never relaxed to a different cached header or solo selection");
        Boundary.LookupHeader=null;
        selectedView.Select(new FileHeader{fileName="",filePath=Boundary.Path});
        rejected=false;try{MapRecordLoadCoordinator.PrepareSelectedProductionData(selectedView,false);}catch(InvalidDataException){rejected=true;}
        Check(rejected,"A local start needs a valid current selected header rather than old lobby data");
        APIShared.Economy.WorkerProductionAgreement.Waiting=true;Start();
        Check(Boundary.MapStarts==0,"Pending map production requirements delay GO even after all map-record peers match");
        APIShared.Economy.WorkerProductionAgreement.Waiting=false;Tick();
        Check(Boundary.MapStarts==1,"The existing map tick releases GO after production requirements agree");
        APIShared.Economy.WorkerProductionAgreement.Blocked=true;
        int mapProductionChecks=APIShared.Economy.WorkerProductionAgreement.Checks;
        Check(!ValidateMapStart() &&
            APIShared.Economy.WorkerProductionAgreement.Checks>mapProductionChecks &&
            !MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path,true),
            "Final map production failure prevents creating a native admission ticket");
        Reset(solo:true);APIShared.Economy.WorkerProductionAgreement.Blocked=true;Start();
        Check(Boundary.MapStarts==0 && Boundary.Popups>0,"Invalid map production records visibly block GO");

        Reset();Start();request=Reply(RequestPacket,0);request.Token=Guid.NewGuid().ToString("N");
        Reset(client:true);APIShared.Economy.WorkerProductionAgreement.Waiting=true;Receive(request,2001);
        Check(!Boundary.Sent.OfType<MapRecordReadinessPacket>().Any(packet=>packet.Value.Operation==1),
            "A client cannot ACK matching map bytes while production requirements are pending");
        APIShared.Economy.WorkerProductionAgreement.Waiting=false;Tick();
        Check(Boundary.Sent.OfType<MapRecordReadinessPacket>().Count(packet=>packet.Value.Operation==1)==1,
            "The existing client map tick acknowledges once production requirements match");

        Reset(solo:true);APIShared.Economy.WorkerProductionAgreement.Waiting=true;Save();
        Check(Boundary.SaveStarts==0,"Pending production agreement waits without releasing Vanilla or cancelling preparation");
        APIShared.Economy.WorkerProductionAgreement.Waiting=false;
        APIShared.Presentation.UiWorkRuntime.Ticks["internal/20-save-load"]();
        Check(Boundary.SaveStarts==1,"The existing save tick releases exactly once after production agreement completes");
        Reset(solo:true);APIShared.Economy.WorkerProductionAgreement.Blocked=true;Save();
        Check(Boundary.SaveStarts==0 && Boundary.Popups>0,"Blocking production requirements visibly reject before Vanilla save loading");
        Reset(solo:true);Boundary.Path=Path.Combine(AppContext.BaseDirectory,"save-name.sav");File.WriteAllText(Boundary.Path,"valid saved world");
        Save();APIShared.Economy.WorkerProductionAgreement.Blocked=true;
        int admittedProductionChecks=APIShared.Economy.WorkerProductionAgreement.Checks;
        bool productionRejected=false;
        try{SavegameLoadCoordinator.ValidateStart(Boundary.Path,true);}catch(InvalidOperationException){productionRejected=true;}
        Check(productionRejected && APIShared.Economy.WorkerProductionAgreement.Checks>admittedProductionChecks &&
            !SavegameLoadCoordinator.IsLoadingMultiplayerSave,"Final production rejection revokes admission before native loading");

        Reset(); Boundary.SaveGuardWaiting = true; Save(); SaveTick();
        saveRequest = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
        Check(Boundary.SaveExchangeChecks == 1 && Boundary.SaveRouteRefreshes == 1 && Boundary.SaveStarts == 0,
            "Host refreshes its packet route report and drives simulation exchange before the client acknowledgement, once per retry");
        saveReply = Reply(saveRequest);
        saveReply.Time = saveRequest.Time;
        Boundary.Receive(saveReply, 2002);
        Check(Boundary.SaveStarts == 0 && !Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation >= 2),
            "After file acknowledgement, a pending simulation guard retains the host attempt without publishing release or cancellation");
        Boundary.SaveGuardWaiting = false; SaveTick(); SaveTick();
        Check(Boundary.SaveStarts == 1 && Boundary.Sent.OfType<SavegameLoadPacket>().Count(packet => packet.Operation == 2) == 1,
            "The waiting host releases that attempt once after the simulation acknowledgement arrives");

        Reset(); Save();
        typeof(SavegameLoadCoordinator).GetField("waitNoticeAt", BindingFlags.NonPublic | BindingFlags.Static)
            .SetValue(null, DateTime.UtcNow.AddSeconds(-1));
        SaveTick(); SaveTick();
        Check(Boundary.WaitingBroadcast.SequenceEqual(new[] { "Waiting for confirmation from peer-2002." }),
            "The save-wait notification resolves the positional placeholder and announces the peer only once");

        Reset(); Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Waiting; Save();
        Check(Boundary.SaveRouteRefreshes == 1 && Boundary.SaveExchangeChecks == 1 && Boundary.SaveStarts == 0,
            "A route report waiting on Steam must allow the save's simulation exchange to proceed in parallel");
        Reset(); Boundary.MapRouteState = APIShared.Lobby.LobbyLaunchGuardState.Rejected; Save();
        Check(Boundary.SaveStarts == 0 && Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 3),
            "A genuine packet route mismatch rejects the save before any client acknowledgement");

        void BeginWaitingClient()
        {
            Reset(client: true);
            saveRequest.Token = Guid.NewGuid().ToString("N");
            Boundary.SaveGuardWaiting = true;
            Boundary.Receive(saveRequest, 2001);
        }
        BeginWaitingClient();
        Check(Boundary.Sent.Count == 0, "A waiting client sends neither a save acknowledgement nor a cancellation");
        Boundary.SaveGuardWaiting = false; SaveTick(); SaveTick();
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Single().Operation == 1,
            "A later simulation decision releases the client acknowledgement exactly once");

        BeginWaitingClient();
        Boundary.SaveVeto = true; SaveTick();
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Single().Operation == 3,
            "A confirmed conflict still cancels a waiting save attempt immediately");

        BeginWaitingClient();
        typeof(SavegameLoadCoordinator).GetField("deadline", BindingFlags.NonPublic | BindingFlags.Static)
            .SetValue(null, DateTime.UtcNow.AddSeconds(-1));
        SaveTick(); Boundary.SaveGuardWaiting = false; SaveTick();
        Check(Boundary.Sent.OfType<SavegameLoadPacket>().Single().Operation == 3 &&
            Boundary.Logs.Any(text => text.Contains("timed out") && text.Contains("simulation acknowledgement pending")),
            "An expired save attempt reports the pending stage and cannot acknowledge a late decision");

        Reset(solo: true); Boundary.Path = Path.Combine(AppContext.BaseDirectory, "save-name.sav");
        File.WriteAllText(Boundary.Path, "valid saved world");
        Save(); Boundary.SaveGuardWaiting = true;
        bool waitingRejected = false;
        try { SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); }
        catch (InvalidOperationException) { waitingRejected = true; }
        Check(waitingRejected && !SavegameLoadCoordinator.IsLoadingMultiplayerSave && Boundary.Broadcast.Count == 1,
            "Loss of a simulation decision after release fails closed at the native boundary");

        Reset(); StageLateSaveFile(); Save();
        var lateSave = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 0);
        var lateSaveReply = Reply(lateSave);
        lateSaveReply.Time = lateSave.Time;
        Boundary.Receive(lateSaveReply, 2002);
        Check(Boundary.SaveStarts == 1 && MultiplayerSavePreparation.Current?.Phase == MultiplayerSavePreparationPhase.Released,
            "fixture released the prepared native save after agreement");
        SavegameLoadCoordinator.ValidateStart(Boundary.Path, true);
        SavegameLoadCoordinator.RejectNativeAdmission(Guid.NewGuid().ToString("N"), "stale failure");
        Check(SavegameLoadCoordinator.IsLoadingMultiplayerSave && MultiplayerSavePreparation.Current?.OperationId == lateSave.Token &&
            !Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 3),
            "a stale late rejection leaves the released replacement save and its permission intact");
        SavegameLoadCoordinator.RejectNativeAdmission(lateSave.Token, "native simulation rules unavailable");
        var lateSaveCancellation = Boundary.Sent.OfType<SavegameLoadPacket>().Single(packet => packet.Operation == 3);
        Check(lateSaveCancellation.Token == lateSave.Token && lateSaveCancellation.Reason == "native simulation rules unavailable" &&
            MultiplayerSavePreparation.Current == null && !SavegameLoadCoordinator.IsLoadingMultiplayerSave,
            "a failure after save admission cancels its original preparation over the existing transport");
        bool lateSaveRetryRejected = false;
        try { SavegameLoadCoordinator.ValidateStart(Boundary.Path, true); }
        catch (InvalidOperationException) { lateSaveRetryRejected = true; }
        Check(lateSaveRetryRejected && Boundary.Broadcast.Count == 1,
            "Vanilla cannot retry the rejected save start and announce the same failure twice");

        Reset(client: true); StageLateSaveFile();
        lateSave.Token = Guid.NewGuid().ToString("N");
        Boundary.Receive(lateSave, 2001);
        Check(MultiplayerSavePreparation.Current?.Phase == MultiplayerSavePreparationPhase.Acknowledged,
            "fixture acknowledged the replacement save before native admission");
        Check(!SavegameLoadCoordinator.RejectNativeAdmission(Guid.NewGuid().ToString("N"),
            "stale peer failure", receivedFromPeer: true) && MultiplayerSavePreparation.Current != null,
            "a stale peer fault cannot cancel a different pending save");
        Check(SavegameLoadCoordinator.RejectNativeAdmission(lateSave.Token,
            "native simulation rules unavailable", receivedFromPeer: true) && MultiplayerSavePreparation.Current == null &&
            !Boundary.Sent.OfType<SavegameLoadPacket>().Any(packet => packet.Operation == 3),
            "a direct failure before native admission prevents the acknowledged save start without relaying the fault");

        void StageLateSaveFile()
        {
            Boundary.Path = Path.Combine(AppContext.BaseDirectory, "late-native-admission.sav");
            File.WriteAllText(Boundary.Path, "test save for native admission");
        }

        Reset(); Start(); var lateMap = RequestPacket; Receive(Reply(lateMap));
        Check(ValidateMapStart(), "fixture entered native map admission");
        MapRecordLoadCoordinator.RejectNativeAdmission(Guid.NewGuid().ToString("N"), "stale failure");
        Check(MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true),
            "a stale late rejection leaves a replacement map's native ticket intact");
        MapRecordLoadCoordinator.RejectNativeAdmission(lateMap.Token, "native simulation rules unavailable");
        var lateMapCancellation = Boundary.Sent.OfType<MapRecordReadinessPacket>().Single(packet => packet.Value.Operation == 3).Value;
        Check(lateMapCancellation.Token == lateMap.Token &&
            !MapRecordLoadCoordinator.ValidateNativeAdmission(Boundary.Path, true) && !ValidateMapStart() && Boundary.Broadcast.Count == 1,
            "a failure after map admission cancels its original preparation and invalidates the native ticket");
        TestSavePreparingDispatch();
        TestManualRepeatedLoadsWithoutConsumer();
        TestMapLobbyPacketAuthority();
        TestAiHostRecordOverlay();
        TestAutoTradeHostRecordSelection();
        MapRecordLoadCoordinator.FinishLoad(); SavegameLoadCoordinator.FinishLoad();
        Console.WriteLine("PASS: " + checks + " production map-readiness checks: all-peer records, authority, immutable native tickets, file changes, selection changes and mutual save/map exclusion.");
    }
}
