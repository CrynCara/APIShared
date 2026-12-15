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
  types were counted at the last eat event, the existing APIShared popularity calculation
  and reports add one point per type beyond four to the effective four-type value.
  The three-argument overloads of `PopularityOverrideRegistration.SetContributions`
  and `SetModifiers` set separate human and AI increments from 0 to 6 in tenths of a point.
  A null role inherits the next matching registration or the one-point default.
  With three points at four types and an increment of 0.5, five types give 3.5
  shown points, six give 4, and twelve give 7. The total increment rounds once to
  the nearest native unit, rounding half units up. An explicit fixed
  `PopularitySource.FoodVarietyPopModifierFiveOrMoreTypes` still takes precedence.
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

### State, saves and loads

The service owns four pieces of simulation state: the units eaten but not yet withdrawn
and the "do not eat" flag per food and player, and the food types at the last eat event
and the rotation position per player. Owners keep their stock, their admission policy
and the transport of the "do not eat" request.

- **Save.** One [versioned record](SAVE_DATA.md) `APIShared_FoodRations` (version 1,
  simulation-relevant, gameplay saves only), registered with the first food. Every entry
  is keyed by owner GUID and food ID, and the rotation position names a food, never a
  slot. Adding a food therefore does not change the meaning of an existing save. State of
  a food that is no longer registered is dropped at load and reported in the log.
- **Load.** The record is decoded when the archive has been read
  (`VersionedSaveData.Prepared`) and applied at the raw native restore boundary
  ([NativeWorldRestoreEvents](../src/Savegames/NativeWorldRestoreEvents.cs), order 1000),
  before the first simulation step. There the service also reads each stock once and
  publishes `edible = stock - debt`, so the first step already sees the registered foods
  and keeps the variety of a player who owns registered foods only.
  `TryRegisterStoredGood` reads the prepared NativeStorage state for this. An owner with
  its own storage must answer `FoodStockReader` from the state it prepared for the load,
  for example in a restore participant with a lower order; returning false there only
  keeps the food out of the first step.
- **Older owner records.** A mod that saved this state itself before the service did
  can hand it over once: while `FoodRations.IsLegacyImportOpen` (the first tick after
  loading a save game without the shared record), call
  `RegisteredFood.TryImportLegacyStateFromSimulation` and
  `FoodRations.TryImportLegacyVarietyEatenFromSimulation` from a
  [tick callback](THIRD_PARTY_GUIDE.md#native-simulation-ticks) with an order below
  `FoodRations.TickOrder`. That import runs after the first step, so the variety of a
  player with registered foods only returns with the next eat event.
- **Mission boundaries.** Without a load the state starts empty; it is cleared at the
  end of every mission session.

### Multiplayer

The stubs compute with integers and simulation state only. Withdrawals run in the native
tick callback, which carries mutation authority on every peer.

- **Catalog.** With the first food the service enters a required feature in the
  [simulation agreement](API_CATALOG.md#multiplayer-simulation-agreement) whose key ends
  in a digest of all registered owner GUIDs and food IDs. Peers that registered different
  foods report different keys, and the lobby does not start.
- **Admission.** Whether a registered food is eaten in a session stays with its owner:
  bind `FoodRationSource.IsEnabled` to the owner's own required agreement feature.
- **Repair.** One bounded [multiplayer repair record](../src/Multiplayer/MultiplayerResyncData.cs)
  carries the same encoding as the save. The host's debt, flags, variety and positions are
  validated against the agreed catalog and published on every peer at the completion
  gate. Once all records are committed, the service rebuilds edible amounts from the
  repaired backing stock without withdrawing units. A different catalog fails the repair.
- **Storage.** The repair record covers the service's state, not the food itself. A food
  stored through NativeStorage uses its repair of ordinary registered Granary goods.
  The storage owner's documented multiplayer restrictions still apply.
- **Requests.** `TrySetForbiddenFromSimulation` and the legacy import are accepted only
  inside a native tick callback or an authenticated Chore with the engine monitor held.
  A stock read or withdrawal that fails is reported through `SimulationAgreement.ReportFault`.

A food registration is refused when the save record, the restore boundary, the repair
record or the agreement cannot be prepared; the native sites are published only after
all of them are.

Multiplayer has not been tested in a real session. The repair is covered by unit tests
of the record and its application, not by an executed two-peer repair.

## Public limits

- At most `FoodRations.MaximumFoods` (8) foods per process. Registration is refused once
  the first mission initialized, because rotation positions must be final before any
  simulation step runs.
- One unit is one native food unit. There is no per-food ration size and no option to
  eat a food without counting it as a type.
- The service does not store food, limit capacity, draw Granary art, extend the food
  report or the market, or teach the AI to buy or sell the food.
- It does not transport the "do not eat" request between peers and adds no UI.
- A food whose stock cannot be read at the restore boundary is not eaten in the first
  simulation step after a load; from the first tick on it is.
- If a food disappears in the middle of a step (its storage is destroyed or captured),
  a unit already counted can be eaten without being withdrawn. The remaining debt lapses
  and is counted in `RegisteredFood.TotalForgiven`.
- The native rotation cursor keeps its original range 0-3. While the last unit came
  from a registered food it holds 3 (apples) and the service's own position names the
  food, so a save loaded without the service continues at bread.

## Internal implementation

Sources: [contracts](../src/Economy/FoodRations/FoodRationsContracts.cs),
[native definition](../src/Economy/FoodRations/FoodRationsNativeDefinition.cs),
[stubs](../src/Economy/FoodRations/FoodRationsNativeAssembly.cs),
[installation](../src/Economy/FoodRations/FoodRationsNativeRuntime.cs),
[state, record encoding and catalog](../src/Economy/FoodRations/FoodRationsState.cs),
[tick, popularity, save, restore and repair](../src/Economy/FoodRations/FoodRationsRuntime.cs),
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
same step already sees them. The existing managed popularity edit substitutes the
extended variety value at the four-type read. The native step runs the three stubs.

Without an enabled food the tick callback leaves the native "types in store" value
alone, and the stubs pick the same foods as the original code.

### Tests

`tests/FoodRations.NativeTests` executes the real stubs against a rebuilt player state:
types, totals with cap and overflow guard, rotation with one and several registered
foods, exhausted slots, an invalid cursor or position, the cursor range 0-3, preserved
registers, stack alignment and the register the totals stub hands to the following call. With the audited `CrusaderDE.dll`
as argument it also checks the six pinned span hashes and the shape of the totals site. It runs in the full
local build.

`tests/Core.Tests/FoodRationsStateTests.cs` covers the record: round trip and bound,
damaged records, a save of a player with registered foods only (debt, flag, variety and
position), a catalog that gained or lost a food, a repair between two states that differ
in debt and flags, a repair against another catalog, and a first registration whose
preparation or publication fails.

Gameplay acceptance is recorded in the pull request that added the service.
