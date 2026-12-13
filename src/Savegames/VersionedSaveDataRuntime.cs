using BepInEx.Logging;
using R3;
using SHCDESE.API;
using SHCDESE.API.Components.Archive;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.MapLoader;
using SHCDESE.IO;
using System;
using System.Collections.Generic;
using System.IO;

namespace APIShared.Savegames
{
    public static partial class VersionedSaveData
    {
        /// <summary>Registers a versioned record for the process lifetime and registers its Script Extender
        /// ModSaveDataAPI handler under <see cref="VersionedSaveDataRegistration.SaveDataIdentifier"/>.</summary>
        /// <remarks>
        /// <para>Thread and timing: thread-safe; register once during plugin startup (Awake or the
        /// Extender's LibraryLoaded), never from a save or load callback, and before the first load whose
        /// record you need. There is no unregistration, replay of earlier loads, or thread dispatch.</para>
        /// <para>Save: <see cref="VersionedSaveDataRegistration.Capture"/> runs synchronously on the
        /// Extender's save thread for each in-scope save. Records in TooNew, Unrecognized or
        /// MigrationFailed state are written back byte for byte without calling capture. Otherwise the
        /// written known entries plus the kept unknown entries form the record.</para>
        /// <para>Load: <see cref="VersionedSaveDataRegistration.Loaded"/> runs exactly once at the end of
        /// every Extender OnLoadSave or OnLoadMap (in its Post notification, after the native load
        /// returned), on that thread, with the result for this registration, including NoRecord and
        /// OutOfScope. Legacy readers and migration steps run on the same thread just before it. Store
        /// the entries and apply them when your mission state is ready.</para>
        /// <para>Ordering: load callbacks of different registrations run in ordinal owner GUID, then
        /// identifier order. For save loads entered through APIShared's mission lifecycle, the saved mod
        /// settings are applied before the native load and therefore before these callbacks; the mission
        /// start notification follows them. Save capture order across mods is the Extender's handler
        /// order and is unspecified; captures must not depend on each other.</para>
        /// <para>Multiplayer: every peer reads its own save copy. Before a multiplayer save is loaded, the
        /// save readiness agreement compares the stored bytes of records declared
        /// <see cref="VersionedSaveDataRegistration.SimulationRelevant"/> in every peer's copy and blocks
        /// the load on a difference; other records are not compared. Nothing is synchronized.</para>
        /// <para>Failures: every callback exception is isolated, logged and counted in
        /// <see cref="CallbackFailures"/>; nothing is thrown into the game or the Extender. A throwing
        /// load callback for a restored record makes later saves of that mission keep the loaded bytes.</para>
        /// <para>Lifetime: kept and unknown entries belong to one mission; they are dropped at the next
        /// load and at a map unload outside a load.</para>
        /// </remarks>
        /// <param name="registration">Validated and copied; see its members for the record contract.</param>
        /// <param name="handle">Diagnostics of the new registration, or null on failure.</param>
        /// <param name="reason">Empty on success; otherwise the first problem found.</param>
        /// <returns>False for an invalid registration, a duplicate identifier (ordinal, ignoring case, as
        /// the Extender's archive names are), an identifier the Extender rejects, or when the load event
        /// subscriptions could not be created.</returns>
        public static bool TryRegister(VersionedSaveDataRegistration registration,
            out VersionedSaveDataHandle handle, out string reason) =>
            VersionedSaveDataRuntime.TryRegister(registration, out handle, out reason);

        /// <summary>Isolated exceptions from capture, load, legacy reader and migration callbacks.</summary>
        public static long CallbackFailures => VersionedSaveDataRuntime.CallbackFailures;
        /// <summary>Whether the process-owned protected writer and checked atomic transaction are ready.
        /// The normal/editor framework context or the optional Script Extender provider must also be
        /// available; synchronized or Trail support alone does not qualify.
        /// An individual invocation can still fail to supply a context.</summary>
        public static bool IsAtomicWriteAvailable => Economy.WorkerProductionCriticalSaveRuntime.IsAvailable &&
            Economy.WorkerProductionCriticalSaveRuntime.ContextSupport.Supports(VersionedSaveScope.SaveGamesAndMaps);

        /// <summary>Inspects the currently published bindings for a concrete originating save route
        /// without starting a save or querying its active context.</summary>
        /// <remarks>
        /// <para>Thread and timing: callable on any thread, including before native initialization,
        /// when the required bindings are unavailable. It reads existing readiness only; it does not
        /// initialize hooks, call the optional provider, capture records or acquire the engine monitor.</para>
        /// <para><see cref="AtomicSaveRouteBinding.FrameworkBound"/> requires this route's own framework
        /// producer plus the protected writer and archive factory. Another ready route does not qualify.
        /// <see cref="AtomicSaveRouteBinding.OptionalProviderBound"/> reports only that an optional
        /// Script Extender query is bound. Its per-invocation result is unknown, and an active invalid
        /// normal/Trail frame can mask it.</para>
        /// <para>This is a point-in-time diagnostic, not current context, world lifetime, enrollment,
        /// native permission or a save guarantee. A later binding failure or invalid context window
        /// can still refuse the save. The existing writer retains all checks and fails before writing
        /// when required context is missing. This query does not change registration, record scope or
        /// the normal-route-based meaning of <see cref="IsAtomicWriteAvailable"/>.</para>
        /// </remarks>
        /// <param name="route">The intended route. Unknown or unnamed values report unavailable.</param>
        /// <param name="reason">Empty for a bound framework route; otherwise the missing binding or
        /// the optional-provider constraint. Diagnostic text is not a stable identifier.</param>
        /// <returns>The binding information for this route, not permission to invoke it.</returns>
        public static AtomicSaveRouteBinding GetAtomicWriteBinding(PreCaptureSaveRoute route, out string reason)
        {
            // Preserve the legacy availability short circuit: before writer publication, do not
            // read route services whose type initializers can construct optional native backends.
            bool writer = Economy.WorkerProductionCriticalSaveRuntime.IsAvailable;
            PreCaptureSaveSupport support = writer ? Economy.WorkerProductionCriticalSaveRuntime.ContextSupport : default;
            return support.GetBinding(writer, route, out reason);
        }
    }

    // Binds the pure registry to Script Extender 2.14.1: ModSaveDataAPI handlers per identifier
    // (API/ModSaveDataAPI.cs:110-146) and the MapLoader events that bracket every archive load
    // (Detours/BulkMapLoaderDetours.cs:171-193 OnLoadSave, :347-372 OnLoadMap, :206-233 OnUnloadMap).
    // The Extender delivers stored entries only inside those events, so they are the window; the
    // save-settings entries (MissionLifecycleService save/StartSave hooks, SavegameLoadCoordinator)
    // wrap only save loads, from outside the native load, and are used here to identify multiplayer
    // saves. Subscriptions start with the first registration, so an unused service adds nothing.
    internal static class VersionedSaveDataRuntime
    {
        private static readonly object Sync = new object();
        private static ManualLogSource log;
        private static VersionedSaveDataRegistry registry;
        private static List<IDisposable> subscriptions;
        private static object loadAttempt;

        internal static VersionedSaveDataRegistry.AtomicSnapshot BeginAtomicSave(VersionedSaveContext context)
        {
            VersionedSaveDataRegistry current; lock (Sync) current = registry;
            return current?.BeginAtomicSave(context);
        }
        internal static void EndAtomicSave(VersionedSaveDataRegistry.AtomicSnapshot frozen) => frozen?.Owner.EndAtomicSave(frozen);

        internal static long CallbackFailures
        {
            get { lock (Sync) return registry?.CallbackFailures ?? 0; }
        }

        internal static bool TryRegister(VersionedSaveDataRegistration registration,
            out VersionedSaveDataHandle handle, out string reason)
        {
            if (registration != null && registration.RequireAtomicWrite)
            {
                if (!Economy.WorkerProductionCriticalSaveRuntime.IsAvailable)
                {
                    handle = null;
                    reason = "The protected atomic save writer is unavailable; register after native initialization.";
                    return false;
                }
                PreCaptureSaveSupport support = Economy.WorkerProductionCriticalSaveRuntime.ContextSupport;
                if (!support.Supports(registration.Scope))
                {
                    handle = null;
                    reason = $"No atomic save route is available for {registration.Scope}: {support.MissingRoutes()}.";
                    return false;
                }
            }
            VersionedSaveDataRegistry current;
            lock (Sync)
            {
                if (registry == null)
                {
                    log = Logger.CreateLogSource("APIShared VersionedSaveData");
                    registry = new VersionedSaveDataRegistry(RegisterWithExtender,
                        message => NativeApiLog.Warning(log, message), message => NativeApiLog.Error(log, message));
                }
                if (subscriptions == null && !TrySubscribe(out reason))
                {
                    handle = null;
                    return false;
                }
                current = registry;
            }
            return current.TryRegister(registration, out handle, out reason);
        }

        // Metadata-only startup tracking. It neither creates another registry nor
        // enrolls a native writer; owner-bound enrollment is a separate operation.
        internal static bool TryTrackPreparedSource(string owner, VersionedSaveDataHandle handle,
            out VersionedSavePreparedSource source, out string reason)
        {
            VersionedSaveDataRegistry current;
            lock (Sync) current = registry;
            if (current == null)
            { source = null; reason = "Register the exact versioned source first."; return false; }
            return current.TryTrackPreparedSource(owner, handle, out source, out reason);
        }

        internal static bool HasCriticalWriterDemand => System.Threading.Volatile.Read(ref registry)?.HasCriticalWriterDemand == true;
        internal static VersionedSaveDataRegistry CurrentRegistry => System.Threading.Volatile.Read(ref registry);

        internal static bool TryObserveGeneration(Action<long> observer, out string reason)
        {
            var current = CurrentRegistry;
            if (current == null) { reason = "Register the exact storage source first."; return false; }
            return current.TryObserveGeneration(observer, out reason);
        }

        internal static CriticalSavePreparation BeginParticipantPreparation(VersionedSaveContext context) =>
            CurrentRegistry?.BeginParticipantPreparation(context);

        internal static bool TryJoinCriticalWriterCohort(VersionedSavePreparedSource source, string reservedEntry,
            int minimumReader, out string reason)
        {
            var current = System.Threading.Volatile.Read(ref registry);
            if (current == null) { reason = "Register the source first."; return false; }
            return current.TryEnrollCriticalSource(source, reservedEntry, minimumReader, out var enrollment, out reason) &&
                current.TryJoinNativeStorageCriticalSource(enrollment, out reason);
        }

        internal static bool TryAuthorizeCriticalCreatedWorld(VersionedSavePreparedSource source, object world, long sessionId, out string reason)
        {
            var current = System.Threading.Volatile.Read(ref registry);
            if (current == null) { reason = "The critical registry is unavailable."; return false; }
            return current.TryAuthorizeCriticalCreatedWorld(source, world, sessionId, out reason);
        }

        internal static bool TryValidateCriticalWorld(VersionedSavePreparedSource source, object world, long sessionId, out string reason)
        {
            var current = System.Threading.Volatile.Read(ref registry);
            if (current == null) { reason = "The critical registry is unavailable."; return false; }
            return current.TryValidateCriticalWorld(source, world, sessionId, out reason);
        }

        internal static void RequireCriticalWriterReady()
        {
            var current = System.Threading.Volatile.Read(ref registry);
            if (current == null) throw new InvalidOperationException("The critical registry is unavailable.");
            current.RequireCriticalWriterReady();
        }

        internal static VersionedSaveFactoryFrame BeginCriticalWriterFrame(VersionedSaveContext context)
        {
            var current = System.Threading.Volatile.Read(ref registry);
            if (current == null) throw new InvalidOperationException("The critical registry is unavailable.");
            return current.BeginCriticalWriterFrame(context);
        }

        // Digests of the declared simulation-relevant records as stored in one save file, for the save
        // readiness agreement. Reads the file's appended archive once, like SavegameModSettings.ReadRecord;
        // with no declared record nothing is read. Entry names follow ModSaveDataAPI.cs:67, :272-275.
        // A save without an archive has every record absent; a damaged archive makes every record
        // unreadable. The lobby distinguishes advisory digests from its explicit host-record policy.
        internal static IReadOnlyList<SavegameRecordDigest> CaptureSimulationDigests(string savePath)
        {
            VersionedSaveDataRegistry current;
            lock (Sync) current = registry;
            List<KeyValuePair<string, string>> declared = current?.SimulationRecords;
            return CaptureDigests(savePath, declared);
        }
        internal static IReadOnlyList<SavegameRecordDigest> CaptureMapSimulationDigests(string mapPath)
        {
            VersionedSaveDataRegistry current;
            lock (Sync) current = registry;
            return CaptureDigests(mapPath, current?.MapSimulationRecords);
        }
        private static IReadOnlyList<SavegameRecordDigest> CaptureDigests(string savePath, List<KeyValuePair<string, string>> declared)
        {
            if (declared == null || declared.Count == 0) return Array.Empty<SavegameRecordDigest>();
            if (!MapArchive.TryLoad(savePath, out MapArchive archive))
            {
                bool noArchive = ZipUtil.FindEocdHeaderIndex(savePath) < 0 && ZipUtil.FindFirstZipHeaderIndex(savePath) < 0;
                return SavegameRecordDigest.Capture(declared,
                    _ => noArchive ? (byte[])null : throw new InvalidDataException("The save's mod data archive is damaged."), ComparableRecord);
            }
            using (archive)
                return SavegameRecordDigest.Capture(declared,
                    id => id == SavegameLoadCoordinator.AiHostRecordIdentifier
                        ? ReadBoundedArchiveRecord(archive, id, VersionedSaveRecordCodec.MaximumRecordBytes)
                        : id == SavegameLoadCoordinator.AutoTradeHostRecordIdentifier
                        ? ReadBoundedArchiveRecord(archive, id, SavegameLoadCoordinator.MaximumAutoTradeHostBytes)
                        : archive.TryReadBinaryFile("_SE_ModData_" + id + ".msgpack", true), ComparableRecord);
        }

        private static byte[] ComparableRecord(KeyValuePair<string, string> record, byte[] stored)
        {
            if (record.Key != APISharedPlugin.PluginGuid) return null;
            if (record.Value == Units.AiMilitary.AiMilitarySaveComparison.RecordId)
                return Units.AiMilitary.AiMilitarySaveComparison.GetComparableBytes(stored);
            if (record.Value != Economy.WorkerProductionStateRuntime.RecordIdentifier) return null;
            if (stored == null) return Array.Empty<byte>();
            var decoded = VersionedSaveRecordCodec.Decode(stored, Economy.WorkerProductionStateRuntime.WireSchema);
            return decoded.Status == VersionedSaveRecordCodec.DecodeStatus.Valid &&
                !decoded.Entries.TryGet(Economy.WorkerProductionStateRuntime.EntryName, out _) ? Array.Empty<byte>() : null;
        }

        private const string ModArchivePrefix = "_SE_ModData_", ModArchiveSuffix = ".msgpack";

        internal static byte[] ReadHostSaveRecord(string path, string identifier, int maximumBytes)
        {
            if (!MapArchive.TryLoad(path, out MapArchive archive)) return null;
            using (archive) return ReadBoundedArchiveRecord(archive, identifier, maximumBytes);
        }

        private static byte[] ReadBoundedArchiveRecord(MapArchive archive, string identifier, int maximumBytes)
        {
            string name = ModArchivePrefix + identifier + ModArchiveSuffix;
            int index = archive.Archive.FindEntry(name, true);
            if (index < 0) return null;
            var entry = archive.Archive[index];
            if (!entry.IsFile || entry.Size <= 0 || entry.Size > maximumBytes)
                throw new InvalidDataException("The stored record exceeds its archive bounds for " + identifier + ".");
            using (var stream = archive.Archive.GetInputStream(entry))
            {
                var result = new byte[(int)entry.Size];
                int offset = 0;
                while (offset < result.Length)
                {
                    int count = stream.Read(result, offset, result.Length - offset);
                    if (count == 0) throw new InvalidDataException("The stored record ended early for " + identifier + ".");
                    offset += count;
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("The stored record exceeded its size for " + identifier + ".");
                return result;
            }
        }

        internal static void ValidateAiHostSaveRecord(byte[] bytes) => Units.AiMilitary.AiMilitaryService.ValidateHostArchive(bytes);
        internal static bool DecodeAutoTradeHostSaveRecord(byte[] bytes) => Economy.AutoTradeArchive.DecodeHostRecord(bytes);

        internal static IReadOnlyList<string> FindUnknownSaveRecords(string path)
        {
            var unknown = new List<string>();
            if (!MapArchive.TryLoad(path, out MapArchive archive)) return unknown;
            VersionedSaveDataRegistry current;
            lock (Sync) current = registry;
            var registered = current?.RegisteredRecordIdentifiers() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            registered.Add("APIShared-SavegameModSettings");
            registered.Add(Health.HealthRuntime.ArchiveId);
            registered.Add(SavegameLoadCoordinator.AutoTradeHostRecordIdentifier);
            registered.Add("APIShared.MarketPriceModifiers.v1");
            using (archive)
            {
                foreach (ICSharpCode.SharpZipLib.Zip.ZipEntry entry in archive.Archive)
                {
                    if (!entry.IsFile || !entry.Name.StartsWith(ModArchivePrefix, StringComparison.OrdinalIgnoreCase) ||
                        !entry.Name.EndsWith(ModArchiveSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    int length = entry.Name.Length - ModArchivePrefix.Length - ModArchiveSuffix.Length;
                    if (length <= 0 || length > SavegameRecordComparison.MaximumIdentifierLength) continue;
                    var identifier = entry.Name.Substring(ModArchivePrefix.Length, length);
                    if (!registered.Add(identifier)) continue;
                    var safe = identifier.ToCharArray();
                    for (int i = 0; i < safe.Length; i++) if (char.IsControl(safe[i])) safe[i] = '?';
                    unknown.Add(new string(safe));
                    if (unknown.Count == SavegameRecordComparison.MaximumRecords) break;
                }
            }
            return unknown;
        }

        private static bool RegisterWithExtender(string identifier, Func<VersionedSaveContext, byte[]> save, Action<byte[]> load) =>
            ModSaveDataAPI.Instance.RegisterModDataHandler(identifier,
                context => context == null ? null :
                    save(new VersionedSaveContext(context.IsSaveFile, context.IsMapEditorSave, context.FilePath)),
                (data, context) => load(data));

        private static bool TrySubscribe(out string reason)
        {
            var created = new List<IDisposable>();
            try
            {
                created.Add(MapLoaderR3EventHooks.OnLoadSave.Observable.Subscribe(OnLoadSave));
                created.Add(MapLoaderR3EventHooks.OnLoadMap.Observable.Subscribe(OnLoadMap));
                created.Add(MapLoaderR3EventHooks.OnUnloadMap.Observable.Subscribe(OnUnloadMap));
                subscriptions = created;
                reason = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                foreach (IDisposable subscription in created) { try { subscription.Dispose(); } catch { } }
                reason = "Could not observe Script Extender load events: " + ex.Message;
                NativeApiLog.Error(log, reason);
                return false;
            }
        }

        // These handlers must never throw: the Extender's load detours catch an exception and call
        // the native loader a second time (BulkMapLoaderDetours.cs:188-192, :367-371).
        internal static void OnLoadSave(LoadSaveGameEventArgs args)
        {
            try
            {
                if (args == null) return;
                if (args.Phase == EventHookPhase.Pre)
                    BeginArchive(args);
                else if (args.Phase == EventHookPhase.Post) { registry?.EndLoad(); loadAttempt = null; }
            }
            catch (Exception ex) { Report(ex); }
        }

        // Multiplayer saves load through OnLoadMap, whose LoadContext the Extender marks as a map
        // (SavegameModSettings.BeginLoad). The confirmed multiplayer save entry owned by
        // SavegameLoadCoordinator identifies them; the native flag is a second source.
        internal static void OnLoadMap(MapLoadEventArgs args)
        {
            try
            {
                if (args == null) return;
                if (args.Phase == EventHookPhase.Pre)
                    BeginArchive(args);
                else if (args.Phase == EventHookPhase.Post) { registry?.EndLoad(); loadAttempt = null; }
            }
            catch (Exception ex) { Report(ex); }
        }

        internal static void OnUnloadMap(MapUnloadEventArgs args)
        {
            try { registry?.Unload(); }
            catch (Exception ex) { Report(ex); }
        }

        // The corrected SE archive handler invokes these around its own Pre-phase LoadMapArchive.
        // The ordinary R3 Pre may run before or after that handler: the same EventArgs is the token,
        // so it never erases data that was already delivered/prepared for that exact invocation.
        internal static void BeginArchive(LoadSaveGameEventArgs args)
        {
            try
            {
                if (args == null || args.Phase != EventHookPhase.Pre || ReferenceEquals(loadAttempt, args)) return;
                long missionSessionId = MissionLifecycleService.ExecutingSessionId;
                loadAttempt = args;
                registry?.BeginLoad(args.LoadingEditorMap ? VersionedSaveLoadSource.EditorMap : VersionedSaveLoadSource.SaveGame, args.FileName, missionSessionId);
            }
            catch (Exception ex) { Report(ex); }
        }
        internal static void BeginArchive(MapLoadEventArgs args)
        {
            try
            {
                if (args == null || args.Phase != EventHookPhase.Pre || ReferenceEquals(loadAttempt, args)) return;
                long missionSessionId = MissionLifecycleService.ExecutingSessionId;
                loadAttempt = args;
                registry?.BeginLoad(args.bMultiplayerSave != 0 || SavegameLoadCoordinator.IsLoadingMultiplayerSave
                    ? VersionedSaveLoadSource.MultiplayerSave : VersionedSaveLoadSource.MapToPlay, args.FileName, missionSessionId);
            }
            catch (Exception ex) { Report(ex); }
        }
        internal static void CompleteArchive(LoadSaveGameEventArgs args)
        {
            try { if (args?.Phase == EventHookPhase.Pre && ReferenceEquals(loadAttempt, args)) registry?.PrepareLoad(); }
            catch (Exception ex) { Report(ex); }
        }
        internal static void CompleteArchive(MapLoadEventArgs args)
        {
            try
            {
                if (args?.Phase != EventHookPhase.Pre || !ReferenceEquals(loadAttempt, args)) return;
                var overlay = SavegameLoadCoordinator.GetAiHostRecordForLoad(args.FileName);
                long missionSessionId = MissionLifecycleService.ExecutingSessionId;
                if (overlay != null)
                    registry.SetMultiplayerSaveOverlay(APISharedPlugin.PluginGuid, SavegameLoadCoordinator.AiHostRecordIdentifier,
                        overlay, missionSessionId);
                registry?.PrepareLoad();
                SavegameLoadCoordinator.BindAutoTradeHostRecordToArchive(args.FileName, missionSessionId);
                if (overlay != null && registry.IsMultiplayerSaveOverlayPrepared(APISharedPlugin.PluginGuid,
                        SavegameLoadCoordinator.AiHostRecordIdentifier, missionSessionId))
                    SavegameLoadCoordinator.MarkAiHostRecordPrepared();
            }
            catch (Exception ex) { Report(ex); }
        }

        private static void Report(Exception error)
        {
            try { NativeApiLog.Error(log, "Versioned save data load event failed: " + error); } catch { }
        }
    }
}
