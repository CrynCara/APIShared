# Registered ration foods

`APIShared.Economy.FoodRations` lets a mod register a food that the population eats
exactly like bread, cheese, meat and apples. It is for mod authors whose good should
be a real food: counted in the food total, counted as a food type, eaten in the native
rotation and removed from the owner's storage.

The service exists because the native ration code can be replaced only once. Two mods
that each patch the "food types in store" function or the eat block cannot both work.
APIShared owns those sites and every mod registers its food with it.

Requires an APIShared build that contains this service; it is audited for the native
image `FBCB9319…2831E2` only.

## Usage

Register on the Unity thread during startup, before the first mission initializes.

A Granary good of [NativeStorage](NATIVE_STORAGE.md):

```csharp
if (!api.NativeStorage.TryRegisterGood("honey", NativeStoragePool.Granary, out NativeStoredGood honey, out string reason))
    return;
if (!FoodRations.TryRegisterStoredGood(honey, () => MyFeature.IsAdmitted, out RegisteredFood food, out reason))
    Logger.LogWarning("Honey stays a stored good only: " + reason);
```

A food with its own storage:

```csharp
var source = new FoodRationSource(
    (int playerId, out int quantity) => { quantity = MyLedger.Total(playerId); return true; },
    (playerId, quantity) => MyLedger.Remove(playerId, quantity))   // returns the units actually removed
{ IsEnabled = () => MyFeature.IsAdmitted };
FoodRations.TryRegister(MyPlugin.Guid, "fish", source, out RegisteredFood food, out string reason);
```

After that the service needs nothing else from the owner. The owner keeps producing
and storing the food as before.

### What a registered food gets

- **Food total.** Edible units are added to the player's food total, which the AI, the
  months-of-food estimate and the HUD read. Registered foods never raise the total above
  `FoodRations.MaximumCountedStock`.
- **Food types.** A food with at least one edible unit counts as a type. A player whose
  only food is a registered one is fed and gets the popularity of the ration level.
- **Rotation.** One eat event removes one unit of the next food in store: bread, cheese,
  meat, apples, then the registered foods ordered ordinally by owner GUID and food ID.
  With bread and one registered food in store, every second unit is the registered food.
  The ration level changes only how often an eat event happens.
- **Variety.** The native variety value stays capped at four, because the native
  popularity calculation pays for two, three and four types only. While five or more
  types were eaten, the service adds `FoodRations.VarietyBonusAboveFour` (25 internal
  units, one displayed point) once. Six types pay the same as five.
- **Withdrawal.** An eaten unit becomes debt. The service's tick callback asks the owner
  to remove the debt in the next simulation tick. `TryRegisterStoredGood` removes it from
  the player's Granaries, smallest quantity first, then lowest building ID.
- **"Do not eat".** `RegisteredFood.TrySetForbiddenFromSimulation` sets a per-player flag.
  Forbidden food is not eaten and counts neither as a type nor in the total; storage,
  production and trade are unaffected.

### Reads

`RegisteredFood.GetEdible`, `GetDebt`, `GetEaten`, `IsForbidden`, `TotalWithdrawn` and
`TotalForgiven`, and `FoodRations.GetStoredFoodTypes`, `GetVarietyEaten`,
`GetLastVarietyBonus` and `GetNativeUnitsEaten` are single atomic reads on any thread.
They are meant for the owner's UI, logs and tests.

### Saves

The service stores nothing. Debt and the "do not eat" flag are cleared at the first
initialization of every mission session and at its end. An owner that wants them to
survive a save writes them into its own [versioned record](SAVE_DATA.md) and, in the
first tick of the loaded session, calls `RegisteredFood.TryRestoreFromSimulation` and
`FoodRations.TryRestoreVarietyEatenFromSimulation` from a
[tick callback](THIRD_PARTY_GUIDE.md#native-simulation-ticks) with an order below
`FoodRations.TickOrder`. Debt is small (units eaten since the previous tick), so an
owner without a record loses at most those units of withdrawal per load.

### Multiplayer

The stubs compute with integers and simulation state only. Withdrawals run in the native
tick callback, which carries mutation authority on every peer. The service adds no
agreement of its own: bind `FoodRationSource.IsEnabled` to the owner's own required
[simulation agreement](API_CATALOG.md#multiplayer-simulation-agreement), so that a
session in which one peer lacks the mod or the food does not eat it anywhere. A stock
read or withdrawal that fails is reported through `SimulationAgreement.ReportFault`.
Set the "do not eat" flag only from an authenticated Chore or a tick callback.

Multiplayer has not been tested in a real session.

## Public limits

- At most `FoodRations.MaximumFoods` (8) foods per process. Registration is refused once
  the first mission initialized, because rotation positions must be final before any
  simulation step runs.
- One unit is one native food unit. There is no per-food ration size and no option to
  eat a food without counting it as a type.
- The service does not store food, limit capacity, draw Granary art, extend the food
  report or the market, or teach the AI to buy or sell the food.
- It does not transport the "do not eat" request between peers and adds no UI.
- The first simulation step after a load runs before any tick callback; registered
  foods are not eaten in that one step.
- If a food disappears in the middle of a step (its storage is destroyed or captured),
  a unit already counted can be eaten without being withdrawn. The remaining debt lapses
  and is counted in `RegisteredFood.TotalForgiven`.
- The rotation cursor is the native per-player field and is saved by the game with
  values up to 11. The service treats any value outside its range as "restart at bread".

## Internal implementation

Sources: [contracts](../src/Economy/FoodRations/FoodRationsContracts.cs),
[native definition](../src/Economy/FoodRations/FoodRationsNativeDefinition.cs),
[stubs](../src/Economy/FoodRations/FoodRationsNativeAssembly.cs),
[installation](../src/Economy/FoodRations/FoodRationsNativeRuntime.cs),
[tick, popularity and mission boundaries](../src/Economy/FoodRations/FoodRationsRuntime.cs),
[NativeStorage adapter](../src/Economy/FoodRations/FoodRationsStoredGood.cs).
The native contract is in [UpdateToNewDLL](../UpdateToNewDLL.md#registered-ration-foods).

Site group `Economy.FoodRations`, all or nothing:

| Site | Mode | Replacement |
|---|---|---|
| `0xCE1AD`/19, call into the building loop `0xC60F0` and the next `LEA` | Exclusive | Calls the loop, adds edible registered units to each active player's total, loads the next manager and returns to the unchanged call at `0xCE1C0` |
| `0xCB9D0`/763, "food types in store" | Exclusive | Native stocks above zero plus registered foods with edible units. The hook displaces the first 16 bytes; the stub never returns into the rest |
| `0xCEE38`/148, eat block inside `0xCEBF0` | Exclusive | Variety, rotation over twelve slots, native removal through `0xB7D80` or debt for a registered food. The hook displaces the first 18 bytes; the stub continues at `0xCEECC` |
| `0xCE1C0`/5, `0xCEE32`/6, `0xCEECC`/22 | Observe | Call after the totals span, guard before and continuation after the eat block |
| `0xC60F0`, `0xB7D80` | CallOnly | Called through their live entry; an Extender detour stays effective |

LibraryLoaded only compares the six hashed spans with the load snapshot. The first
registration compares them with the live image, claims the group and publishes three
inline stubs in one transaction inside the native inline patch window; without a
registration the game keeps its original code. The stubs embed absolute addresses only
and share one data block of Int32 fields per food slot and player. They never call
managed code.

Per simulation step: the tick callback (order `FoodRations.TickOrder`, after
NativeStorage's reconcile) withdraws debt, reads each stock, publishes
`edible = stock - debt` and rewrites the "types in store" value from the previous step's
native stocks plus the edible registered foods, so that the popularity calculation of the
same step already sees them. The Extender's popularity event then adds the tier above
four types. The native step runs the three stubs.

Without an enabled food the tick callback leaves the native "types in store" value
alone, and the stubs pick the same foods as the original code.

### Tests

`tests/FoodRations.NativeTests` executes the real stubs against a rebuilt player state:
types, totals with cap and overflow guard, rotation with one and several registered
foods, exhausted slots, an invalid cursor, preserved registers, stack alignment and the
register the totals stub hands to the following call. With the audited `CrusaderDE.dll`
as argument it also checks the six pinned span hashes and the shape of the totals site. It runs in the full
local build.

Gameplay acceptance is recorded in the pull request that added the service.
