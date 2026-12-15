using System;

namespace APIShared.Economy
{
    /// <summary>Reads how many units of a registered food a player owns in total.</summary>
    /// <remarks>Runs on the simulation thread inside the native tick callback, with the real engine
    /// monitor held, once per tick for each active player 1-8. Must be deterministic and must not
    /// change simulation state. Return false when the stock cannot be read: the food then does not
    /// count in this step, and in multiplayer the fault is reported to
    /// <see cref="Multiplayer.SimulationAgreement"/>. An exception counts as false.
    /// <para>After a load it also runs once at the raw native restore boundary
    /// (<see cref="Savegames.NativeWorldRestoreEvents"/>, order 1000, engine monitor held, before the
    /// first simulation step), so that the loaded stock is edible in that step. An owner with its own
    /// storage answers from the state it prepared for this load, for example in a restore participant
    /// with a lower order; false there only keeps the food out of the first step and is no fault.</para></remarks>
    /// <param name="playerId">One-based player ID, 1-8.</param>
    /// <param name="quantity">Nonnegative stock in whole units.</param>
    /// <returns>True when <paramref name="quantity"/> is valid.</returns>
    public delegate bool FoodStockReader(int playerId, out int quantity);

    /// <summary>Removes eaten units of a registered food from the owner's storage.</summary>
    /// <remarks>Runs on the simulation thread inside the native tick callback (mutation authority of
    /// a native tick, also in multiplayer), in the tick after the units were eaten. Which building
    /// loses the units is the owner's rule; it must be deterministic. Units that cannot be removed
    /// stay owed and are requested again in the next tick. An exception counts as zero.</remarks>
    /// <param name="playerId">One-based player ID, 1-8.</param>
    /// <param name="quantity">Units to remove, at least one.</param>
    /// <returns>Units actually removed, from zero to <paramref name="quantity"/>.</returns>
    public delegate int FoodWithdrawal(int playerId, int quantity);

    /// <summary>Storage access of one registered food. The service never stores food itself.</summary>
    public sealed class FoodRationSource
    {
        /// <summary>Creates a source from the owner's stock reader and withdrawal.</summary>
        public FoodRationSource(FoodStockReader readStock, FoodWithdrawal withdraw)
        {
            ReadStock = readStock;
            Withdraw = withdraw;
        }
        /// <summary>Total stock per player.</summary>
        public FoodStockReader ReadStock { get; }
        /// <summary>Removal of eaten units.</summary>
        public FoodWithdrawal Withdraw { get; }
        // Stock at the raw restore boundary when it differs from ReadStock (prepared NativeStorage state).
        internal delegate bool RestoredStockReader(long missionSession, int playerId, out int stock);
        internal RestoredStockReader ReadRestoredStock { get; set; }
        /// <summary>Optional admission, evaluated once per tick on the simulation thread; null means
        /// always. While it returns false the food is not edible, does not count as a type and nothing
        /// is withdrawn. It must return the same value on every multiplayer peer and should change only
        /// between missions: bind it to the owner's own <see cref="Multiplayer.SimulationAgreement"/>
        /// feature. The service itself only agrees on which foods are registered.</summary>
        public Func<bool> IsEnabled { get; set; }
    }

    /// <summary>Lets registered foods be eaten as rations exactly like bread, cheese, meat and
    /// apples: they count in the player's food total and food types, take their turn in the native
    /// rotation, and each eaten unit is withdrawn from the owner's storage in the next tick.</summary>
    /// <remarks>
    /// <para>APIShared owns the three native ration sites once (see docs/FOOD_RATIONS.md); consumers
    /// register foods and must not patch those sites themselves. The sites are written on the first
    /// registration, so a game without registered foods keeps its original code.</para>
    /// <para>Register on the Unity thread during startup, before the first mission initializes; at
    /// most <see cref="MaximumFoods"/> foods per process. Rotation order is bread, cheese, meat,
    /// apples, then the registered foods ordered ordinally by owner GUID and food ID.</para>
    /// <para>One unit is one native food unit. The ration level changes only how fast food is eaten.
    /// A player whose only food is a registered one is fed.</para>
    /// <para>Food variety: registered foods that are in store when a unit is eaten count as types.
    /// The native variety value stays capped at four; each type beyond four adds one point by default.
    /// Popularity registrations may change the increment or override the total.</para>
    /// <para>State: the service owns the eaten but not yet withdrawn units and the "do not eat"
    /// flag per food and player, the food types at the last eat event and the rotation position per
    /// player. It saves them in one versioned record keyed by owner GUID and food ID, restores them
    /// before the first simulation step of a loaded game, and repairs them from the host together
    /// with a multiplayer resynchronization. A food that is no longer registered loses its saved state.</para>
    /// <para>Multiplayer: every peer must register the same foods; the service enters the exact
    /// catalog in <see cref="Multiplayer.SimulationAgreement"/> as a required feature. A food backed by
    /// <see cref="NativeStorageClient"/> additionally needs that storage's own repair.</para>
    /// <para>Not included: storage, capacity, Granary art, the food report, market trade, AI use,
    /// the owner's admission policy and the transport of the "do not eat" request.</para>
    /// </remarks>
    public static class FoodRations
    {
        /// <summary>Most foods that can be registered in one process.</summary>
        public const int MaximumFoods = FoodRationsNativeAssembly.MaximumFoods;
        /// <summary>Default difference in internal popularity units between four and five or more food types.</summary>
        public const int VarietyBonusAboveFour = 25;
        /// <summary>Order of the service's <see cref="Simulation.SimulationTickEvents"/> callback.
        /// Callbacks that produce food or restore saved state for the same tick use a lower order.</summary>
        public const int TickOrder = 100;
        /// <summary>The player's food total never rises above this value through registered foods.</summary>
        public const int MaximumCountedStock = FoodRationsNativeAssembly.MaximumCountedStock;

        /// <summary>Whether a registration can currently succeed or the sites are already published.</summary>
        public static bool IsAvailable => FoodRationsNativeRuntime.IsAvailable;
        /// <summary>Empty when available; otherwise why registrations are refused.</summary>
        public static string Diagnostic => FoodRationsNativeRuntime.UnavailableReason;

        /// <summary>Registers a food with its own storage access.</summary>
        /// <param name="ownerGuid">The registering plugin's GUID.</param>
        /// <param name="foodId">Owner-local printable-ASCII ID, 1-64 characters, stable across versions.</param>
        /// <param name="source">Stock reader and withdrawal.</param>
        /// <param name="food">Process-lived handle.</param>
        /// <param name="reason">Why the registration was refused.</param>
        /// <returns>False without any change when the request is invalid, the ID is taken, the limit is
        /// reached, the first mission already initialized or the native sites are unavailable.</returns>
        public static bool TryRegister(string ownerGuid, string foodId, FoodRationSource source,
            out RegisteredFood food, out string reason) =>
            FoodRationsRuntime.TryRegister(ownerGuid, foodId, source, out food, out reason);

        /// <summary>Registers a Granary good of <see cref="NativeStorageClient"/> as food. The stock is
        /// the player's balance of that good; eaten units are withdrawn from the player's Granaries,
        /// smallest quantity first, then lowest building ID, through the owner's own sequence stream
        /// (last sequence + 1, read immediately before each exchange).</summary>
        /// <param name="good">A good registered in <see cref="NativeStoragePool.Granary"/>; its owner
        /// GUID and good ID become the food's identity.</param>
        /// <param name="isEnabled">Optional admission, see <see cref="FoodRationSource.IsEnabled"/>.</param>
        /// <param name="food">Process-lived handle.</param>
        /// <param name="reason">Why the registration was refused.</param>
        public static bool TryRegisterStoredGood(NativeStoredGood good, Func<bool> isEnabled,
            out RegisteredFood food, out string reason) =>
            FoodRationsStoredGood.TryRegister(good, isEnabled, out food, out reason);

        /// <summary>Food types in store as last written by the tick callback, registered foods included; 0 when unavailable.</summary>
        public static int GetStoredFoodTypes(int playerId) => FoodRationsRuntime.ReadPlayer(FoodRationsNativeAssembly.StoredTypes, playerId);
        /// <summary>Food types at the player's last eat event, registered foods included (may exceed four); 0 when unavailable.</summary>
        public static int GetVarietyEaten(int playerId) => FoodRationsRuntime.ReadPlayer(FoodRationsNativeAssembly.VarietyEaten, playerId);
        /// <summary>Popularity last added for more than four types, in internal units; 0 when none.</summary>
        public static int GetLastVarietyBonus(int playerId) => GetVarietyEaten(playerId) > FoodRationsLayout.NativeFoods
            ? FoodRationsRuntime.ReadPlayer(FoodRationsNativeAssembly.LastBonus, playerId) : 0;
        /// <summary>Native food units removed by the rotation since the mission started or loaded.</summary>
        public static int GetNativeUnitsEaten(int playerId) => FoodRationsRuntime.ReadPlayer(FoodRationsNativeAssembly.NativeEaten, playerId);

        /// <summary>Whether state from an owner's older save record is accepted right now: only in
        /// the first tick after loading a save game that carries no shared ration record, for callbacks
        /// with an order below <see cref="TickOrder"/>.</summary>
        public static bool IsLegacyImportOpen => FoodRationsRuntime.IsLegacyImportOpen;

        /// <summary>Imports the food types at the last eat event from an owner's older save record,
        /// while <see cref="IsLegacyImportOpen"/>. Applied only while the native variety value still
        /// equals the value capped at four.</summary>
        /// <returns>False when the import is closed, the service is unpublished, the player ID is outside
        /// 1-8, the value is outside 0-12, or the caller is not inside a native tick or an authenticated
        /// Chore with the engine monitor held.</returns>
        public static bool TryImportLegacyVarietyEatenFromSimulation(int playerId, int varietyEaten, out string reason) =>
            FoodRationsRuntime.TryImportLegacyVariety(playerId, varietyEaten, out reason);
    }

    /// <summary>Process-lived handle of one registered food. Reads are single atomic values and may
    /// run on any thread; they return 0 or false for player IDs outside 1-8 and before publication.</summary>
    public sealed class RegisteredFood
    {
        internal readonly FoodRationSource Source;
        internal volatile int Slot;
        internal readonly int[] Forbidden = new int[9];
        internal long WithdrawnTotal, ForgivenTotal;
        internal int FaultLogged;
        internal bool EnabledThisTick;

        internal RegisteredFood(string ownerGuid, string foodId, FoodRationSource source)
        {
            OwnerGuid = ownerGuid;
            FoodId = foodId;
            Source = source;
        }

        /// <summary>Exact registering plugin GUID.</summary>
        public string OwnerGuid { get; }
        /// <summary>Stable owner-local food ID.</summary>
        public string FoodId { get; }
        /// <summary>Position in the rotation after the four native foods, from 0. Final once the first mission initializes.</summary>
        public int RotationIndex => Slot;
        /// <summary>Units the player may still eat in the current step (stock minus debt; 0 while forbidden or disabled).</summary>
        public int GetEdible(int playerId) => FoodRationsRuntime.ReadFood(this, FoodRationsNativeAssembly.Edible, playerId);
        /// <summary>Units eaten but not yet withdrawn.</summary>
        public int GetDebt(int playerId) => FoodRationsRuntime.ReadFood(this, FoodRationsNativeAssembly.Debt, playerId);
        /// <summary>Units eaten since the mission started or loaded.</summary>
        public int GetEaten(int playerId) => FoodRationsRuntime.ReadFood(this, FoodRationsNativeAssembly.Eaten, playerId);
        /// <summary>Whether the player chose not to eat this food.</summary>
        public bool IsForbidden(int playerId) =>
            playerId >= 1 && playerId <= 8 && System.Threading.Volatile.Read(ref Forbidden[playerId]) != 0;
        /// <summary>Units withdrawn from storage since the process started, all players.</summary>
        public long TotalWithdrawn => System.Threading.Interlocked.Read(ref WithdrawnTotal);
        /// <summary>Owed units dropped because the stock fell below the debt (storage destroyed or captured), since the process started.</summary>
        public long TotalForgiven => System.Threading.Interlocked.Read(ref ForgivenTotal);

        /// <summary>Sets the player's "do not eat" flag. Forbidden food is not eaten and counts neither
        /// as a type nor in the food total; storage, production and trade are unaffected.</summary>
        /// <remarks>Accepted only inside a native tick callback or an authenticated Chore with the
        /// engine monitor held, so that every multiplayer peer applies it in the same step; refused
        /// from save, load, UI or other callbacks. Forbidding takes effect at once for the running
        /// step; types and total follow in the next tick, as with the native food switches. The flag
        /// is saved and repaired by the service.</remarks>
        public bool TrySetForbiddenFromSimulation(int playerId, bool forbidden, out string reason) =>
            FoodRationsRuntime.TrySetForbidden(this, playerId, forbidden, out reason);

        /// <summary>Imports debt and the "do not eat" flag from an owner's older save record, while
        /// <see cref="FoodRations.IsLegacyImportOpen"/>. Call once per player from a
        /// <see cref="Simulation.SimulationTickEvents"/> callback with an order below
        /// <see cref="FoodRations.TickOrder"/>, on every peer alike.</summary>
        public bool TryImportLegacyStateFromSimulation(int playerId, int debt, bool forbidden, out string reason) =>
            FoodRationsRuntime.TryImportLegacy(this, playerId, debt, forbidden, out reason);
    }
}
