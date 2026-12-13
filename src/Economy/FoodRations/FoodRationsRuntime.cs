using System;
using System.Threading;
using APIShared.Internal;
using APIShared.Multiplayer;
using APIShared.Simulation;
using BepInEx.Logging;
using R3;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Player;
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
    //      already sees them. Then the Extender's popularity event adds the bonus above four types.
    //   2. The native step runs the three stubs (FoodRationsNativeAssembly): totals, types, eat.
    //      They compute with integers and simulation state only and never call managed code; an eaten
    //      unit becomes debt, which the next tick withdraws under the tick's mutation authority.
    // The data block is cleared under the engine monitor at the first initialization of every
    // session and at its end. The first step after a load runs before any tick callback and
    // therefore sees no registered food.
    internal static unsafe class FoodRationsRuntime
    {
        private static readonly object Gate = new object();
        private static RegisteredFood[] foods = Array.Empty<RegisteredFood>();
        // -1 = none; set by TryRestoreVariety, consumed by the same tick's callback. Simulation thread only.
        private static readonly int[] PendingVariety = { -1, -1, -1, -1, -1, -1, -1, -1, -1 };
        private static ManualLogSource log;
        private static object engine;
        private static bool servicesStarted;
        private static IDisposable popularity, initialization, ended;
        private static long session;
        private static int monitorWarned;

        internal static void Initialize(ManualLogSource logger) => log = logger;

        internal static bool TryRegister(string ownerGuid, string foodId, FoodRationSource source,
            out RegisteredFood food, out string reason)
        {
            food = null;
            if (!UnityMainThreadDispatch.IsMainThread) { reason = "Ration foods must register on the initialized Unity thread."; return false; }
            if (!IsValidOwner(ownerGuid) || !IsValidId(foodId) || source == null || source.ReadStock == null || source.Withdraw == null)
            { reason = "A consumer GUID, a printable-ASCII food ID of 1-64 characters, a stock reader and a withdrawal are required."; return false; }
            lock (Gate)
            {
                // Rotation slots must be final before any step runs, also once the sites are published.
                if (!NativeInlinePatchWindow.IsOpen) { reason = NativeInlinePatchWindow.ClosedReason; return false; }
                foreach (RegisteredFood existing in foods)
                    if (StringComparer.Ordinal.Equals(existing.OwnerGuid, ownerGuid) && StringComparer.Ordinal.Equals(existing.FoodId, foodId))
                    { reason = "This owner already registered that food ID."; return false; }
                if (foods.Length >= A.MaximumFoods) { reason = "At most " + A.MaximumFoods + " ration foods can be registered."; return false; }
                if (!FoodRationsNativeRuntime.TryEnsureInstalled(out reason)) return false;
                if (!TryStartServices(out reason)) return false;

                var candidate = new RegisteredFood(ownerGuid, foodId, source);
                var next = new RegisteredFood[foods.Length + 1];
                Array.Copy(foods, next, foods.Length);
                next[foods.Length] = candidate;
                Array.Sort(next, (x, y) =>
                {
                    int owner = StringComparer.Ordinal.Compare(x.OwnerGuid, y.OwnerGuid);
                    return owner != 0 ? owner : StringComparer.Ordinal.Compare(x.FoodId, y.FoodId);
                });
                for (int slot = 0; slot < next.Length; slot++) next[slot].Slot = slot;
                Volatile.Write(ref foods, next);
                food = candidate;
            }
            NativeApiLog.Info(log, "Ration food registered: owner=" + ownerGuid + ", id=" + foodId + ".");
            reason = string.Empty;
            return true;
        }

        private static bool IsValidOwner(string owner) =>
            !string.IsNullOrWhiteSpace(owner) && owner.Length <= 128 && !StringComparer.Ordinal.Equals(owner, APISharedPlugin.PluginGuid);

        private static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (char c in id) if (c < 0x21 || c > 0x7E) return false;
            return true;
        }

        // Callers hold Gate. Process-lifetime subscriptions; a failure refuses the registration and is retried by the next one.
        private static bool TryStartServices(out string reason)
        {
            if (servicesStarted) { reason = string.Empty; return true; }
            try
            {
                if (initialization == null) initialization = MissionEvents.Initialization.Subscribe(OnInitialization);
                if (ended == null) ended = MissionEvents.Ended.Subscribe(OnEnded);
                if (popularity == null) popularity = PlayerR3EventHooks.OnPlayerCalculatePopularity.Observable.Subscribe(OnPopularity);
            }
            catch (Exception error)
            {
                reason = "Ration foods could not subscribe to mission or popularity events: " + error.Message;
                return false;
            }
            if (!SimulationTickEvents.TryRegister(APISharedPlugin.PluginGuid, "food-rations", OnTick, out reason, FoodRations.TickOrder))
            {
                reason = "Ration foods could not register their simulation tick: " + reason;
                return false;
            }
            servicesStarted = true;
            reason = string.Empty;
            return true;
        }

        // ---------------------------------------------------------------- mission boundaries (publisher thread)

        private static void OnInitialization(MissionLifecycleNotification notification)
        {
            if (notification == null || !notification.IsBeforeInitialization || notification.Context == null) return;
            long id = notification.Context.SessionId;
            if (Interlocked.Exchange(ref session, id) != id) Reset();
        }

        private static void OnEnded(MissionLifecycleNotification notification)
        {
            Interlocked.Exchange(ref session, 0);
            Reset();
        }

        // Under the engine monitor, so that no step (such as the closing step after a load) sees half-cleared values.
        private static void Reset()
        {
            byte* data = FoodRationsNativeRuntime.Data;
            if (data == null) return;
            object gate = EngineGate();
            if (gate != null) Monitor.Enter(gate);
            try
            {
                for (int offset = 0; offset < A.DataSize; offset += 4) *(int*)(data + offset) = 0;
                foreach (RegisteredFood food in Volatile.Read(ref foods))
                    for (int player = 0; player < food.Forbidden.Length; player++) Volatile.Write(ref food.Forbidden[player], 0);
                for (int player = 0; player < PendingVariety.Length; player++) PendingVariety[player] = -1;
            }
            finally { if (gate != null) Monitor.Exit(gate); }
        }

        private static object EngineGate() => engine ?? (engine = EngineMonitor.Current);

        private static bool HoldsEngine()
        {
            object gate = EngineGate();
            return gate != null && Monitor.IsEntered(gate);
        }

        // ---------------------------------------------------------------- simulation tick

        private static void OnTick(int tick)
        {
            byte* data = FoodRationsNativeRuntime.Data;
            RegisteredFood[] current = Volatile.Read(ref foods);
            if (data == null || current.Length == 0) return;
            if (!HoldsEngine())
            {
                if (Interlocked.Exchange(ref monitorWarned, 1) == 0)
                    NativeApiLog.Warning(log, "Ration foods: tick without the engine monitor; registered foods are not eaten (reported once).");
                Report("tick without the engine monitor");
                return;
            }

            bool anyEnabled = false;
            foreach (RegisteredFood food in current)
            {
                bool enabled;
                try { enabled = food.Source.IsEnabled == null || food.Source.IsEnabled(); }
                catch (Exception error) { enabled = false; Fault(food, "admission failed: " + error.Message); }
                food.EnabledThisTick = enabled;
                anyEnabled |= enabled;
            }

            for (int player = 1; player <= 8; player++)
            {
                byte* record = FoodRationsNativeRuntime.PlayerRecord(player);
                bool active = *(int*)(record + D.ActiveA) > 0 && *(int*)(record + D.ActiveB) > 0;
                bool anyEdible = false;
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
                    if (*edible > 0) anyEdible = true;
                }

                int saved = PendingVariety[player];
                PendingVariety[player] = -1;
                if (!active) continue;
                if (saved >= 0)
                {
                    // Variety as saved, as long as no eat event changed it since.
                    int native = *(int*)(record + D.VarietyField);
                    if (native == Math.Min(saved, A.NativeFoods) && (saved <= A.NativeFoods || anyEdible))
                        *(int*)(data + A.VarietyEaten + 4 * player) = saved;
                }
                // Without an enabled food the native value is left to the native code.
                if (!anyEnabled) continue;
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

        // The native calculation pays variety for two, three and four types only. With five or more
        // types eaten, the tier above four is added on top and shown in the rations/variety share.
        private static void OnPopularity(PlayerCalculatePopularityEventArgs e)
        {
            try
            {
                byte* data = FoodRationsNativeRuntime.Data;
                if (data == null || e == null) return;
                int player = e.PlayerId;
                if (player < 1 || player > 8) return;
                byte* record = FoodRationsNativeRuntime.PlayerRecord(player);
                int bonus = *(int*)(data + A.VarietyEaten + 4 * player) > A.NativeFoods &&
                    *(int*)(record + D.VarietyField) == A.NativeFoods ? FoodRations.VarietyBonusAboveFour : 0;
                *(int*)(data + A.LastBonus + 4 * player) = bonus;
                if (bonus == 0) return;
                e.Popularity += bonus;
                *(int*)(record + D.RationsPopularityField) += bonus;
            }
            catch (Exception error) { Report("popularity: " + error.Message); }
        }

        // ---------------------------------------------------------------- owner requests and reads

        internal static bool TrySetForbidden(RegisteredFood food, int player, bool forbidden, out string reason)
        {
            if (!TryEnterRequest(player, out byte* data, out reason)) return false;
            Volatile.Write(ref food.Forbidden[player], forbidden ? 1 : 0);
            if (forbidden) *Field(data, A.Edible, food.Slot, player) = 0;
            return true;
        }

        internal static bool TryRestore(RegisteredFood food, int player, int debt, bool forbidden, out string reason)
        {
            if (!TryEnterRequest(player, out byte* data, out reason)) return false;
            if (debt < 0) { reason = "Saved debt cannot be negative."; return false; }
            int* owed = Field(data, A.Debt, food.Slot, player);
            *owed = (int)Math.Min(int.MaxValue, (long)*owed + debt);
            Volatile.Write(ref food.Forbidden[player], forbidden ? 1 : 0);
            if (forbidden) *Field(data, A.Edible, food.Slot, player) = 0;
            return true;
        }

        internal static bool TryRestoreVariety(int player, int variety, out string reason)
        {
            if (!TryEnterRequest(player, out _, out reason)) return false;
            if (variety < 0 || variety > A.RotationSlots) { reason = "Saved variety must be 0-" + A.RotationSlots + "."; return false; }
            PendingVariety[player] = variety;
            return true;
        }

        private static bool TryEnterRequest(int player, out byte* data, out string reason)
        {
            data = FoodRationsNativeRuntime.Data;
            if (data == null) { reason = "Ration foods are not published."; return false; }
            if (player < 1 || player > 8) { reason = "Player ID must be 1-8."; return false; }
            if (!HoldsEngine()) { reason = "The caller must hold the engine monitor (native tick callback or authenticated Chore)."; return false; }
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
