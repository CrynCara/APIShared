using System;
using System.Text;
using System.Threading;
using APIShared.Internal;
using APIShared.Multiplayer;
using APIShared.Savegames;
using APIShared.Simulation;
using BepInEx.Logging;
using R3;
using A = APIShared.Economy.FoodRationsNativeAssembly;
using D = APIShared.Economy.FoodRationsNativeDefinition;

namespace APIShared.Economy
{
    // Managed half of the ration service.
    //
    // Per simulation step (0xCDE60):
    //   1. The Extender's time callback publishes SimulationTickEvents. This service's callback
    //      (order FoodRations.TickOrder, after NativeStorage's reconcile at -1000) withdraws each
    //      food's debt through its owner, reads the stock, sets Edible = stock - debt (0 while
    //      forbidden, disabled or for an inactive player) and rewrites 0x20A0 from the previous
    //      step's native stocks plus the edible registered foods, so that this step's popularity
    //      already sees them. The shared popularity edit resolves the extended variety contribution in the Extender.
    //   2. The native step runs the three stubs (FoodRationsNativeAssembly): totals, types, eat.
    //      They compute with integers and simulation state only and never call managed code; an eaten
    //      unit becomes debt, which the next tick withdraws under the tick's mutation authority.
    //
    // State the service owns (FoodRationsState): debt and "do not eat" per food identity and player,
    // the food types at the last eat event and the rotation position per player.
    //   Save:   one versioned record (SaveIdentifier). Prepared decodes it; the raw native restore
    //           boundary applies it and fills Edible from the restored stock, before the first step.
    //   Repair: one MultiplayerResyncData record with the same encoding; the host's state is
    //           published on every peer at the completion gate.
    //   Catalog: a required SimulationAgreement feature whose key carries the catalog digest, so
    //           that peers with different registered foods do not start a shared world.
    // The block is cleared under the engine monitor at the restore boundary, at the first
    // initialization of a session that was not restored, and at the end of every session.
    internal static unsafe class FoodRationsRuntime
    {
        internal const string SaveIdentifier = "APIShared_FoodRations";
        private const string SaveEntry = "state";
        private const string RegistrationId = "food-rations";
        private const string AgreementPrefix = "food-rations-v1.";
        // After consumer participants (default order 0) that prepare the stock this service reads.
        internal const int RestoreOrder = 1000;

        private static readonly object Gate = new object();
        private static readonly FoodRationsCatalog<RegisteredFood> Catalog =
            new FoodRationsCatalog<RegisteredFood>(food => new FoodRationIdentity(food.OwnerGuid, food.FoodId));
        // Slot-ordered views of the catalog, replaced together with it. Repair commit reads them without allocating.
        private static FoodRationIdentity[] identities = Array.Empty<FoodRationIdentity>();
        private static int[][] forbidden = Array.Empty<int[]>();
        private static ManualLogSource log;
        private static object engine;
        private static IDisposable initialization, ended;
        private static bool tickRegistered, saveRegistered, restoreRegistered, repairRegistered, repairCompletionRegistered;
        private static long session;
        private static int monitorWarned, legacyImportOpen;
        // Written by Prepared on the archive caller, read at the restore boundary of the same load.
        private sealed class PreparedLoad
        {
            internal PreparedLoad(long session, FoodRationsState state, bool legacy)
            { Session = session; State = state; Legacy = legacy; }
            internal readonly long Session;
            internal readonly FoodRationsState State;
            internal readonly bool Legacy;
        }
        private static PreparedLoad prepared;

        internal static void Initialize(ManualLogSource logger) => log = logger;

        internal static bool IsLegacyImportOpen => Volatile.Read(ref legacyImportOpen) != 0;

        internal static bool TryRegister(string ownerGuid, string foodId, FoodRationSource source,
            out RegisteredFood food, out string reason)
        {
            food = null;
            if (!UnityMainThreadDispatch.IsMainThread) { reason = "Ration foods must register on the initialized Unity thread."; return false; }
            if (source == null || source.ReadStock == null || source.Withdraw == null)
            { reason = "A stock reader and a withdrawal are required."; return false; }
            var candidate = new RegisteredFood(ownerGuid, foodId, source);
            lock (Gate)
            {
                // Rotation slots must be final before any step runs, also once the sites are published.
                if (!NativeInlinePatchWindow.IsOpen) { reason = NativeInlinePatchWindow.ClosedReason; return false; }
                if (!Catalog.TryAdd(candidate, APISharedPlugin.PluginGuid, Prepare, Publish, Rollback, out reason)) return false;
                RegisteredFood[] foods = Catalog.Foods;
                var tables = new int[foods.Length][];
                for (int slot = 0; slot < foods.Length; slot++) { foods[slot].Slot = slot; tables[slot] = foods[slot].Forbidden; }
                Volatile.Write(ref forbidden, tables);
                Volatile.Write(ref identities, FoodRationsCatalog<RegisteredFood>.Identities(foods, Identity));
                food = candidate;
            }
            NativeApiLog.Info(log, "Ration food registered: owner=" + ownerGuid + ", id=" + foodId + ".");
            reason = string.Empty;
            return true;
        }

        private static FoodRationIdentity Identity(RegisteredFood food) => new FoodRationIdentity(food.OwnerGuid, food.FoodId);

        // Everything that can fail without touching the game runs before the native sites are published:
        // a refused registration never leaves the exclusive sites claimed without a working service.
        private static string Prepare(RegisteredFood[] next)
        {
            if (!FoodRationsNativeRuntime.IsAvailable) return FoodRationsNativeRuntime.UnavailableReason;
            if (!FearPopularityRuntime.TargetedAvailable)
                return "The shared player-aware popularity edit is unavailable.";
            string failure = SetAgreedCatalog(next);
            if (failure != null) return failure;
            if (TryStartServices(out failure)) return null;
            SetAgreedCatalog(Catalog.Foods);
            return failure;
        }

        private static string Publish() => FoodRationsNativeRuntime.TryEnsureInstalled(out string reason) ? null : reason;

        private static void Rollback(RegisteredFood[] previous) => SetAgreedCatalog(previous);

        // The agreement key names the exact catalog; a required feature with different keys refuses the lobby.
        private static string SetAgreedCatalog(RegisteredFood[] foods)
        {
            try
            {
                SimulationAgreement.RegisterCatalog(APISharedPlugin.PluginGuid, AgreementPrefix,
                    foods.Length == 0 ? null : CatalogDigest(FoodRationsCatalog<RegisteredFood>.Identities(foods, Identity)),
                    () => FoodRationsNativeRuntime.IsPublished);
                return null;
            }
            catch (Exception error) { return "Ration foods could not enter the simulation agreement: " + error.Message; }
        }

        internal static string CatalogDigest(FoodRationIdentity[] foods)
        {
            var text = new StringBuilder("food-rations/1\n");
            foreach (FoodRationIdentity food in foods) text.Append(food.Owner).Append('\n').Append(food.Id).Append('\n');
            return Sha256Hex.Of(Encoding.ASCII.GetBytes(text.ToString())).Substring(0, 32);
        }

        // Callers hold Gate. Process-lifetime registrations; a failure refuses the registration, and
        // the next one continues with the steps that are still missing.
        private static bool TryStartServices(out string reason)
        {
            try
            {
                if (initialization == null) initialization = MissionEvents.Initialization.Subscribe(OnInitialization);
                if (ended == null) ended = MissionEvents.Ended.Subscribe(OnEnded);
            }
            catch (Exception error)
            {
                reason = "Ration foods could not subscribe to mission events: " + error.Message;
                return false;
            }
            if (!tickRegistered)
            {
                if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, RegistrationId, OnTick, out reason, FoodRations.TickOrder))
                { reason = "Ration foods could not register their simulation tick: " + reason; return false; }
                tickRegistered = true;
            }
            if (!saveRegistered)
            {
                var record = new VersionedSaveDataRegistration(APISharedPlugin.PluginGuid, SaveIdentifier, 1, 1,
                    new[] { SaveEntry }, CaptureSave, _ => { })
                { SimulationRelevant = true, Prepared = OnPrepared };
                if (!VersionedSaveData.TryRegister(record, out _, out reason))
                { reason = "Ration foods could not register their save record: " + reason; return false; }
                saveRegistered = true;
            }
            if (!restoreRegistered)
            {
                if (!NativeWorldRestoreEvents.TryRegister(APISharedPlugin.PluginGuid, RegistrationId, OnRestore, out reason, RestoreOrder))
                { reason = "Ration foods could not join the native restore boundary: " + reason; return false; }
                restoreRegistered = true;
            }
            if (!repairCompletionRegistered)
            {
                if (!MultiplayerResyncEvents.TryRegister(APISharedPlugin.PluginGuid, RegistrationId,
                    () => { }, RebuildAfterRepair, out reason))
                { reason = "Ration foods could not join the multiplayer repair completion: " + reason; return false; }
                repairCompletionRegistered = true;
            }
            if (!repairRegistered)
            {
                if (!MultiplayerResyncData.TryRegister<FoodRationsState>(APISharedPlugin.PluginGuid, RegistrationId, 1,
                    FoodRationsState.MaximumBytes, CaptureRepair, PrepareRepair, CommitRepair, out reason))
                { reason = "Ration foods could not register their multiplayer repair record: " + reason; return false; }
                repairRegistered = true;
            }
            reason = string.Empty;
            return true;
        }

        // ---------------------------------------------------------------- mission boundaries (publisher thread)

        private static void OnInitialization(MissionLifecycleNotification notification)
        {
            if (notification == null || !notification.IsBeforeInitialization || notification.Context == null) return;
            long id = notification.Context.SessionId;
            if (Interlocked.Exchange(ref session, id) == id) return;
            Reset();
        }

        private static void OnEnded(MissionLifecycleNotification notification)
        {
            if (notification?.Context == null) return;
            long endedSession = notification.Context.SessionId;
            PreparedLoad pending = Volatile.Read(ref prepared);
            if (pending?.Session == endedSession) Interlocked.CompareExchange(ref prepared, null, pending);
            if (Interlocked.CompareExchange(ref session, 0, endedSession) == endedSession) Reset();
        }

        // Under the engine monitor, so that no step (such as the closing step after a load) sees half-cleared values.
        private static void Reset()
        {
            object gate = EngineGate();
            if (gate != null) Monitor.Enter(gate);
            try { Clear(); }
            finally { if (gate != null) Monitor.Exit(gate); }
        }

        // Caller holds the engine monitor.
        private static void Clear()
        {
            byte* data = FoodRationsNativeRuntime.Data;
            if (data == null) return;
            for (int offset = 0; offset < A.DataSize; offset += 4) *(int*)(data + offset) = 0;
            foreach (int[] table in Volatile.Read(ref forbidden))
                for (int player = 0; player < table.Length; player++) Volatile.Write(ref table[player], 0);
            Volatile.Write(ref legacyImportOpen, 0);
        }

        private static object EngineGate() => engine ?? (engine = EngineMonitor.Current);

        private static bool HoldsEngine()
        {
            object gate = EngineGate();
            return gate != null && Monitor.IsEntered(gate);
        }

        private static Span<int> Block(byte* data) => new Span<int>(data, A.DataSize / 4);

        // ---------------------------------------------------------------- save record

        // Extender save thread. The monitor makes debt and position belong to one completed step.
        private static bool CaptureSave(VersionedSaveWriter writer)
        {
            object gate = EngineGate();
            byte[] bytes;
            if (gate != null) Monitor.Enter(gate);
            try
            {
                byte* data = FoodRationsNativeRuntime.Data;
                if (data == null) return false;
                bytes = FoodRationsState.Capture(Block(data), Volatile.Read(ref identities), Volatile.Read(ref forbidden)).Encode();
            }
            finally { if (gate != null) Monitor.Exit(gate); }
            writer.Write(SaveEntry, bytes);
            return true;
        }

        // Archive caller, before native world initialization: decode only, no native state.
        private static void OnPrepared(VersionedSaveLoad load)
        {
            FoodRationsState candidate = null;
            bool legacy = false;
            if (load.Status == VersionedSaveLoadStatus.Restored)
            {
                try
                {
                    if (load.Entries.TryGetValue(SaveEntry, out byte[] bytes)) candidate = FoodRationsState.Decode(bytes);
                }
                catch (Exception error)
                {
                    NativeApiLog.Warning(log, "Ration foods: the saved state is damaged and starts empty: " + error.Message);
                }
            }
            else if (load.Status == VersionedSaveLoadStatus.NoRecord)
                legacy = load.Source == VersionedSaveLoadSource.SaveGame || load.Source == VersionedSaveLoadSource.MultiplayerSave;
            else if (load.Status != VersionedSaveLoadStatus.OutOfScope)
                NativeApiLog.Warning(log, "Ration foods: the saved state cannot be read (" + load.Status + ") and starts empty.");
            if (load.MissionSessionId <= 0 ||
                load.MissionSessionId != MissionLifecycleService.ExecutingSessionId) return;
            Volatile.Write(ref prepared, new PreparedLoad(load.MissionSessionId, candidate, legacy));
        }

        // Raw native restore boundary: native caller, engine monitor held, after the raw sections and
        // before the first simulation fold. Applies the prepared state and makes the restored stock
        // edible, so that the first step already sees the registered foods (0xCEBF0 would otherwise
        // find no food type and clear the variety of a player who owns registered foods only).
        private static bool OnRestore(NativeWorldRestoreContext context)
        {
            try
            {
                byte* data = FoodRationsNativeRuntime.Data;
                if (data == null) return true;
                long mission = MissionLifecycleService.ExecutingSessionId;
                PreparedLoad pending = Volatile.Read(ref prepared);
                if (mission <= 0 || pending?.Session != mission ||
                    (context.Mission != null && context.Mission.SessionId != mission) ||
                    Interlocked.CompareExchange(ref prepared, null, pending) != pending) return true;

                Clear();
                Interlocked.Exchange(ref session, mission);
                FoodRationsState state = pending.State;
                if (state != null)
                {
                    state.Apply(Block(data), Volatile.Read(ref identities), Volatile.Read(ref forbidden), out int dropped);
                    if (dropped != 0)
                        NativeApiLog.Warning(log, "Ration foods: saved state of " + dropped + " unregistered food(s) was dropped.");
                }
                Volatile.Write(ref legacyImportOpen, pending.Legacy ? 1 : 0);
                int edibleEntries = RebuildEdible(data, mission);
                NativeApiLog.Info(log, "Ration foods restored before the first step: record=" + (state != null ? "applied" : "none") +
                    ", legacy import " + (IsLegacyImportOpen ? "open" : "closed") + ", edible food/player entries=" + edibleEntries + ".");
            }
            catch (Exception error)
            {
                NativeApiLog.Warning(log, "Ration foods: restoring the saved state failed; registered foods start empty: " + error.Message);
            }
            return true;
        }

        // A restore reads the exact prepared archive; repair reads the newly committed backing store.
        // Neither path withdraws debt. The next ordinary simulation tick owns that mutation.
        private static int RebuildEdible(byte* data, long restoreSession)
        {
            int entries = 0;
            RegisteredFood[] foods = Catalog.Foods;
            for (int player = 1; player <= FoodRationsLayout.Players; player++)
            {
                byte* record = FoodRationsNativeRuntime.PlayerRecord(player);
                bool active = *(int*)(record + D.ActiveA) > 0 && *(int*)(record + D.ActiveB) > 0;
                foreach (RegisteredFood food in foods)
                {
                    int edible = 0;
                    if (active && Volatile.Read(ref food.Forbidden[player]) == 0 && IsEnabled(food))
                    {
                        bool read = restoreSession != 0 && food.Source.ReadRestoredStock != null
                            ? food.Source.ReadRestoredStock(restoreSession, player, out int stock)
                            : restoreSession != 0
                                ? TryReadDuringRestore(food, player, out stock)
                                : TryReadStock(food, player, out stock);
                        if (read) edible = Math.Max(0, stock - *Field(data, A.Debt, food.Slot, player));
                    }
                    *Field(data, A.Edible, food.Slot, player) = edible;
                    if (edible > 0) entries++;
                }
            }
            return entries;
        }

        private static bool TryReadDuringRestore(RegisteredFood food, int player, out int stock)
        {
            try { return food.Source.ReadStock(player, out stock) && stock >= 0; }
            catch { stock = 0; return false; }
        }

        private static void RebuildAfterRepair()
        {
            byte* data = FoodRationsNativeRuntime.Data;
            if (data == null || !SimulationAgreement.IsResyncCohortAdmitted) return;
            if (!HoldsEngine()) throw new InvalidOperationException("Ration repair requires the engine monitor.");
            RebuildEdible(data, 0);
        }

        // ---------------------------------------------------------------- multiplayer repair

        // Native caller, engine monitor held.
        private static byte[] CaptureRepair()
        {
            byte* data = FoodRationsNativeRuntime.Data;
            if (data == null) return Array.Empty<byte>();
            return FoodRationsState.Capture(Block(data), Volatile.Read(ref identities), Volatile.Read(ref forbidden)).Encode();
        }

        // Validates the host's bytes; the catalog was agreed before the world started, so a different
        // set of identities is a fault and fails the repair instead of being mapped.
        private static FoodRationsState PrepareRepair(ReadOnlyMemory<byte> bytes) =>
            FoodRationsState.DecodeForRepair(bytes.Span, Volatile.Read(ref identities), FoodRationsNativeRuntime.Data != null);

        // Completion gate: publishes the prepared host state. No allocation, no exception.
        private static void CommitRepair(FoodRationsState state)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            if (state == null || data == null) return;
            state.Apply(Block(data), Volatile.Read(ref identities), Volatile.Read(ref forbidden), out _);
            Volatile.Write(ref legacyImportOpen, 0);
        }

        // ---------------------------------------------------------------- simulation tick

        private static bool IsEnabled(RegisteredFood food)
        {
            try { return food.Source.IsEnabled == null || food.Source.IsEnabled(); }
            catch (Exception error) { Fault(food, "admission failed: " + error.Message); return false; }
        }

        private static void OnTick(int tick)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            RegisteredFood[] current = Catalog.Foods;
            if (data == null || current.Length == 0) return;
            if (!HoldsEngine())
            {
                if (Interlocked.Exchange(ref monitorWarned, 1) == 0)
                    NativeApiLog.Warning(log, "Ration foods: tick without the engine monitor; registered foods are not eaten (reported once).");
                Report("tick without the engine monitor");
                return;
            }
            // Owners import legacy state from callbacks with a lower order in the first tick after a load.
            Volatile.Write(ref legacyImportOpen, 0);

            bool anyEnabled = false;
            foreach (RegisteredFood food in current)
            {
                bool enabled = IsEnabled(food);
                food.EnabledThisTick = enabled;
                anyEnabled |= enabled;
            }

            for (int player = 1; player <= 8; player++)
            {
                byte* record = FoodRationsNativeRuntime.PlayerRecord(player);
                bool active = *(int*)(record + D.ActiveA) > 0 && *(int*)(record + D.ActiveB) > 0;
                foreach (RegisteredFood food in current)
                {
                    int* edible = Field(data, A.Edible, food.Slot, player);
                    // Inactive players and disabled foods eat nothing; debt waits for the next enabled tick.
                    if (!active || !food.EnabledThisTick) { *edible = 0; continue; }
                    int* debt = Field(data, A.Debt, food.Slot, player);
                    if (*debt > 0) *debt -= Withdraw(food, player, *debt);
                    if (!TryReadStock(food, player, out int stock)) { *edible = 0; continue; }
                    if (*debt > stock)
                    {
                        // The food vanished with its storage (destroyed or captured): the rest of the debt lapses.
                        Interlocked.Add(ref food.ForgivenTotal, *debt - stock);
                        *debt = stock;
                    }
                    *edible = Volatile.Read(ref food.Forbidden[player]) != 0 ? 0 : stock - *debt;
                }

                // Without an enabled food the native value is left to the native code.
                if (!active || !anyEnabled) continue;
                int types = 0;
                for (int i = 0; i < A.NativeFoods; i++) if (*(int*)(record + D.StockBread + 4 * i) > 0) types++;
                foreach (RegisteredFood food in current) if (*Field(data, A.Edible, food.Slot, player) > 0) types++;
                *(int*)(record + D.TypesField) = types;
                *(int*)(data + A.StoredTypes + 4 * player) = types;
            }
        }

        private static int* Field(byte* data, int table, int slot, int player) =>
            (int*)(data + table + slot * A.FoodStride + 4 * player);

        private static int Withdraw(RegisteredFood food, int player, int amount)
        {
            int removed;
            try { removed = food.Source.Withdraw(player, amount); }
            catch (Exception error) { Fault(food, "withdrawal failed: " + error.Message); return 0; }
            if (removed < 0 || removed > amount)
            {
                Fault(food, "withdrawal returned " + removed + " for " + amount + " requested");
                removed = Math.Max(0, Math.Min(amount, removed));
            }
            if (removed > 0) Interlocked.Add(ref food.WithdrawnTotal, removed);
            return removed;
        }

        private static bool TryReadStock(RegisteredFood food, int player, out int stock)
        {
            stock = 0;
            try
            {
                if (food.Source.ReadStock(player, out stock) && stock >= 0) return true;
                Fault(food, "stock of player " + player + " is unavailable");
            }
            catch (Exception error) { Fault(food, "stock read failed: " + error.Message); }
            stock = 0;
            return false;
        }

        // A read or withdrawal fault can separate multiplayer peers: stop the shared world there.
        // In single player the report has no effect and one log line per food remains.
        private static void Fault(RegisteredFood food, string text)
        {
            string message = "Ration food " + food.OwnerGuid + "/" + food.FoodId + ": " + text;
            Report(message);
            if (Interlocked.Exchange(ref food.FaultLogged, 1) == 0)
                NativeApiLog.Warning(log, message + " (reported once per food).");
        }

        private static void Report(string text)
        {
            try { SimulationAgreement.ReportFault("APIShared ration foods: " + text); } catch { }
        }

        // ---------------------------------------------------------------- popularity (simulation, every peer)

        // Called from the existing managed popularity edit at the Extender's four-type read.
        internal static int ResolveVariety(int original, PopularitySelection selection, int player)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            int types = data != null && player >= 1 && player <= FoodRationsLayout.Players
                ? *(int*)(data + A.VarietyEaten + 4 * player) : A.NativeFoods;
            int value = PopularitySelection.ResolveFoodVariety(original, selection, types);
            if (types > A.NativeFoods)
            {
                long difference = (long)value - PopularitySelection.ResolveFoodVariety(original, selection, A.NativeFoods);
                *(int*)(data + A.LastBonus + 4 * player) = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, difference));
            }
            return value;
        }

        // ---------------------------------------------------------------- owner requests and reads

        internal static bool TrySetForbidden(RegisteredFood food, int player, bool forbid, out string reason)
        {
            if (!TryEnterRequest(player, out byte* data, out reason)) return false;
            Volatile.Write(ref food.Forbidden[player], forbid ? 1 : 0);
            if (forbid) *Field(data, A.Edible, food.Slot, player) = 0;
            return true;
        }

        internal static bool TryImportLegacy(RegisteredFood food, int player, int debt, bool forbid, out string reason)
        {
            if (!TryEnterRequest(player, out byte* data, out reason)) return false;
            if (!IsLegacyImportOpen) { reason = LegacyClosed; return false; }
            if (debt < 0) { reason = "Saved debt cannot be negative."; return false; }
            int* owed = Field(data, A.Debt, food.Slot, player);
            *owed = (int)Math.Min(int.MaxValue, (long)*owed + debt);
            Volatile.Write(ref food.Forbidden[player], forbid ? 1 : 0);
            if (forbid) *Field(data, A.Edible, food.Slot, player) = 0;
            return true;
        }

        internal static bool TryImportLegacyVariety(int player, int variety, out string reason)
        {
            if (!TryEnterRequest(player, out byte* data, out reason)) return false;
            if (!IsLegacyImportOpen) { reason = LegacyClosed; return false; }
            if (variety < 0 || variety > A.RotationSlots) { reason = "Saved variety must be 0-" + A.RotationSlots + "."; return false; }
            // Only while no eat event changed the native value since the save.
            if (*(int*)(FoodRationsNativeRuntime.PlayerRecord(player) + D.VarietyField) == Math.Min(variety, A.NativeFoods))
                *(int*)(data + A.VarietyEaten + 4 * player) = variety;
            return true;
        }

        private const string LegacyClosed =
            "Legacy ration state is accepted only in the first tick after loading a save without the shared ration record.";

        private static bool TryEnterRequest(int player, out byte* data, out string reason)
        {
            data = FoodRationsNativeRuntime.Data;
            if (data == null) { reason = "Ration foods are not published."; return false; }
            if (player < 1 || player > 8) { reason = "Player ID must be 1-8."; return false; }
            if (!HoldsEngine()) { reason = "The caller must hold the engine monitor."; return false; }
            if (!SimulationMutationScope.IsTickActive && !SimulationMutationScope.IsAuthenticatedChore)
            { reason = "Ration state requires a native simulation tick or an authenticated Chore."; return false; }
            reason = string.Empty;
            return true;
        }

        internal static int ReadPlayer(int table, int player)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            return data == null || player < 1 || player > 8 ? 0 : Volatile.Read(ref *(int*)(data + table + 4 * player));
        }

        internal static int ReadFood(RegisteredFood food, int table, int player)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            return data == null || player < 1 || player > 8 ? 0 : Volatile.Read(ref *Field(data, table, food.Slot, player));
        }
    }
}
