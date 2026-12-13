using System;
using System.Collections.Generic;
using System.Threading;
using APIShared.Internal;
using APIShared.Networking;
using APIShared.Savegames;
using SHCDESE.API;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APIShared.Buildings.Variants
{
    /// <summary>Shared registry of building variants: which live buildings are a mod's own kind of a native building.</summary>
    /// <remarks>
    /// <para>The registry owns identity, marks, saving and the AI castle plan path. Buttons, art, texts and gameplay rules
    /// stay with the consumer. A building carries at most one variant; the first valid mark is kept.</para>
    /// <para>Register variants, observers and planners once at startup on the initialized Unity thread, before the first
    /// mission and identically on every peer. Registrations live for the process.</para>
    /// <para>Marks change only in the simulation. <see cref="Current"/> can be read from any thread.</para>
    /// <para>No tick or frame work and no building-table scan: lifecycle and native build events drive everything.</para>
    /// </remarks>
    public static partial class BuildingVariants
    {
        private const string SaveIdentifier = "APIShared.BuildingVariants";
        private const string MarksEntry = "marks", PlansEntry = "plans";
        // The repair record: the length of the marks entry, then both entries at their largest.
        internal const int MaximumResyncBytes = sizeof(int) + BuildingVariantLedger.WorstCaseMarkBytes + BuildingVariantLedger.WorstCasePlanBytes;
        private static readonly object Gate = new object();
        private static readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);
        private static BuildingVariantLedger ledger = new BuildingVariantLedger(ReadLive);
        private static BuildingVariantView view = BuildingVariantView.Empty;
        private static readonly BuildingVariantNotifier notifier = new BuildingVariantNotifier(Report);
        private static StableAuthenticatedChoreChannel<BuildingVariantPacket> channel;
        private static object engineMonitor;
        private static bool initialized;
        private static int variantCount, markCount, restoredByRepair, repairCovered;
        private static string initializationFailure = "APIShared has not initialized the building variants yet.";

        // A loaded record waits here for its native world; a map's record joins the started mission instead of replacing it.
        private static BuildingVariantLedger.Record pendingRecord;
        private static bool pendingFromMap;
        private static VersionedSaveLoadSource pendingSource;

        // ================================================================ registration

        /// <summary>Registers a variant. False with a reason for invalid or duplicate data, on another thread than Unity's,
        /// or when the shared services are unavailable; the consumer's buildings must then stay Vanilla.</summary>
        public static bool TryRegister(BuildingVariantRegistration registration, out BuildingVariant variant, out string reason)
        {
            variant = null;
            if (!CanRegister(out reason)) return false;
            if (registration == null || !new BuildingVariantKey(registration.OwnerGuid, registration.VariantId).IsValid ||
                registration.BuildingType == 0)
            { reason = "An owner GUID and a variant ID of at most 128 characters and a building type are required."; return false; }
            if (!EnsureChannel(out reason)) return false;
            var created = new BuildingVariant(registration);
            lock (Gate)
            {
                if (!ledger.TryAddVariant(created)) { reason = "Duplicate building variant: " + created; return false; }
                variantCount++;
            }
            EnsureRuntime();
            variant = created;
            reason = "";
            return true;
        }

        /// <summary>Finds a registered variant of any mod.</summary>
        public static bool TryFind(string ownerGuid, string variantId, out BuildingVariant variant)
        {
            lock (Gate) variant = ledger.Find(new BuildingVariantKey(ownerGuid, variantId));
            return variant != null;
        }

        /// <summary>Observes changes of all variants' marks.</summary>
        /// <remarks>Callbacks run synchronously on the thread that changed the mark: the simulation during play, the loading
        /// thread around a load. Order is ordinal by owner GUID and ID. Each change reaches every observer before any change
        /// which a callback causes, such as a value set or an unmark from the simulation; that change follows next. No lock
        /// of the registry is held during a callback. Exceptions are isolated. There is no replay; read
        /// <see cref="Current"/> for the present state.</remarks>
        public static bool TryRegisterObserver(string ownerGuid, string registrationId, Action<BuildingVariantChange> callback, out string reason)
        {
            if (!CanRegister(out reason)) return false;
            if (callback == null || !new BuildingVariantKey(ownerGuid, registrationId).IsValid)
            { reason = "An owner GUID, an ID and a callback are required."; return false; }
            if (!notifier.TryAdd(new BuildingVariantNotifier.Observer(ownerGuid, registrationId, callback)))
            { reason = "Duplicate building variant observer: " + ownerGuid + "/" + registrationId; return false; }
            reason = "";
            return true;
        }

        private static bool CanRegister(out string reason)
        {
            reason = "";
            if (!UnityMainThreadDispatch.IsMainThread) reason = "Building variants must be registered on the initialized Unity thread.";
            else if (!initialized)
            {
                // A consumer's readiness callback can run before APIShared's own startup step.
                try { Initialize(); }
                catch { }
                if (!initialized) reason = initializationFailure;
            }
            return reason.Length == 0;
        }

        // ================================================================ reading

        /// <summary>All marked buildings of installed variants. Any thread; keep the reference for one consistent reading.</summary>
        public static BuildingVariantView Current => Volatile.Read(ref view);

        /// <summary>Whether this building identity carries the variant; any thread, no lock, no allocation.</summary>
        /// <remarks>Suitable for paint and panel selectors, for example with the ID and GlobalId of a building panel context.</remarks>
        public static bool IsMarked(BuildingVariant variant, int buildingId, uint globalId) =>
            variant != null && Current.TryGet(buildingId, globalId, out BuildingVariantMark mark) && ReferenceEquals(mark.Variant, variant);

        // ================================================================ simulation

        /// <summary>Marks a living building as the variant.</summary>
        /// <remarks>Only from deterministic simulation code which runs identically on every peer, for example a Script
        /// Extender building event or a simulation tick. Another variant's valid mark is kept.</remarks>
        public static BuildingVariantMarkResult TryMark(BuildingVariant variant, int buildingId, uint globalId)
        {
            if (variant == null) throw new ArgumentNullException(nameof(variant));
            return IsSimulation() ? Mark(variant, buildingId, globalId, BuildingVariantOrigin.Simulation)
                : new BuildingVariantMarkResult(BuildingVariantMarkStatus.NotSimulation);
        }

        /// <summary>Ends the variant's own mark; same rules as <see cref="TryMark"/>. False without such a mark.</summary>
        public static bool TryUnmark(BuildingVariant variant, int buildingId, uint globalId)
        {
            if (variant == null) throw new ArgumentNullException(nameof(variant));
            if (!IsSimulation()) return false;
            BuildingVariantMark? ended;
            lock (Gate)
            {
                if (!ledger.TryUnmark(variant, buildingId, globalId, out ended)) return false;
                Publish();
            }
            NotifyEnded(ended);
            return true;
        }

        /// <summary>Sets the mark's saved 32-bit value; same rules as <see cref="TryMark"/>. False without such a mark.</summary>
        public static bool TrySetValue(BuildingVariant variant, int buildingId, uint globalId, uint value)
        {
            if (variant == null) throw new ArgumentNullException(nameof(variant));
            if (!IsSimulation()) return false;
            lock (Gate)
            {
                if (!ledger.TrySetValue(variant, buildingId, globalId, value, out bool changed)) return false;
                if (!changed) return true;
                Publish();
            }
            Notify(new BuildingVariantChange(BuildingVariantChangeKind.ValueChanged,
                new BuildingVariantMark(variant, buildingId, globalId, value)));
            return true;
        }

        // The engine runs every simulation step inside this monitor; a thread without it is not the simulation.
        private static bool IsSimulation() => engineMonitor != null && Monitor.IsEntered(engineMonitor);

        // The variant's predicates run outside Gate; the ledger checks the building and its claim again before committing.
        private static BuildingVariantMarkResult Mark(BuildingVariant variant, int id, uint globalId, BuildingVariantOrigin origin)
        {
            var ended = new List<BuildingVariantMark>(0);
            BuildingVariantMarkResult result = BuildingVariantMarking.Mark(Gate, () => ledger, Publish, variant, id, globalId, origin, ended);
            foreach (BuildingVariantMark mark in ended) NotifyEnded(mark);
            if (result.Status == BuildingVariantMarkStatus.Marked)
                Notify(new BuildingVariantChange(BuildingVariantChangeKind.Marked, new BuildingVariantMark(variant, id, globalId, 0), origin));
            else if (result.Status == BuildingVariantMarkStatus.Conflict)
                ConflictReport.Record("Building variants", "one building", result.Detail, variant.ToString(), "the existing mark is kept");
            return result;
        }

        // Caller holds Gate.
        private static void Publish()
        {
            Volatile.Write(ref view, ledger.CreateView());
            Volatile.Write(ref markCount, ledger.MarkCount);
            Volatile.Write(ref planSteps, ledger.PlanStepCount);
        }

        private static void NotifyEnded(BuildingVariantMark? ended)
        {
            if (ended.HasValue) Notify(new BuildingVariantChange(BuildingVariantChangeKind.Ended, ended.Value));
        }

        private static void Notify(BuildingVariantChange change) => notifier.Notify(change);

        private static void NotifyReplaced()
        {
            Notify(new BuildingVariantChange(BuildingVariantChangeKind.Cleared));
            foreach (BuildingVariantMark mark in Current.Marks)
                Notify(new BuildingVariantChange(BuildingVariantChangeKind.Restored, mark, BuildingVariantOrigin.Restored));
        }

        // ================================================================ owner request

        /// <summary>Asks every peer to mark a building owned by the local player. Requires the initialized Unity thread.</summary>
        /// <remarks>An authenticated Chore: each peer marks in the same tick if the sender owns the building and
        /// <see cref="TryMark"/>'s conditions hold. Rejections are silent; observe the mark instead.</remarks>
        public static NetworkSendResult RequestMark(BuildingVariant variant, int buildingId, uint globalId)
        {
            if (variant == null) throw new ArgumentNullException(nameof(variant));
            if (!UnityMainThreadDispatch.IsMainThread || channel == null)
                return ChoreSendPolicy.Result(NetworkSendStatus.Unavailable, "Building variant requests require the initialized Unity thread.");
            var packet = new BuildingVariantPacket(variant.Identity, buildingId, globalId);
            if (!packet.IsValid) return ChoreSendPolicy.Result(NetworkSendStatus.Invalid, "Invalid building variant request.");
            if (!variant.IsEnabled()) return ChoreSendPolicy.Result(NetworkSendStatus.Disabled, "The building variant is disabled.");
            return channel.Send(packet);
        }

        /// <summary>Whether a multiplayer resynchronization also repairs the marks. Known after the first registered variant.</summary>
        /// <remarks>False when the shared repair capacity was already taken by other mods. Marks then stay as each peer has
        /// them after a resynchronization, which can leave peers with different marks until the mission ends; a consumer whose
        /// gameplay depends on equal marks should then keep its variants inactive in multiplayer.</remarks>
        public static bool IsRepairCovered => Volatile.Read(ref repairCovered) != 0;

        // Registered with the first variant, so processes without variants keep their channel set.
        private static bool EnsureChannel(out string reason)
        {
            reason = "";
            if (channel != null) return true;
            try
            {
                if (!Multiplayer.MultiplayerResyncData.TryRegister<BuildingVariantLedger>(APISharedPlugin.PluginGuid, "building-variants", 1,
                    MaximumResyncBytes, CaptureRepair, PrepareRepair, CommitRepair, out string repairReason))
                    Report("marks are not part of the multiplayer repair (IsRepairCovered is false): " + repairReason, null);
                else if (!Multiplayer.MultiplayerResyncEvents.TryRegister(APISharedPlugin.PluginGuid, "building-variants",
                    () => { }, NotifyRepaired, out repairReason))
                {
                    Volatile.Write(ref repairCovered, 1);
                    Report("multiplayer repair notification is not covered: " + repairReason, null);
                }
                else Volatile.Write(ref repairCovered, 1);
                channel = ApiShared.ForMod(APISharedPlugin.PluginGuid).Network.RegisterStableAuthenticatedChore<BuildingVariantPacket>(
                    "building-variants/mark", 1, Execute, new AuthenticatedChoreChannelOptions<BuildingVariantPacket>
                    { MaximumPayloadBytes = 1024, ValidatePayload = packet => packet.IsValid });
                return true;
            }
            catch (Exception error) { reason = "Building variant Chore registration failed: " + error.Message; return false; }
        }

        // Runs in the native simulation on every peer, including the sender.
        private static void Execute(AuthenticatedChoreMessage<BuildingVariantPacket> message)
        {
            BuildingVariant variant;
            lock (Gate) variant = ledger.Find(message.Packet.Key);
            BuildingVariantLive? live = ReadLive(message.Packet.BuildingId);
            if (variant != null && live.HasValue && live.Value.GlobalId == message.Packet.GlobalId && live.Value.Owner == message.SenderPlayerId)
                Mark(variant, message.Packet.BuildingId, message.Packet.GlobalId, BuildingVariantOrigin.Player);
        }

        // ================================================================ lifetime

        // Once; needs the mission lifecycle. Throws when the registry cannot work, which leaves every registration refused.
        internal static void Initialize()
        {
            if (initialized) return;
            engineMonitor = EngineMonitor.Current;
            if (engineMonitor == null) { initializationFailure = "The engine monitor is unavailable."; throw new InvalidOperationException(initializationFailure); }
            if (!ApiShared.ForMod(APISharedPlugin.PluginGuid).TryGetMissionLifecycle(out var missions, out var diagnostic) ||
                !missions.TryRegisterObserver("building-variants", OnMissionStart, OnMissionEnd, OnMissionInitialization, out diagnostic))
            { initializationFailure = "The mission lifecycle is unavailable: " + diagnostic?.Reason; throw new InvalidOperationException(initializationFailure); }
            // Registered even without any variant, so that saving keeps the marks of variants which are not installed.
            // Maps too: a variant placed in the map editor keeps its identity in the map file.
            var save = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, SaveIdentifier, 1, 1,
                new[] { MarksEntry, PlansEntry }, Capture, OnLoaded) { SimulationRelevant = true, Scope = VersionedSaveScope.SaveGamesAndMaps };
            if (!VersionedSaveData.TryRegister(save, out _, out string reason))
            { initializationFailure = "The save record is unavailable: " + reason; throw new InvalidOperationException(initializationFailure); }
            initialized = true;
            initializationFailure = "";
        }

        private static bool Capture(VersionedSaveWriter writer)
        {
            lock (Gate)
            {
                writer.Write(MarksEntry, ledger.EncodeMarks());
                writer.Write(PlansEntry, ledger.EncodePlans());
            }
            return true;
        }

        private static void OnLoaded(VersionedSaveLoad load)
        {
            if (load.Status != VersionedSaveLoadStatus.Restored)
            { pendingRecord = null; return; }
            load.Entries.TryGetValue(MarksEntry, out byte[] marks);
            load.Entries.TryGetValue(PlansEntry, out byte[] plans);
            pendingSource = load.Source;
            pendingFromMap = load.Source == VersionedSaveLoadSource.MapToPlay;
            if (BuildingVariantLedger.TryDecode(marks, plans, out BuildingVariantLedger.Record record)) pendingRecord = record;
            else
            {
                pendingRecord = null;
                NativeApiLog.Error(Log, "Building variants: the saved record is damaged; its buildings are ordinary ones now.");
            }
        }

        private static void ApplyPendingRecord()
        {
            BuildingVariantLedger.Record record = pendingRecord;
            if (record == null) return;
            pendingRecord = null;
            int dropped;
            bool merged = pendingFromMap;
            lock (Gate)
            {
                dropped = merged ? ledger.Merge(record) : ledger.Restore(record);
                Publish();
            }
            if (record.Marks.Count != 0 || record.Plans.Count != 0)
                NativeApiLog.Info(Log, $"Building variants: {record.Marks.Count - dropped} saved marks restored ({pendingSource}) " +
                    $"({Current.Marks.Count} of installed mods), {dropped} without their building, " +
                    $"{(merged ? 0 : record.Plans.Count)} AI castle plan assignments.");
            NotifyReplaced();
        }

        private static void Reset()
        {
            bool any;
            lock (Gate)
            {
                any = ledger.MarkCount != 0;
                ledger.Clear();
                Publish();
                pendingClicks.Clear();
                Volatile.Write(ref pendingClickCount, 0);
            }
            if (any) Notify(new BuildingVariantChange(BuildingVariantChangeKind.Cleared));
        }

        private static void OnMissionInitialization(MissionLifecycleNotification notification)
        {
            switch (notification.Phase)
            {
                case MissionInitializationPhase.BeforeLoad:
                    pendingRecord = null;
                    CloseTranslation();
                    Reset();
                    break;
                case MissionInitializationPhase.BeforeNativeStart: OpenTranslation(); break;
                case MissionInitializationPhase.AfterNativeStart: FinishTranslation(); break;
                case MissionInitializationPhase.NativeLoaded: ApplyPendingRecord(); break;
            }
        }

        private static void OnMissionStart(MissionLifecycleNotification notification)
        {
            if (!notification.IsReplay) ApplyPendingRecord();
        }

        private static void OnMissionEnd(MissionLifecycleNotification notification)
        {
            pendingRecord = null;
            CloseTranslation();
            Reset();
        }

        // ---- multiplayer repair, under the engine monitor

        private static byte[] CaptureRepair()
        {
            byte[] marks, plans;
            lock (Gate) { marks = ledger.EncodeMarks(); plans = ledger.EncodePlans(); }
            var data = new byte[sizeof(int) + marks.Length + plans.Length];
            BitConverter.GetBytes(marks.Length).CopyTo(data, 0);
            marks.CopyTo(data, sizeof(int));
            plans.CopyTo(data, sizeof(int) + marks.Length);
            return data;
        }

        private static BuildingVariantLedger PrepareRepair(ReadOnlyMemory<byte> data)
        {
            byte[] bytes = data.ToArray();
            int length = bytes.Length < sizeof(int) ? -1 : BitConverter.ToInt32(bytes, 0);
            if (length < 0 || length > bytes.Length - sizeof(int)) throw new System.IO.InvalidDataException("Invalid building variant repair.");
            byte[] marks = new byte[length], plans = new byte[bytes.Length - sizeof(int) - length];
            Array.Copy(bytes, sizeof(int), marks, 0, length);
            Array.Copy(bytes, sizeof(int) + length, plans, 0, plans.Length);
            if (!BuildingVariantLedger.TryDecode(marks, plans, out BuildingVariantLedger.Record record))
                throw new System.IO.InvalidDataException("Invalid building variant repair.");
            BuildingVariantLedger next;
            lock (Gate) next = ledger.CreateSuccessor();
            next.Restore(record);
            next.PreparedView = next.CreateView();
            return next;
        }

        private static void CommitRepair(BuildingVariantLedger next)
        {
            ledger = next;
            Volatile.Write(ref view, next.PreparedView);
            Volatile.Write(ref markCount, next.MarkCount);
            Volatile.Write(ref planSteps, next.PlanStepCount);
            Volatile.Write(ref restoredByRepair, 1);
        }

        private static void NotifyRepaired()
        {
            if (Interlocked.Exchange(ref restoredByRepair, 0) != 0) NotifyReplaced();
        }

        // ================================================================ game access

        private static BepInEx.Logging.ManualLogSource Log => ApiSharedRuntime.ProcessInstance.Logger;

        private static unsafe BuildingVariantLive? ReadLive(int id)
        {
            if (!BuildingAccess.TryGetById(id, out GameBuilding* building, out _) || building->r_GlobalId == 0 ||
                building->r_AliveState != AliveState.IsAlive && building->r_AliveState != AliveState.NeedsInit) return null;
            return new BuildingVariantLive(building->r_GlobalId, (int)building->r_BuildingType, building->r_PlayerIdOwner,
                building->r_TilePositionXBegin, building->r_TilePositionYBegin);
        }

        // One error line per kind and owner.
        internal static void Report(string what, Exception error)
        {
            lock (reported) if (!reported.Add(what)) return;
            NativeApiLog.Error(Log, "Building variants: " + what + (error == null ? "." : ": " + error));
        }
    }
}
