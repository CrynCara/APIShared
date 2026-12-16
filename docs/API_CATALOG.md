# API catalog

`APIShared.SystemMemory.TryGetAvailableBytes` samples system-wide available RAM on
Windows and Linux, plus remaining commit when the OS exposes an applicable limit.
See [memory headroom](THIRD_PARTY_GUIDE.md#system-memory-headroom).

`UnitRelocationService` (0.79.0+) coordinates one native relocation owner, exact-lifetime simulation-tick requests and ordered type-filtered veto policies. Consumers retain game rules and network authority; availability is based on sticky live integrity, not diagnostic counts. See [shared unit relocation](UNIT_RELOCATION.md).

`UnitMoveEvents`, `WorldMutationEvents` and the bootstrap early-plugin activation contracts below require APIShared **0.78.0** or newer. Earlier private observer builds are not the public0.77 API.

`APIShared.DependencyBootstrap.EarlyPluginActivation` (bootstrap companion assembly) observes the actual selected plugin immediately before construction/Awake. Preloader registration or deferred assembly declarations, identity, deadline and failure contracts: [early activation](DEPENDENCY_BOOTSTRAP.md#early-plugin-activation-observers).

## Player unit orders

`APIShared.Units.UnitOrders` gives a player's units click orders (move, place ladders on an enemy wall,
attack a wall, unit or building) in single player and local skirmish through the shared command publishers,
under the engine monitor. See [group, lock and result contracts](UNIT_ORDERS.md).

## Group command scopes

`APIShared.Units.NativePlayerCommands` exposes the shared entries for staged
movement, synchronized movement, target chores and waypoint writes.
`APIShared.Pathfinding.NativeRouteBuilds` provides the common route-builder
and reconstruction entries and checked unit-route output. See
[Native commands and route output](PATHFINDING_RULES.md#native-commands-and-route-output).

`APIShared.Units.TribeCommandEvents` coordinates group-move and targeted-order
publisher lifetimes, with a final target preparation point after Extender Pre
callbacks. See [group command scopes](THIRD_PARTY_GUIDE.md#group-command-scopes).

## Shared obstacle and rally-point mechanics

APIShared 0.90.0 exposes one native owner for stock ladder placement and climb
ticks, gate search transitions, portal refreshes and the rally placement
reachability exception. It also supplies reusable ladder and drawbridge
topology helpers. See [mechanics and lifetime contracts](PATHFINDING_RULES.md#shared-obstacle-and-rally-point-mechanics).

## Effective native unit moves

`APIShared.Units.UnitMoveEvents` supplies final effective move arguments, private
native-result receipts and guarded single-wrapper calls, preserving independent
nested orders. See [unit-move ownership, origin, lifetime and result contracts](UNIT_MOVES.md).

## Effective world mutations

`APIShared.WorldMutations.WorldMutationEvents` shares effective native construction,
editor terrain, moat work and demolition observations, consumer-private invocation
receipts, outer batches and world generations. See [source, thread, lifetime and
caller-boundary contracts](WORLD_MUTATIONS.md).
For terminal building and opt-in unit removal, the completion can carry the
exact cleared actor's copied identity. [Removal receipt contract](WORLD_MUTATIONS.md#invocation-and-outer-batch)
`TerrainCellEditBroker` reports each cell the native tile-type and clear brushes actually
wrote, with ordered before-write and after-observed-write observers. [Terrain cell edits](WORLD_MUTATIONS.md#observing-terrain-cell-edits)

## Native pooled storage

`ModApiClient.NativeStorage` registers owner-qualified virtual goods in native
Armory/Granary pools, with exact building identity, coordinated capacity, atomic
gold/stock exchanges and joint ledger/allocation persistence. No native goods ID,
recipe, art or hauling policy is invented. See [contracts and limits](NATIVE_STORAGE.md)
and the [compiled example](../examples/ThirdPartyMod/NativeStorageExample.cs).

Ordinary NativeStorage retains its physical-stock/save behavior, including real
multiplayer. Explicit `client.CriticalSaves` enrollment can request the shared
SP/editor-only protected writer and container version 3/minimum reader 3.
Consumer migration remains separate. See
[save-policy compatibility](NATIVE_STORAGE.md#material-save-policy-compatibility-change).

`NativeStoredGood.TryGetQuantity` reads one registered good in an exact observed
store under the existing [protected read contract](NATIVE_STORAGE.md#read-one-good-in-one-store).

`NativeStorageClient.TryRegisterRetirement` declares one owner's saved good at
startup without an active-good registration or capacity installation. Its handle
prepares and commits an immutable per-building drain in a matching SP/editor load;
private-ledger and joint-save acceptance remain the consumer's responsibility.
See [saved-good retirement](NATIVE_STORAGE.md#retire-one-saved-good) and
[protected private restore](NATIVE_STORAGE.md#restore-private-ownership-from-a-retired-checkpoint).

The elected owner of a retired Armory good can coordinate private rack stock and
framework capacity through [private Armory world tokens](NATIVE_STORAGE.md#share-capacity-for-private-armory-stock).
Enrollment is process-lived and needs the exact protected participant before
the first world. An exact loaded-map token can use `TryBindAndPublishLoadedMap`
at managed readiness, after imports finish and before the first storage read.
`TryObserveLoadedMapImportCompletion` can reserve admission for matching foreign
imports and queue their completion for that exact token.

`NativeStorageClient.TryPrepareImport` and `TryCommitImport` support bounded typed
cold migration of an enrolled owner's physical allocations and final cargo. A
successful prepared plan keeps shared publication passive until every matching
owner commits. See [legacy-ledger import](NATIVE_STORAGE.md#importing-an-existing-owner-ledger)
for exact provenance, generation, capacity, retry and consumer-cutover requirements.

`NativeStorageClient.TryExchangeBatch` atomically exchanges up to 64 physical
rows and one player's gold, with bounded replay and joint pooled-capacity checks.
See [atomic multi-store exchanges](NATIVE_STORAGE.md#atomic-multi-store-exchanges).

`NativeStorageClient.TryRegisterStockpileGood` and `TryObserveStockpileSector`
store custom goods in whole goods-yard sectors (`NativeStockpileGood`), sharing
the ledger, owner sequences and save record (single player and editor only). See
[stockpile sectors](NATIVE_STORAGE.md#stockpile-sectors).

## External production cargo

`NativeStorageClient.TryCreateCargo`, `TryGetCargo`, `TryDepositCargo` and
`TryDiscardCargo` keep framework-owned undelivered lots beside the existing
physical storage state. Creation keys have a separate bounded replay stream;
delivery atomically decreases a cargo checkpoint and adds physical stock.
SP/editor only, caller-held engine monitor, verified external production/custody/
arrival and a qualified critical save owner are required. See
[contracts, retries and save compatibility](NATIVE_STORAGE.md#external-production-cargo), including the
material passive-record save-policy change, and the
[compiled example](../examples/ThirdPartyMod/ExternalCargoExample.cs).

## Registered ration foods

`APIShared.Economy.FoodRations.TryRegister(ownerGuid, foodId, source, out food, out reason)`
registers a food that is eaten like the four native foods: it counts in the food total and
the food types, takes its turn in the native rotation and is withdrawn from the owner's
storage in the next simulation tick. `TryRegisterStoredGood` binds a NativeStorage Granary
good. APIShared owns the three native ration sites once and writes them on the first
registration; up to eight foods share them. The service saves, restores before the first
simulation step and repairs in multiplayer what it owns: pending withdrawals, "do not eat"
flags, eaten variety and the rotation position, keyed by food identity. Storage, art, UI,
trade and admission stay with the owner. See [usage, limits and implementation](FOOD_RATIONS.md).

## Custom goods inventory

`APIShared.Goods.CustomGoodsInventory` in the game-independent Content assembly
provides owner-qualified virtual goods, bounded player stock/capacities, atomic
multi-good changes, sequenced retry protection and one-shot reservations.
Caller-owned mission state has canonical snapshots for existing versioned saves.
Native goods slots, wallets, physical storage and multiplayer transport require
separate adapters. See [usage, persistence and limits](CUSTOM_GOODS.md) and the
[compiled example](../examples/ThirdPartyMod/CustomGoodsExample.cs).

## AI military admission

`ModApiClient.TryGetAiMilitary` exposes semantic military roles, invocation-scoped
spawn capture, safe native admission, regular/additional recruitment accounting
and persisted editor declarations. Local mutation is restricted to offline play;
authored maps use confirmed deterministic load data. See the
[roles, order, ownership and persistence contracts](AI_MILITARY.md).

`AiStrategicOrderEvents` and `AiGlobalTaskEvents` share process-owned native
observations with diagnostic consumers without competing hooks. `MeleeAttackPointEvents`
observes the native melee approach result of executed group building orders.
See [AI military observations](AI_MILITARY.md#observing-melee-building-orders).
`AiRaidAdmission` lets several mods enable the same audited additional raid
classification through one native resolver. See [raid type registration](AI_MILITARY.md#raid-type-registration).

## Staged values and maximum health

APIShared 0.28.0 adds `APIShared.Modifiers.ValueModifierStage` and the exact,
overflow-safe [numeric composition contract](VALUE_MODIFIERS.md). Normal factors
precede the winning fixed value; opt-in `AfterFixedValue` factors also multiply it.
HP, market base prices, popularity, fear popularity and AI sale policies expose
these stages while retaining their own safety and legacy contracts.

`APIShared.Health.HealthModifiers` coordinates initialization-only unit/building
HP, process-rooted policy handles, saved original bases and linked siege towers.
From 0.69.0, `TryEnableMultiplayerResync` opts the shared HP ledger into repair.
See [health lifetime, migration and safety](HEALTH.md).
`APIShared.Economy.MarketPriceModifiers` composes native per-lot base prices,
including Human/AI contextual policies. Use its typed query factory with
`APIShared.Modifiers.ValueModifiers.TryGetStatus` to read immutable contribution
provenance, the resolved value, applied bounds and a separate observation.
See [market composition and read-only status](MARKET_PRICE_MODIFIERS.md#read-only-composition-status).

Local mapper-selection camera policies are available through
`APIShared.Presentation.MapperSelectionCameraEvents`: ordered owner-bound Pre/Post
callbacks can suppress only the automatic family-building camera call while the
original mapper selection still runs once. See the
[mapper camera contract](THIRD_PARTY_GUIDE.md#mapper-selection-camera). `MapperStartEvents` shares that hook with
ordered lifecycle observers of every mapper start ([order](THIRD_PARTY_GUIDE.md#mapper-start-lifecycle)).

## Native simulation ticks

Requires APIShared 0.22.0 or later (`SimulationClock`: 0.23.0 or later).

`APIShared.Simulation.SimulationTickEvents.TryRegister(ownerGuid, registrationId, callback,
out reason, order)` publishes the native, save-preserved Int32 map tick in the existing
simulation callback. `TryGetCurrentTick(out mapTick)` reads the same source during a
ready mission, including the editor. Registration is process-lived, ordered and
exception-isolated, with no replay or catch-up. The audited Extender `OnTick` argument
counts local engine runs and is unsuitable for scheduling multiplayer mutations.
This API does not alter Extender events, R3 frame counts or timestamps. See the
[source, lifetime and multiplayer contract](THIRD_PARTY_GUIDE.md#native-simulation-ticks).

`APIShared.Simulation.SimulationClock.TryGetCurrentTick(expectedMission, out mapTick)`
also supports the existing `NativeLoaded` initialization phase. Reads reject stale
missions, unfinished/repeated loads and unavailable sources.
`TryGetElapsedTicks(earlierTick, currentTick, out elapsedTicks)` handles signed wrap
within the same mission and the forward Int32 half-range.

## Native attack target rules

`APIShared.Units.AttackTargetRules` coordinates exclusions at the audited native
unit-pair check. Owners publish immutable player, unit type or global ID selectors.
See [attack target rule integration](THIRD_PARTY_GUIDE.md#attack-target-rules).

## Local input and mod keybinds

`APIShared.Input.InputState` reads physical Unity input, Noesis event modifiers or the
game's configured action state. `ModKeybinds` registers mod actions and lists them under
**Mod Keybinds** at the bottom of the game's Hotkeys list. Each action reads and writes its
own existing local setting. See [mod keybind integration](THIRD_PARTY_GUIDE.md#local-input-and-mod-keybinds).

## Local troop-command input

`APIShared.Units.TroopCommandInputEvents` reports local command releases with
the final map tile and the ordered unit IDs under the cursor.
See [troop-command observation](THIRD_PARTY_GUIDE.md#troop-command-observation).

## Critical save participants

`ModApiClient.CriticalSaves` enrolls an owner-matching versioned record in the shared
SP/editor protected writer, with private prepare/release state and original-record
protection observations. Acquisition is dormant; enrollment is explicit and
process-lived. Participants requiring NativeStorage can read the exact frozen
or original protected companion fingerprint. See
[startup, prerequisites and limits](SAVE_DATA.md#opt-in-protected-save-participants)
and the [compiled example](../examples/ThirdPartyMod/SaveDataExample.cs).

## Managed save calls

`APIShared.Savegames.ManagedSaveEvents` pairs passive begin and completion
callbacks at `EngineInterface.SaveSaveGame`. Use it to observe the managed
result, a veto or an exception. See the [save observer contract](THIRD_PARTY_GUIDE.md#managed-save-observation).

## Managed engine-run boundaries

`APIShared.Simulation.EngineRunEvents.TryRegister` observes the begin and end of
an admitted managed engine call with one ordered callback snapshot. The pair
also surrounds calls that return zero or throw. For time-based rules use the
native tick API above. See the [engine-run contract](THIRD_PARTY_GUIDE.md#managed-engine-run-boundaries).

The existing owner also contains an internal, explicitly bound NativeRun
exclusion foundation. It supplies no public suspension client and does not change
the observer API. See its [scope and lifetime](WORKER_PRODUCTION_BONUS.md#internal-nativerun-exclusion).

## Managed IL patches that cannot break other patches

`APIShared.Patching.SafeIlHook.TryInstall` installs a MonoMod IL hook whose
manipulator never throws: a failed edit is rolled back and reported, and every
other IL hook and Harmony patch of the method keeps working. `SafeIlHook.Wrap`
guards a hook you create yourself, `SafeIlHook.TryEdit` an independent part of a
manipulator, and `APIShared.Patching.SafeTranspiler.Run` a Harmony transpiler.
See [Safe managed IL patches](THIRD_PARTY_GUIDE.md#safe-managed-il-patches).

## In-game test automation

| Entry point | Contract |
| --- | --- |
| `ModApiClient.Automation.Start` | Explicit Unity-thread test run, one active run per process, frame-driven steps and monotonic timeouts |
| `AutomationClient.StartManual`, `AutomationRun.AdvanceFrame` | Existing Unity Update drivers can advance the shared run once per frame, with pending mission PlayState observation before the test step |
| `AutomationRun.LoadSave`, `StartSkirmish` | Local game transitions with a matching managed mission receipt |
| `StartSkirmish(SkirmishStartOptions)` | Local player or spectator setup with a map, teams, authored start positions, built-in or custom lords, AIV/AIC selection and starting rules including Extreme Troops |
| `StartSkirmish(map, opponents, peaceTimeMinutes, beforeLaunch)` | One synchronous Unity preparation after lobby setup, followed by live room/map revalidation before ordinary Play; existing overload remains unchanged |
| `StartSkirmish(map, opponents, peaceTimeMinutes, beforeLaunch, spectator)` | Optional Vanilla spectator mode chosen in the lobby before map and opponents; same room with no human row through launch, and a spectator PlayState after start; `false` equals the four-argument overload |
| `WaitForPlayState`, `WaitForTicks`, `SetPause`, `ZoomStep` | Separate current-mission readiness, native time, pause state and applied zoom checks |
| `ClickNoesis`, `InSimulation`, `TrySpawnBuilding` | Local UI input, short Extender operations under the engine monitor, and confirmed building identity |
| `TryGetDrawnTileSprite`, `TryGetDrawnUnitSprite` | Read-only `DrawnSpriteInfo` of the sprite currently drawn on a game tile (tile or chevron layer, current rotation) or a unit's body renderer; Vanilla only for the game's own sprite objects in a GM slot (appended or swapped mod art is not), with GM file/image; false with a reason instead of exceptions |
| `TryCaptureScreenshot` | Validated new absolute `.png` path in an existing writable directory, then an asynchronous end-of-frame Unity screenshot; false with a reason instead of exceptions |

See [In-game test automation](THIRD_PARTY_GUIDE.md#in-game-test-automation) for usage and limits.

## Demand-driven engine readback

`APIShared.Statistics.EngineReadbacks` registers prepared raw-copy callbacks at the
existing completed-run buffer publisher. Requests coalesce; the simulation caller
already owns the engine monitor, so the GUI never waits for it. No automatic work,
tick guarantee, UI dispatch or permission policy is provided. See the
[usage and lifetime contract](THIRD_PARTY_GUIDE.md#demand-driven-engine-readback).
The broker does not change selection observers or game results.

## Native field knowledge

`APIShared.NativeKnowledge.NativeFieldCatalog.Default` exposes immutable field IDs,
qualified meanings, exact-storage aliases and evidence independently of game readiness.
`NativeFieldReader.TryGetCurrent(out reader)` returns the process-owned reader after
the existing native hash initialization; availability does not imply image/layout support.
Reads require an exact typed key and a caller-owned valid complete record view.
Uncertain meanings require explicit opt-in, which never bypasses unverified storage.
The two [workshop production fields](../src/NativeKnowledge/FELDKATALOG.md#nkf-000093)
distinguish the latched current good from the requested next good and retain the
Extender declaration names as exact-storage aliases.
See the [integration contract](../src/NativeKnowledge/INTEGRATION.md) and the
[human-readable field catalog](../src/NativeKnowledge/FELDKATALOG.md).

Separately reviewed [native function names](../src/NativeKnowledge/FUNKTIONEN.md)
are retained as offline authoring metadata in `functions.json`; they do not expose
native invocation or address-resolution APIs.

## Game-independent content

`APIShared.ModData.ModDataNamespaceReader.Read(json, modGuid, source)` in
`APIShared.Content.dll` reads one GUID namespace into a recursively immutable snapshot.
It needs no game installation and targets .NET Standard 2.0. See
[content integration](THIRD_PARTY_GUIDE.md#game-independent-content).

`ModDataDocumentJson` provides bounded sidecar validation and strict stream decoding
in Content. Runtime `ModDataAccess` reads the current map archive, explicitly local
Lord sidecars or an optional confirmed selected-Lord source. See
[mod data access](MOD_DATA.md) for authority, provider and lifecycle contracts.

`APIShared.ModSettings.MissionModSettingsDocument`, `MissionModSettingsEntry` and
`MissionModSettingsJson` in Content provide mutable schema-3 authoring documents,
validation, pruning and deterministic JSON, without file access or runtime settings
application. See the same [content guide](THIRD_PARTY_GUIDE.md#game-independent-content)
for limits, mutation semantics and a minimal example.

`APIShared.Maps.TrailContainer` in Content reads the restart block of a `.trail`
container and extracts the embedded map without it, from caller-owned bytes. Section
data and unknown trailing data are copied unchanged; it neither loads nor validates the
map for the game. See [Trail containers](THIRD_PARTY_GUIDE.md#trail-containers).

`SavegameModSettings.GetParticipantDiagnostics()` reports accepted and rejected
Map/Trail/Savegame settings participants from the existing registrations, including
typed status, reason and read-only host property metadata. Its purpose overload
preserves the distinction between automatic saves and mission authoring. It shares
discovery with the existing automatic selection; see
[participant diagnostics](MOD_SETTINGS.md#settings-participant-diagnostics).

`MissionModSettingsPreparation` in the runtime assembly captures host authoring
choices/current snapshots, validates known overrides and materializes detached
Map/Trail working snapshots. It does not apply settings or own mission lifecycle.
See [mission settings preparation](MOD_SETTINGS.md#mission-settings-preparation).

`[PresetLocal]` and `[SyncPerPlayer]` remain personally editable and persistent across
mission contexts. `[MissionIndependent]` optionally extends that behavior to Host
properties without changing host authority. `GetMissionHostProperties` filters these
from mission authoring. Complete configuration backends with personal values implement
`IModSettingsPersonalPersistenceBackend`; see [personal-value contracts](MOD_SETTINGS.md#personal-values-and-mission-independent-host-settings).

`[ModSettingRenamedFrom]` keeps stored values of a renamed setting (saves, Trail author
rules, Map/Trail mission settings, personal settings, presets). `IModSettingsSnapshotMigration` converts saved values
whose meaning changed, and `ModSettingsMigration.MigrateStoredSnapshot` applies both to a
mod's own stored format; see [renamed and converted settings](MOD_SETTINGS.md#renamed-and-converted-settings).

`IModSettingsStoredSnapshotMigration` separately converts sparse selected stored values
before missing defaults are added. `ModSettingsMigration.MigrateRawStoredSnapshot`
preserves explicit-value presence and isolates converter buffers. Personal/published
presets and save/Map/Trail preparation use the optional contract; existing mission
converters and endpoints without it retain their behavior. See
[pre-default conversion](MOD_SETTINGS.md#converting-missing-stored-values-before-defaults).

`ModSettingsMigration.RegisterModMove` adds declarative cross-mod ownership moves to
that pipeline. Typed moved settings, auxiliary copied settings and fixed destination
defaults preserve old mission values and author modes without enabling unrelated new
features. Explicit destination entries win; Player follows the new owner. Save loading
uses it automatically; Map/Trail sources call `MigrateMissionDocument` before validation
and caching. See [owner moves](MOD_SETTINGS.md#moving-mission-settings-between-mods).

`MissionModSettingsSession` applies and cleans up temporary contexts with explicit
playable/preview/authoring/materialized policies and lifecycle-confirmed adoption.
Internal snapshot application suppresses intermediate transport/storage, isolates
failing reflected setters (code-default fallback) and retains failed cleanup for a
bounded retry. The managed Extender settings receiver dispatches copied
packets to the shared Unity FIFO with lobby/session invalidation and original sender
validation; a multiplayer start applies them before its map loads. See the [mission application contract](MOD_SETTINGS.md#applying-and-leaving-a-mission-context).
`MissionModSettingsCreatorRules` shares author-rule capture with savegame rule
materialization. See [mission application](MOD_SETTINGS.md#applying-and-leaving-a-mission-context).

Optional runtime tracing is marked `API_SHARED_DIAGNOSTICS` and defaults to off;
see [diagnostic opt-in and observer demand](THIRD_PARTY_GUIDE.md#diagnostic-opt-in-and-observer-demand).

The development-only [early dependency correction](DEPENDENCY_BOOTSTRAP.md) uses
an independent, pair-validated bootstrap companion. It adds no public API and has
not yet passed the transferred assembly's game/package-lifecycle acceptance.

The internal [Fixes wheat-sale compatibility correction](FIXES_COMPATIBILITY.md)
runs once at verified startup, after the optional Fixes plugin. It repairs the
supported legacy stack load and division-based prefix in place. It adds no public
API and refuses unknown binary/startup contracts independently of public services.

Opt-in [Script Extender replacements](../src/ScriptExtenderReplacements/DOCUMENTATION.md)
provide the corrected `APIShared.ScriptExtenderReplacements.GamePathingManagerAPI`
table methods. These require explicit caller migration and do not hook SE methods.

APIShared also provides internal [Script Extender fixes and installation diagnostics](SCRIPT_EXTENDER_FIXES.md).
They require no capability acquisition or consumer registration and are implemented
separately in `src/ScriptExtenderFixes`. Unsupported dependency implementations are
skipped without disabling the public services below. The popularity display correction
automatically follows changed SE contribution values in reports and building panels,
without modifying simulation or requiring consumer registration. A separate world-popup
correction selects the campfire mask from its own displayed popularity snapshot before
Vanilla caches it. The interpolate-event
correction reuses SE's per-unit event object only while every subscriber provably
reads it synchronously; other subscribers keep SE's allocation.
The Lord media correction treats absent custom Lord identities as unavailable optional
media, retaining original native paths and reporting missing metadata once per process.

APIShared-owned interface text comes from the private [language catalogs](THIRD_PARTY_GUIDE.md#apishared-interface-language),
including presets, save/load, Workshop dialogs, the standalone publisher and generated bootstraps.
Consumer translations and the protected preset localization contract retain precedence.

The lobby mismatch correction replaces SE's generic "missing mods!" popup with up to
two named differences and local/host versions, plus a permanent client-log hint.
The client log contains every detected difference. Join decisions and client-only
mod exemptions remain SE-owned; unavailable host metadata is reported explicitly.
The title "Different mods" describes differing mod lists without asserting incompatibility.

Capabilities are acquired through `ModApiClient` or `IApiShared`; shared event brokers also expose static registration methods. The command, presentation, recruitment and market entries below require APIShared 0.6.0 or later. The table describes the existing contracts, not a guarantee of support for every game build. Always inspect returned diagnostics. All unit/building/player game IDs are one-based where documented; array indices are not game IDs.

Rounded fear coefficients and fixed contributions per signed level use [`Economy.FearPopularity`](THIRD_PARTY_GUIDE.md#rounded-fear-popularity). This opt-in development API preserves SE behavior while inactive and shares the same result with the report correction. [`Economy.PopularityOverrides`](THIRD_PARTY_GUIDE.md#human-and-ai-contributions) (requires APIShared 0.16.0 or later) adds independent Human/AI ordinary-source policies; fear handles support the same targeting with `SetTargetedLevelContributions`.

| Area / entry | Purpose and availability | Thread, ownership and lifetime |
|---|---|---|
| `TryGetMissionLifecycle` | Managed initialization checkpoints, completed mission start/end and current context, including orderly Unity quit; startup member check ([guide](MISSION_LIFECYCLE.md)) | Register on Unity thread; publisher-thread notifications; no guaranteed observer sort; late start replay only; process lifetime |
| `ModApiClient.TryGetNativeWorldReads` | Coherent managed-ready metadata for the current native world; [read workflow and limits](MISSION_LIFECYCLE.md#acquire-protected-native-world-reads) | Caller holds the validated actual engine monitor; known-mode immutable value; retained world reads return fresh metadata; point-in-time observation grants no mutation or pointer lifetime authority |
| `NativeWorldReadClient` | [Tile, nearby building and wall-corner queries](MISSION_LIFECYCLE.md) | Caller holds the verified engine monitor; returns copied facts under the applicable world and game-build contract |
| `APIShared.GroundOwnerMap` | Optional prepared nearest-building owner lookup for many game tiles | Main-thread acquisition and disposable demand per radius; any-thread table reads; mission-scoped results; [contract](MISSION_LIFECYCLE.md#prepared-ground-owner-lookup) |
| `ModApiClient.TryGetMissionPlayStateReadiness` | First fresh PlayState after managed mission Start, without a loading/pause timeout; see [guide](THIRD_PARTY_GUIDE.md#current-mission-playstate-readiness) | Unity callbacks and ready replay; immutable session receipt; end/replacement invalidates Current; no HUD/identity/authority guarantee |
| `ModApiClient.TryGetCoopAiStartImport` | Single owner of Vanilla's Coop Trail default-castle upload: imports provider plans (standard/community/historical castles or explicit candidates, optional custom AIC) per AI slot; startup member check ([guide](THIRD_PARTY_GUIDE.md#coop-trail-ai-start-import)) | Register on Unity thread; providers run once per Coop start attempt inside the native multiplayer initialization; contradicting plans abort the attempt; Vanilla unchanged without plans; process lifetime. The same object implements `ICoopAiStartPreviewCapability` for start-button checks; plans may confirm fewer candidates than they list (`ConfirmedCandidateCount`) |
| `MissionRestart.Run(ownerGuid, action)` | Explicit same-mission restart encompassing preparation and loading; links replacement sessions for settings ownership | Unity thread, ready non-editor source; nested calls share one attempt; no persistence or settings transport |
| `MissionRestart.TryValidateMultiplayerMap(setup, map, coopTrail, coopMission, out reason)` | Preflight for reloading the verified map of the current multiplayer mission in its retained lobby | Unity thread, on each peer before commit; the caller coordinates the restart |
| `TryGetLobbyState` | Managed immutable multiplayer-lobby snapshots; startup member check | Register on Unity thread; immediate known-state replay; deterministic owner/ID ordering; process lifetime |
| `TryGetPlayerDefeat` | Managed one-shot lord death and official loss transitions; `IPlayerDefeatStateCapability` current snapshots (0.24.0 or later) | Observation starts with the first subscriber. Transition callbacks never replay the baseline; state observers replay current snapshots, including loaded losses. No implicit UI dispatch; process lifetime |
| `TryGetUnitHudPresentation` | Categories, image overrides, interactions, recruitment tickets and control groups; startup member check | Unity/Noesis presentation; owner-local IDs; ambiguity preserves Vanilla; logical activation extension; process lifetime |
| `TryGetHudExtrasButtons` | Independent side-HUD buttons, paging and popup tooltips; startup member check | Unity-thread factories/commands; owner-local IDs; logical activation; process lifetime |
| `TryGetBriefingGoldPresentation` | Ordered adjustments after Vanilla briefing calculation; startup member check | Presentation publisher; stage/owner/ID ordering; invalid results preserve last safe value; process lifetime |
| `TryGetGatehouseTiming` | Typed timing/distance settings | Native validation required; exclusive owner; permanent hook and logical state; automation via `IGatehouseAutomationCapability` |
| `TryGetGatehouseDistanceOrigin` | Vanilla begin coordinate or complete-bounds center | Native validation required; exclusive owner; permanent runtime state |
| [`BuildingGeometry`](../src/Buildings/BuildingGeometry.cs) | Center of a square footprint in eighths of a tile | Pure coordinate calculation, any thread |
| [`GatehouseClosingRules`](../src/Buildings/Gatehouse/GatehouseClosingRules.cs) | Exclude candidates beyond both active closing distances | Read-only, use live records in the synchronous gatehouse query |
| `TryGetBuildingRepair` | Repair quote and repair-tooltip presentation; startup member check | Acquired on demand after native initialization; respect each operation's contract; UI on Unity thread |
| `TryGetAivBuildStep` | Before/after observation around one unchanged Vanilla call | Native caller thread; deterministic begin order and reverse completion; owner-local IDs; process lifetime |
| `APIShared.GameModes` | Mode snapshots, caller-defined contexts and optional permissions | No automatic permission enforcement; use the relevant mission snapshot; explicit multiplayer policy |
| `APIShared.ModSettings` | Settings base class, registration, presets, sources and search | Unity-thread UI/registration; host/per-player publication waits for the appropriate lobby/transport identity; personal persistence remains isolated ([guide](MOD_SETTINGS.md#presets-without-serpsmodshost)) |
| `APIShared.Commands.GameActionEvents` | Managed command Pre, opt-in final validation, Accepted and Post | Startup-thread registration; actual caller thread; order/owner/ID sorting; process lifetime |
| `APIShared.Presentation.AllyPanelButtonEvents` | Shared ally-panel button interception; first claim wins and later Pre can veto | Startup-thread registration; actual caller thread; [contract](ALLY_GOODS_PANEL.md#coordinating-button-actions) |
| `APIShared.Presentation.PresentationEvents` | Named HUD interception and Post-only building panel setup with optional logical activation | Startup-thread registration, actual presentation caller thread, owner-private State and process lifetime |
| `APIShared.Presentation.MarketSelections` | Exclusive virtual selection for a custom good over the native Market panel; scoped tagged trade commands | Unity-thread registration and dispatch; fresh world/HUD/player/slot/GlobalId validation; [guide](THIRD_PARTY_GUIDE.md#custom-goods-in-the-native-market-panel) |
| `ModApiClient.Ui` | Owner-bound deferred Unity posts and coalesced before-render refresh demand | Managed initialization; pause-capable, thread-safe request/delay/cancel/continuous handles; [contract](THIRD_PARTY_GUIDE.md#deferred-unity-work-and-refresh-demand) |
| `APIShared.Presentation.VisibleMapRenderEvents` | Ordered native render preparation and reverse cleanup, original exactly once, native dormant guard | Register after native library initialization; caller thread; [contract](THIRD_PARTY_GUIDE.md#shared-render-and-pause-menu-presentation) |
| `APIShared.Presentation.RadarPresentation` | Shared minimap refresh requests and sample points for the image that actually reached the texture | Register on Unity after LibraryLoaded; read displayed projection on Unity; [contract](THIRD_PARTY_GUIDE.md#shared-minimap-and-singleplayer-timing) |
| `APIShared.Presentation.SinglePlayerTickScheduling` | Exclusive accelerated singleplayer clock, picture-buffer backpressure, and save admission | Register early in Awake; configure by real-time queue budget; [contract](THIRD_PARTY_GUIDE.md#shared-minimap-and-singleplayer-timing) |
| `APIShared.Presentation.IngameMenuActions` | Named two-slot ESC rows, inline custom controls (`TryRegisterContent`), explicit takeovers, original-button overrides (`TryOverrideVanillaAction`) and conditional hiding on both pages (`TryRegisterVanillaSuppression`), cached occupancy, optional tooltips and a scrollable additional-actions page | Unity-thread registration/query/providers/commands; event-driven invalidation, permanent registrations; [contract](THIRD_PARTY_GUIDE.md#esc-menu-rows-and-additional-actions) |
| `APIShared.Presentation.MissionOverEvents` | End-screen buttons, managed end state and game-over OST; ordered Pre/Accepted/Post with guarded at-most-once deferral | Caller thread; permanent hooks installed on demand; [contract](THIRD_PARTY_GUIDE.md#end-screen-presentation) |
| `APIShared.Presentation.PaintEvents` | After-paint callbacks for body sprites, tile images, chevrons, tile colours and map draw-list layers; ordered claims to replace a result | Startup registration; painting thread (Unity); order/owner/ID; optional sprite-file filter; first registration hooks that site; no replay; process lifetime |
| `APIShared.Presentation.LordGraphicVariants` | Per-lord replacement building, wall, ground, animation and unit graphics from sprite packages, drawn through the shared paint sites | Unity main-thread registration; package folders or code-built packages; selection by custom lord, AI lord, graphics type, culture, all AI; package priority and optional prepared background owner lookup (`resolveOwner` or `ownerRadius`); reported equivalent atlas repacks; confirmed Extender overrides only with package opt-in; claim first; logical switch-off per owner (`TrySetActive`); local presentation; process lifetime; [guide](LORD_GRAPHIC_VARIANTS.md) |
| `APIShared.Recruitment.RecruitmentRequestPolicy` | Pure recruitment ceilings and pending-reservation arithmetic | No hook or native affordability guarantee; consumers own reconciliation |
| `APIShared.Recruitment.RecruitmentMaterialUi` | Shared European weapon-stock HUD bypass predicates | Validated 26-site IL contract; OR combination; process lifetime |
| `APIShared.Recruitment.RecruitmentAvailability` | One shared pass that disables Vanilla recruit buttons by side-effect-free predicates, with one context per GUI check | Startup-thread registration; GUI-check Post on its Unity caller thread, only in Vanilla recruitment panel modes; already disabled buttons stay untouched; OR combination; process lifetime |
| `APIShared.Presentation.TroopActionHud` | Shared Vanilla troop-action slots and automatic HUD pages; legacy host visibility/layout coordination | Unity thread; owner-local button IDs; logical activation; independent command/factory failures; process lifetime |
| `APIShared.Economy.MarketPriceEvents` | Native buy/sell query Pre/Post and replacement totals | Register after LibraryLoaded initialization; audited image only; actual native caller thread; process lifetime |
| `APIShared.Economy.AutoTrade` | Confirmed Vanilla AutoTrade permission for the current mission | [Consumer contract](THIRD_PARTY_GUIDE.md#respecting-the-vanilla-autotrade-option); read-only, audited image only |
| `APIShared.Economy.AiMarketSellPolicies` | Final AI reserve and pre-booking quantity policies, OR-combined native safety | [Contract and example](AI_MARKET_SELL.md); initially disabled; native caller thread; process lifetime |
| `APIShared.Economy.AiMarketEvents` | Paired native AI purchase-decision, recruitment, buy and sell observations (0.62.0) | Initially disabled registrations; nested caller-private numeric tokens; original exactly once; [guide](THIRD_PARTY_GUIDE.md#observing-ai-trade-and-recruitment) |
| `APIShared.Multiplayer.MultiplayerResync` | Atomic record, lifecycle and rebuild registration with typed `ResyncState` containers (0.89.0) | [Registration and drift checks](THIRD_PARTY_GUIDE.md#registering-a-complete-repair-participant) |
| `APIShared.Multiplayer.MultiplayerResyncEvents` | Critical callbacks at the common executed Vanilla repair boundaries (0.62.0) | Engine-serialized native caller; process lifetime; participant failure is terminal; [guide](THIRD_PARTY_GUIDE.md#multiplayer-repair-boundaries) |
| `APIShared.Savegames.NativeWorldRestoreEvents` | Ordered critical callbacks after raw native world restoration, before derived folds (0.62.0) | Engine monitor held; false or exception rejects restoration; [save guide](SAVE_DATA.md) |
| `APIShared.Units.UnitSettledEvents` | Created, recruited, assigned and disbanded units once their native creation or type change has finished; value notifications | Startup registration; SE simulation-tick thread; trigger order, then order/owner/ID; first registration subscribes to SE; no replay; process lifetime |
| `APIShared.NativeSites.NativeSiteRegistry` | Prefer a shared APIShared service; use the registry for hooks APIShared doesn't cover yet. Cooperative registry of CrusaderDE.dll native sites: register a span before hooking it (Exclusive, ChainableEntry, CallOnly, Observe), get an acceptance or a refusal naming the owner, query owner and mode by RVA or span. A refusal identifies a conflict without resolving it; an accepted overlap only means no byte overlap, not compatibility | Any thread; register at startup or install time; atomic groups; allocation-free snapshot queries; process lifetime, unregister only to roll back; sees only registered sites ([guide](NATIVE_SITES.md)) |
| `APIShared.Savegames.VersionedSaveData` | Versioned per-mod save records over Script Extender `ModSaveDataAPI`: migration steps, unknown entries kept, documented load results | Register during startup; capture on the Extender's save thread; one load result per archive load in owner/identifier order; process lifetime |
| `ModApiClient.CriticalSaves` | Explicit protected-writer enrollment for an owner-matching versioned record; prepare/release checkpoints and original-marker observations | Initialized Unity startup before world/load; SP/editor only; exact Prepared delivery for marker reads; process lifetime; [contract](SAVE_DATA.md#opt-in-protected-save-participants) |
| `APIShared.Audio.SoundSourceEvents` | Native-stage Pre for attributed soldier and melee-kill sound calls: acting unit ID, GlobalId and type, the killed victim, and sound ID replacement before the native record exists | Any-thread registration; native game-tick thread inside the wrapper; order/owner/ID; no replay; allocation-free struct args; process lifetime |
| `APIShared.Audio.SoundSourceSelection` | Optional set of catalog sources (by key or situation) for `SoundEvents`/`SoundSourceEvents` registrations; unselected sources stay native | Immutable; any thread; fixed per registration; existing overloads equal `All` ([guide](AUDIO.md#source-selections)) |

Entries marked *startup member check* resolve every Script Extender and game member their own code binds when they are created ([member lists](../src/Core/Internal/ManagedMemberContract.cs)). If one is missing or has another type or signature, only that capability reports `ValidationFailed` with the member in `Reason` and logs one error; other capabilities are unaffected, and nothing is checked per call. A capability whose members resolve is never made unavailable by this check.

The catalog describes this source checkout. Check the selected package and its
public declarations before assigning a consumer minimum version; source features
may not yet be present in published downloads.

## Multiplayer packets

Register through `ApiShared.ForMod(ownerGuid).Network`. For new multiplayer
protocols use APIShared 0.79.4 or later and choose `RegisterStableMessage<T>`,
`RegisterStableChore<T>` or
`RegisterStableAuthenticatedChore<T>`. These channels address a route by the
owner GUID, registration name, transport and protocol version. Stable Chores and
required messages must match across peers. Stable Steam messages with functionality
that can safely be absent can opt out using `MessageChannelOptions<T>.RequiresPeerAgreement`.
Registration order can vary across peers.
See the [selection and migration guide](THIRD_PARTY_GUIDE.md#stable-network-channels).

Existing `RegisterChore<T>` and `RegisterMessage<T>` channels (0.7.0 or later)
and `RegisterAuthenticatedChore<T>` channels (0.23.0 or later) use Extender IDs
assigned in registration order. `ReservePacketTypes` reserves legacy types early.
All channels require explicit MessagePack formatters. No SerpsModsHost dependency
is required.

`NativeReadinessProof` (0.61.0) evaluates whether the expected peers confirmed the
same authenticated native command and tick. [Integration guide](THIRD_PARTY_GUIDE.md#native-readiness-proofs)

Channel options accept logical activation, validation, payload limits and diagnostic
callbacks; message options additionally accept a pure deep-copy callback. Messages
can target the game, one 1-based player ID, active-lobby peers or a Steam ID.
`ChoreTransport.Send/TrySend` adapts existing registered packet hooks and enforces
the 1200-byte Chore cap including the packet ID. `TryPostPresentation` posts copied
UI/log work without delaying simulation execution.

The consumer owns current-session authority, deterministic gameplay, stable IDs,
protocol compatibility, acknowledgements and operation deduplication. Local
`Submitted` results do not prove execution or peer delivery. The Extender's public
Chore API returns void and retains its own fallback; APIShared preflights known
manager/size failures but cannot promise an atomic native queue acknowledgement.
See the [networking guide](THIRD_PARTY_GUIDE.md#multiplayer-actions-and-messages) and
[compiled example](../examples/ThirdPartyMod/NetworkingExample.cs).

## Multiplayer simulation agreement

`APIShared.Multiplayer.SimulationAgreement` (0.58.2) agrees on whether all peers can
use each registered simulation feature before the native map load. Required features
block unequal readiness or missing registrations. Optional features use the Vanilla
path unless every peer registers them and is ready. Its runtime fault report can
attach stable owner, feature and cause identifiers to correlate peer logs.
See the [registration contract](THIRD_PARTY_GUIDE.md#agreeing-on-simulation-features).

`MultiplayerResyncEvents` (0.62.0) exposes common repair start/completion boundaries.
It supplies no state transport: consumers decide whether to restore or deterministically
reset their extra state. See [repair boundaries](THIRD_PARTY_GUIDE.md#multiplayer-repair-boundaries).

`MultiplayerResyncData` (0.65.0) registers versioned simulation records for
host-authoritative restoration before Vanilla releases a repair. Registration
options support periodic state comparisons and a deterministic rebuild selected
by the host. Matching
local records are reused and changed records are transferred in bounded
windows. Snapshots above the 128 MiB memory budget use temporary storage
within the same Vanilla repair. See [the provider contract](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair).

`TryRegisterEarlyCapture` (0.67.0) opts a frozen record into early host
capture. See [when to use early capture](THIRD_PARTY_GUIDE.md#early-capture-for-frozen-records).

The [internal session](../src/Multiplayer/MultiplayerResyncDataSession.cs) owns
the same repair state machine used by the native adapters and multi-peer tests.
It has no consumer-specific record interpretation or reset policy.

## Source map

Start at the linked contract to learn what a consumer may call. Read the service
when changing behavior; internal files are not consumer extension points.
Member-level documentation is also shipped as `APIShared.xml` beside the DLL.

| Feature | Public contracts / entry | Behavior / hook owner | Example |
|---|---|---|---|
| Client and readiness | [ModApiClient](../src/Core/ModApiClient.cs), [core contracts](../src/Core/Contracts.cs) | [ApiSharedRuntime](../src/Core/ApiSharedRuntime.cs) | [Plugin](../examples/ThirdPartyMod/ExamplePlugin.cs) |
| Registered ration foods | [Registration, source and handle](../src/Economy/FoodRations/FoodRationsContracts.cs) | [Tick and popularity](../src/Economy/FoodRations/FoodRationsRuntime.cs), [site owner](../src/Economy/FoodRations/FoodRationsNativeRuntime.cs), [stubs](../src/Economy/FoodRations/FoodRationsNativeAssembly.cs) | [Usage](FOOD_RATIONS.md#usage) |
| External production cargo | [Cargo snapshots and methods](../src/Economy/Storage/NativeStorageCargo.Contracts.cs) | [Closed cargo engine](../src/Economy/Storage/NativeStorageCargoEngine.cs), [world state](../src/Economy/Storage/NativeStorageState.Cargo.cs), [prepared load](../src/Economy/Storage/NativeStoragePreparedLoad.cs) | [Cargo and custody](../examples/ThirdPartyMod/ExternalCargoExample.cs) |
| Stockpile sectors | [Stockpile goods, sectors and looks](../src/Economy/Storage/NativeStorageStockpile.Contracts.cs) | [Runtime](../src/Economy/Storage/NativeStorageRuntime.Stockpile.cs), [claim state](../src/Economy/Storage/NativeStorageState.Stockpile.cs), [BD490 cohort](../src/Economy/Storage/NativeStockpileNativeRuntime.cs) | [Stockpile sectors](NATIVE_STORAGE.md#stockpile-sectors) |
| Saved-good retirement | [Owner handle and immutable plan](../src/Economy/Storage/NativeStorageRetirement.Contracts.cs) | [Retirement owner](../src/Economy/Storage/NativeStorageRuntime.Retirement.cs), [state transform](../src/Economy/Storage/NativeStorageState.Retirement.cs) | [Alternative storage startup](../examples/ThirdPartyMod/NativeStorageExample.cs) |
| Retired private state | [Prepared restore token](../src/Economy/Storage/NativeStorageRetirement.Contracts.cs) | [Generation-bound publication](../src/Economy/Storage/NativeStorageRuntime.PrivateRestore.cs) | [Protected archive workflow](NATIVE_STORAGE.md#restore-private-ownership-from-a-retired-checkpoint) |
| Private Armory capacity | [Election and world tokens](../src/Economy/Storage/NativeStorageArmory.Contracts.cs), [rack claim](../src/Economy/Storage/NativeStoragePrivateArmoryOccupancy.cs) | [Native Storage owner](../src/Economy/Storage/NativeStorageRuntime.PrivateArmory.cs) | [Private stock workflow](NATIVE_STORAGE.md#share-capacity-for-private-armory-stock) |
| Mission notifications | [Mission contracts](../src/Missions/MissionLifecycleContracts.cs) | [Capability](../src/Missions/MissionLifecycleService.cs), [relay](../src/Missions/Internal/MissionEventRelay.cs) | [Mission observer](../examples/ThirdPartyMod/MissionExample.cs) |
| In-game test automation | [Client and run](../src/Automation/AutomationClient.cs), [steps](../src/Automation/AutomationStep.cs), [drawn sprites](../src/Automation/DrawnSpriteContracts.cs) | [Sprite probe](../src/Automation/AutomationSpriteProbe.cs), [game scene](../src/Automation/GameDrawnSpriteScene.cs), [screenshot](../src/Automation/AutomationScreenshot.cs) | [Sprite probe and screenshot](../examples/ThirdPartyMod/AutomationExample.cs) |
| Protected native-world observations | [Read contracts](../src/Missions/NativeWorldReadContracts.cs), [guide](MISSION_LIFECYCLE.md) | [Reader](../src/Missions/NativeWorldReadReader.cs), existing mission owner | [Mission observer](../examples/ThirdPartyMod/MissionExample.cs) |
| Lobby observations | [Lobby contracts](../src/Lobby/LobbyStateContracts.cs) | [Capability](../src/Lobby/LobbyStateService.cs) | â€” |
| Multiplayer packets | [Packet contracts](../src/Networking/NetworkPacketContracts.cs), [owner registration](../src/Networking/ModNetworkClient.cs), [existing Chore sender](../src/Networking/ChoreTransport.cs) | [Chore channel](../src/Networking/ChoreChannel.cs), [message channel](../src/Networking/MessageChannel.cs) | [Networking](../examples/ThirdPartyMod/NetworkingExample.cs) |
| Defeat transitions and current state | [Player contracts](../src/Players/PlayerDefeatContracts.cs) | [Capability](../src/Players/PlayerDefeatService.cs) | [Using snapshots](THIRD_PARTY_GUIDE.md#player-defeat-state) |
| Player views and control | [Perspective](../src/Players/PlayerPerspectiveAPI.cs), [observer exceptions](../src/Players/ObserverCommandExceptions.cs) | [View identity](../src/Players/ViewIdentity/PlayerViewIdentityRuntime.cs), [input boundaries](../src/Players/Control/ControlInputNative.cs) | â€” |
| Simulation ticks and Peace Time | [Ticks](../src/Simulation/SimulationTickEvents.cs), [clock](../src/Simulation/SimulationClock.cs), [Peace Time](../src/Simulation/PeaceTimeState.cs) | [Tick source](../src/Simulation/SimulationTickSource.cs) | â€” |
| Managed engine-run boundary | [Observer](../src/Simulation/EngineRunEvents.cs) | [Existing hook](../src/Units/Selection/MarkedUnitSelectionAPI.cs), [internal gate](../src/Economy/WorkerProductionRunGate.cs), [publication](../src/Economy/WorkerProductionRunPublication.cs) | [Scope and lifetime](WORKER_PRODUCTION_BONUS.md#internal-nativerun-exclusion) |
| Enemy-unit proximity | [Contracts](../src/Buildings/EnemyProximity/EnemyProximityContracts.cs), [registration](../src/Buildings/EnemyProximity/EnemyProximityPolicies.cs) | [Runtime](../src/Buildings/EnemyProximity/EnemyProximityRuntime.cs) | â€” |
| Troop HUD | [HUD contracts](../src/Presentation/UnitHud/UnitHudContracts.cs), [action buttons](../src/Presentation/UnitHud/UnitHudActionButtonContracts.cs), [sprite colours](../src/Presentation/UnitHud/UnitHudSpriteColours.cs), [player colours](../src/Players/PlayerColours.cs) | [Service and state](../src/Presentation/UnitHud/UnitHudPresentationService.cs), [hooks](../src/Presentation/UnitHud/UnitHudPresentationService.Hooks.cs), named feature parts beside them | [HUD](../examples/ThirdPartyMod/HudExample.cs) |
| Side HUD | [Button contracts](../src/Presentation/HudExtras/HudExtrasButtonContracts.cs) | [Service](../src/Presentation/HudExtras/HudExtrasButtonsService.cs), [layout](../src/Presentation/HudExtras/HudExtrasButtonLayout.cs) | [HUD](../examples/ThirdPartyMod/HudExample.cs) |
| Side-HUD visibility | [SideHudVisibility.TryGetState](../src/Presentation/HudExtras/SideHudVisibility.cs) | Validated, read-only query on the Unity thread | [Overlay integration](THIRD_PARTY_GUIDE.md#side-hud-overlays) |
| Briefing gold | [Contracts](../src/Presentation/BriefingGold/BriefingGoldContracts.cs) | [Capability](../src/Presentation/BriefingGold/BriefingGoldPresentationCapability.cs) | â€” |
| Repair | [Contracts](../src/Buildings/Repair/BuildingRepairContracts.cs) | [Capability](../src/Buildings/Repair/BuildingRepairService.cs) | â€” |
| Gatehouse coordination | [Timing](../src/Buildings/Gatehouse/GatehouseTimingContracts.cs), [origin](../src/Buildings/Gatehouse/GatehouseDistanceOriginCapability.cs), [drawbridge helper](../src/Buildings/Gatehouse/GatehouseDrawbridgeCoupling.cs) | [Timing service](../src/Buildings/Gatehouse/GatehouseTimingService.cs), [permanent state](../src/Buildings/Gatehouse/GatehousePermanentRuntimeState.cs), [automation](../src/Buildings/Gatehouse/GatehouseAutomationNativeState.cs) | â€” |
| Selection and perspective | [Local selection](../src/Units/Selection/LocalSelectionAPI.cs), [marked units](../src/Units/Selection/MarkedUnitSelectionAPI.cs), [perspective](../src/Players/PlayerPerspectiveAPI.cs), [unit access](../src/Units/Selection/UnitAccess.cs), [group-move exclusion](../src/Units/Commands/GroupMoveExclusion.cs) | Implementation in those files | â€” |
| Modes and launch evidence | [Profiles](../src/GameModes/GameplayModModePolicy.cs), [mode capture](../src/GameModes/GameModeHelper.cs), [origins](../src/GameModes/CustomizedLaunchOrigins.cs) | Implementation in those files | [Mission policy](../examples/ThirdPartyMod/MissionExample.cs), [launch origin](../examples/ThirdPartyMod/CustomizedLaunchExample.cs) |
| Settings and presets | [View model](../src/ModSettings/Presets/PresetLobbyModSettingsViewModel.cs), [registration](../src/ModSettings/Presets/LobbyModSettingsPresetRegistration.cs), [preset contracts](../src/ModSettings/Presets/ModSettingsPresetContracts.cs), [working sources](../src/ModSettings/Presets/ModSettingsWorkingSources.cs), [dynamic providers](../src/ModSettings/Presets/DynamicPresetSettings.cs) | [Controller](../src/ModSettings/Presets/LobbyPresetController.cs), [storage](../src/ModSettings/Presets/LobbyPresetStorage.cs), [per-player coordination](../src/ModSettings/Lobby/PerPlayerLobbySettingsCoordinator.cs), [application](../src/ModSettings/ModSettingsApplication.cs) | [Personal storage](MOD_SETTINGS.md#personal-files-and-previous-installations), [Settings](../examples/ThirdPartyMod/ExampleSettings.cs), [XAML](../examples/ThirdPartyMod/Override/ScriptExtenderUI/APISharedExample.xaml) |
| Settings search / tooltips | [Explicit catalog and live configured states](../src/ModSettings/UI/ModSettingsSearchCatalog.cs), [search, slider neutral values and opt-in numeric TextBox StateValue metadata](../src/ModSettings/UI/ModSettingsSearch.cs), [tooltip sizes](../src/ModSettings/UI/ToolTipPresentation.cs) | Managed catalog snapshots, All/Active/Inactive filtering with mixed-row flags; [focus scrolling](../src/ModSettings/UI/ModSettingsHorizontalFocusScrollGuard.cs) | [Opt-in contract](MOD_SETTINGS.md#explicit-settings-search-support), [standalone search](../examples/ThirdPartyMod/SettingsSearchExample.cs), [XAML](../examples/ThirdPartyMod/Override/ScriptExtenderUI/APISharedExample.xaml) |
| Personal mission reset | `ModSettingsWorkingSourceKind.Personal`, `ModSettingsWorkingSourceRegistry.PersonalSettingsId` | Copies personal values into the editable Map/Trail context without personal persistence or changing authored source rules | [Reset source contract](MOD_SETTINGS.md#presets-without-serpsmodshost) |
| Personal preset folder | `PresetLobbyModSettingsViewModel.System_OpenPresetFolderCommand` | Opens the current mod's personal preset directory on demand | [Preset storage and dialog bindings](MOD_SETTINGS.md#personal-files-and-previous-installations) |
| Multiplayer preset sharing | `PresetLobbyModSettingsViewModel.System_SharePresetCommand` | Offers the selected saved preset to compatible lobby peers for opt-in import | [Dialog bindings](MOD_SETTINGS.md#personal-files-and-previous-installations) |
| Settings activation presentation | `PresetLobbyModSettingsViewModel.HostSettingsOpacity` / `ClientSettingsOpacity` | Content-only opacity: inactive scopes use 0.65; editing rights and stored values are unchanged | [Settings UI integration](MOD_SETTINGS.md#presets-without-serpsmodshost) |
| Mission-start settings log | Automatic for published APIShared preset endpoints; no consumer registration required | Info-level compact JSON, once per successful session; applied host values and this client's player/local values | [Log format](MOD_SETTINGS.md#mission-start-settings-log) |
| Savegame participation | [Contracts](../src/Savegames/SavegameModSettingsContracts.cs), [exclusion attribute](../src/ModSettings/ExcludeFromSavegameModSettingsAttribute.cs) | [SavegameModSettings](../src/Savegames/SavegameModSettings.cs) | â€” |
| Versioned save data | [Contracts](../src/Savegames/VersionedSaveDataContracts.cs), [registration](../src/Savegames/VersionedSaveDataRuntime.cs) | [Registry and load window](../src/Savegames/VersionedSaveDataRegistry.cs), [record codec](../src/Savegames/VersionedSaveRecordCodec.cs), [guide](SAVE_DATA.md) | [Save data](../examples/ThirdPartyMod/SaveDataExample.cs) |
| Critical save participants | [Contracts](../src/Savegames/CriticalSaveContracts.cs), [client](../src/Savegames/CriticalSaveClient.cs) | [Enrollment, 8/16 MiB aggregate consent and limits](SAVE_DATA.md#opt-in-protected-save-participants), [capture protocol](../src/Savegames/VersionedSaveCriticalCapture.cs) | [Save data](../examples/ThirdPartyMod/SaveDataExample.cs) |
| Additional route search | [Pre/Post contracts](../src/Pathfinding/Routes/RouteSearchContracts.cs) | [Registry and publication](../src/Pathfinding/Routes/RouteSearchEvents.cs) | [Route observer](../examples/ThirdPartyMod/RouteSearchExample.cs) |
| Route engine status | [RouteEngineInfo](../src/Pathfinding/Routes/RouteEngineInfo.cs) | Passive report; one engine at a time; diagnostics and option texts only. |
| Route tile rules | [Rules and rule sets](../src/Pathfinding/Routes/RouteTileRules.cs) | Passive registry; route engines read effects and the change journal ([section](#route-tile-rules)) | [Hazard tiles](../examples/ThirdPartyMod/RouteTileRulesExample.cs) |
| Coarse reachability | [PathReachability](../src/Pathfinding/Reachability/PathReachability.cs) | Query through Script Extender path components, no hook ([section](#reachability-and-line-of-sight)) | [Guide](PATHFINDING_RULES.md#asking-whether-a-place-is-reachable) |
| Path-component refresh | [PathComponentRefresh](../src/Pathfinding/Reachability/PathComponentRefresh.cs) | Synchronous native refresh in an active world under the engine monitor (0.61.0) | [Guide](THIRD_PARTY_GUIDE.md#refreshing-path-components) |
| Tile-refresh notification | [TileRefreshBroker](../src/Pathfinding/Reachability/TileRefreshBroker.cs) | Ordered Post observations of Vanilla's tile-refresh helper through one process-owned hook | [Guide](PATHFINDING_RULES.md#observing-the-native-tile-refresh) |
| Terrain cell edits | [TerrainCellEditBroker](../src/World/TerrainCellEditBroker.cs) | Ordered before/after-observed-write observations of the cells the native tile-type and clear brushes write, through two process-owned stubs | [Guide](WORLD_MUTATIONS.md#observing-terrain-cell-edits) |
| Optional ground portals | [GroundPortals](../src/Pathfinding/Reachability/GroundPortals.cs) | Mission-scoped directed ground transitions with opt-in native integration ([guide](PATHFINDING_RULES.md#optional-ground-portals)) |
| Native path-component results | [PclReachabilityBroker](../src/Pathfinding/Reachability/PclReachabilityBroker.cs) | Original result followed by ordered transforms and final observers, with audited boolean dispatcher and opt-in dispatcher-callee scopes | [Guide](PATHFINDING_RULES.md#transforming-the-native-path-component-result) |
| Line of sight | [Contracts](../src/Sight/LineOfSightContracts.cs), [LineOfSight](../src/Sight/LineOfSight.cs), [sight-blocking buildings](../src/Sight/SightBlockingBuildings.cs) | [Native calls](../src/Sight/LineOfSightNative.cs), [height dispatch owner](../src/Sight/SightBlockingBuildingsNative.cs) | [Guide](LINE_OF_SIGHT.md) |
| Building panel sections | [Contracts](../src/Presentation/BuildingPanel/BuildingPanelContracts.cs), [registration](../src/Presentation/BuildingPanel/BuildingPanelSections.cs), [recruitment areas](../src/Presentation/BuildingPanel/BuildingPanelRecruitmentAreaContracts.cs) | [Registry and detection](../src/Presentation/BuildingPanel/BuildingPanelSectionRegistry.cs), [replacement rules](../src/Presentation/BuildingPanel/BuildingPanelRecruitmentAreas.cs) | [Guide](BUILDING_PANELS.md) |
| Building actions and panel presenters | [Contracts](../src/Buildings/Actions/BuildingActionContracts.cs), [BuildingActions](../src/Buildings/Actions/BuildingActions.cs), [presenters](../src/Presentation/BuildingPanel/BuildingPanelSections.cs) | [Action registry](../src/Buildings/Actions/BuildingActionRegistry.cs) | [Guide](BUILDING_PANELS.md#presenters-and-building-actions), since 0.73.0 |
| Per-building state | [Contracts](../src/Buildings/State/BuildingStateContracts.cs), [registration](../src/Buildings/State/BuildingStates.cs) | [Native table](../src/Buildings/State/BuildingStateMemory.cs), [request Chore](../src/Buildings/State/BuildingStatePacket.cs) | [Guide](BUILDING_STATE.md) |
| Building variants | [Contracts](../src/Buildings/Variants/BuildingVariantContracts.cs), [registry](../src/Buildings/Variants/BuildingVariants.cs), [placement and AI castle plans](../src/Buildings/Variants/BuildingVariants.Runtime.cs) | [Marks and record](../src/Buildings/Variants/BuildingVariantLedger.cs), [castle plan translation](../src/Buildings/Variants/BuildingVariantPlans.cs) | [Guide](BUILDING_VARIANTS.md), [example](../examples/ThirdPartyMod/BuildingVariantExample.cs) |
| Host repair of private gameplay state | [Per-building state](BUILDING_STATE.md#usage), [butchered Hunter prey](HUNTING.md#missions-and-multiplayer) | [Resync contract](THIRD_PARTY_GUIDE.md#host-authoritative-mod-data-during-repair) | Optional, since 0.69.0 |
| Build-menu availability | [Rules](../src/Buildings/BuildMenu/BuildMenuAvailability.cs) | [Native wrapper owner](../src/Buildings/BuildMenu/BuildMenuAvailabilityRuntime.cs) | [Guide](BUILD_MENU.md) |
| Effective placement validation | [PlacementValidation](../src/Buildings/PlacementValidation/PlacementValidation.cs) | Final Pre values scoped to the current Extender call | [Guide](THIRD_PARTY_GUIDE.md#reading-effective-placement-arguments) |
| Chicken population | [Modifiers](../src/Wildlife/ChickenPopulation.cs) | [Native bridge owner](../src/Wildlife/ChickenPopulationRuntime.cs) | [Guide](CHICKENS.md) |
| Advanced path integration | [Assassin API](../src/Pathfinding/Assassin/AssassinPathAPI.cs), [attack control](../src/Pathfinding/Assassin/AssassinAttackControlAPI.cs), [gate policies](../src/Pathfinding/GateRoutes/EnemyGatePathPolicyBridge.cs), [bridge diagnostics](../src/Pathfinding/GateRoutes/EnemyBridgeDiagnosticBridge.cs), [temporary routes](../src/Pathfinding/GateRoutes/TemporaryGateRouteAcceptanceBridge.cs), [elevated moat state](../src/Pathfinding/Moat/ElevatedMoatAiState.cs) | Named native contracts and implementations beside each entry | â€” |
| AIV build observation | [Contracts](../src/Diagnostics/AivBuildStepContracts.cs) | [Capability](../src/Diagnostics/AivBuildStepCapability.cs) | â€” |
| Managed command interception | [GameActionEvents](../src/Units/Commands/GameActionEvents.cs) | [Shared event infrastructure](../src/Core/Events/InterceptionEvent.cs), [managed hook owner](../src/Core/Events/ManagedInterceptionHook.cs) | [Interception](../examples/ThirdPartyMod/InterceptionExample.cs) |
| HUD interception | [PresentationEvents](../src/Presentation/Events/PresentationEvents.cs) | Named publishers in the same file and shared event infrastructure | [Interception](../examples/ThirdPartyMod/InterceptionExample.cs) |
| Recruitment policies | [Request arithmetic](../src/Units/Recruitment/RecruitmentRequestPolicy.cs), [material UI](../src/Units/Recruitment/RecruitmentMaterialUi.cs), [button availability](../src/Units/Recruitment/RecruitmentAvailability.cs) | [Material IL contract](../src/Units/Recruitment/RecruitmentMaterialUiIlContract.cs) | [Interception](../examples/ThirdPartyMod/InterceptionExample.cs) |
| Troop action buttons | [TroopActionHud](../src/Presentation/TroopActions/TroopActionHud.cs), [button contracts](../src/Presentation/TroopActions/TroopActionButtonContracts.cs) | [Legacy layout](../src/Presentation/TroopActions/TroopActionHudLayout.cs), [paging policy](../src/Presentation/TroopActions/TroopActionPagingPolicy.cs) | [HUD](../examples/ThirdPartyMod/HudExample.cs) |
| In-game tooltip extensions | [Public service](../src/Presentation/Tooltips/TooltipPresentation.cs), [content and positions](../src/Presentation/Tooltips/TooltipContracts.cs) | Shared renderer for buildings, recruitment, siege construction and repair | [Guide](TOOLTIPS.md), [standalone example](../examples/ThirdPartyMod/TooltipExample.cs) |
| Shared paint sites | [PaintEvents](../src/Presentation/Paint/PaintEvents.cs), [paint values](../src/Presentation/Paint/PaintContracts.cs) | [Sites](../src/Presentation/Paint/PaintSites.cs), [registry](../src/Presentation/Paint/PaintRegistry.cs), [installation guard](../src/Presentation/Paint/PaintSiteGuard.cs), [guide](PAINT.md) | [Paint](../examples/ThirdPartyMod/PaintExample.cs) |
| Lord graphic variants | [LordGraphicVariants](../src/Presentation/LordVariants/LordGraphicVariants.cs), [selector and culture](../src/Presentation/LordVariants/LordGraphicVariantContracts.cs) | [Service](../src/Presentation/LordVariants/LordGraphicVariantService.cs), [paint callbacks](../src/Presentation/LordVariants/LordGraphicVariantService.Paints.cs), [package folders](../src/Presentation/LordVariants/LordVariantPackageFolder.cs), [guide](LORD_GRAPHIC_VARIANTS.md) | [Lord graphic variants](../examples/ThirdPartyMod/LordGraphicVariantExample.cs) |
| Building tooltip text | [Public broker](../src/Presentation/BuildingTooltip/BuildingTooltipPresentation.cs) | Shared presentation in that file | [Tooltip](../examples/ThirdPartyMod/BuildingTooltipExample.cs) |
| Situational audio | [Sound contracts](../src/Audio/SoundContracts.cs), [event broker](../src/Audio/SoundEvents.cs), [source contracts](../src/Audio/SoundSourceContracts.cs), [source events](../src/Audio/SoundSourceEvents.cs) | [Audio contracts and implementation](AUDIO.md) | [Sound](../examples/ThirdPartyMod/SoundExample.cs) |
| Workshop packages | [Owner-bound client](../src/Workshop/WorkshopClient.cs) | [Publishing and deployment](WORKSHOP.md), [installation core](../src/Workshop/Install/WorkshopSafeInstall.cs), [external mod managers](WORKSHOP.md#external-mod-managers-apisharedmodmanagerjson) | [Workshop](../examples/ThirdPartyMod/WorkshopExample.cs) |
| Gate access rules | [Passive registry](../src/Pathfinding/GateRoutes/GateAccessRules.cs) | [Provider contracts](GATE_ROUTING.md) | [Gate access](../examples/ThirdPartyMod/GateAccessExample.cs) |
| Native market queries | [MarketPriceEvents](../src/Economy/MarketPriceEvents.cs) | [Validated native owner](../src/Economy/MarketPriceNativeRuntime.cs) | [Integration guide](THIRD_PARTY_GUIDE.md#sharing-native-market-price-queries) |
| Native sites | [Contracts](../src/Core/NativeSites/NativeSiteContracts.cs), [registry](../src/Core/NativeSites/NativeSiteRegistry.cs) | [Owner registry](../src/Core/Internal/Native/NativeOwnershipRegistry.cs), [APIShared site catalog](../src/Core/NativeSites/ApiSharedNativeSites.cs), [guide](NATIVE_SITES.md) | [Native sites](../examples/ThirdPartyMod/NativeSiteExample.cs) |
| Unit settlement | [UnitSettledEvents](../src/Units/Settled/UnitSettledEvents.cs), [notification contracts](../src/Units/Settled/UnitSettledContracts.cs) | [Settle tracker](../src/Units/Settled/UnitSettledTracker.cs), [SE subscriptions](../src/Units/Settled/UnitSettledScriptExtenderSource.cs) | [Unit settled](../examples/ThirdPartyMod/UnitSettledExample.cs) |

Assassin obstacle control uses `AssassinAttackControlAPI.RegisterGuard(ownerGuid, callback)`
for idle-only completion, or its overload with `AssassinObstacleCompletionMode.NativeRetarget`
to run Vanilla's existing objective-based target selection after a veto. The synchronous callback
receives a one-based unit game ID on the native simulation thread and must not issue commands.
One owner holds the permanent hook; consumers implement their own logical activation predicate.
Native selection can fail or select another vetoed obstacle; it does not guarantee a successful route.
Obstacle completion does not expose consumer-defined alternative traversal search
and requires no command-engine mod.

The weighted-builder owner can call
`AssassinPathAPI.SetWeightedReconstructionEnabled(ownerGuid, enabled, ignoreGoodsyardWallFlag)`
with `ignoreGoodsyardWallFlag: true` to require a genuine wall at either endpoint
of a nonordinary reconstruction fallback. Stockpile-related IsWall flags alone
cannot authorize climbing; the search must apply the same rule. Ordinary
connections remain available; the existing two-argument overload keeps its raw
IsWall behavior. See
[weighted reconstruction](THIRD_PARTY_GUIDE.md#weighted-assassin-reconstruction).

## Game-mode permissions and settings presentation

The optional mode evaluator also has a consumer-owned [GameplayModeGate](../src/GameModes/GameplayModeGate.cs).
Feed lifecycle notifications before your own feature work; it has no automatic
subscriptions, hooks or settings side effects. The
[mode availability collection](../src/ModSettings/UI/ModSettingsModeAvailability.cs)
and [Noesis background properties](../src/ModSettings/UI/ModSettingsMode.cs) let
arbitrary mods share the same profiles with their settings UI. All presentation
configuration and refresh calls run on the UI thread. See
[the integration guide](THIRD_PARTY_GUIDE.md#optional-inactive-setting-backgrounds)
and the public example for one page-level legend and editable tinted rows.

## Side-HUD buttons

`ModApiClient.TryGetHudExtrasButtons` acquires `IHudExtrasButtonsCapability` independently of native Unit HUD hooks or troop selection. `TryRegisterButton` accepts `HudExtrasButtonDefinition`: owner-local ID, command, localized popup text, fresh Noesis Button factory, order (default 0), and optional ToolTip factory. Registration is process-lived; duplicate owner-local IDs are rejected.

APIShared places 36 x 34 buttons bottom to top inside Vanilla's `HUD_ObjectivesPanel`, reserving its Objectives/Freebuild slot. Visible active entries sort by ascending order, then ordinal owner GUID and ID. Five entries fit each page; an arrow above them cycles pages. Hidden and failed entries occupy no slots. Parent containers gate pages and activation because Vanilla's button style animates Button.Visibility.

Handles expose `SetVisible`, `SetEnabled`, `SetTooltip`, and `RequestContentRefresh`; the owner capability exposes `SetOwnerActive`. Commands are rechecked against current owner/button/HUD availability and receive the actual Button. Factories and commands execute on the Unity thread outside registry locks; exceptions isolate the entry. HUD replacement recreates visuals. This API does not impose local-troop selection or multiplayer gameplay authorization.

Default popups use the shared dark-and-gold template with 14 logical units of text relative to the button. APIShared accounts for the popup and HUD screen transforms independently. Popups have a 60000 ms duration. Empty text suppresses the popup. An optional tooltip factory must return a fresh unattached ToolTip with explicit Style or Template and controls its own sizing. APIShared sets its Content to the current text and closes it when its button is hidden or replaced. `RequestContentRefresh` retries factory failures.

<a id="vanilla-troop-action-slots-and-overflow"></a>

## Vanilla troop-action slots and pages

`APIShared.Presentation.TroopActionHud.TryRegisterButton` registers a process-lived
button in the small Vanilla troop-action field. Pass the mod GUID and a
`TroopActionButtonDefinition`: stable owner-local ID, command, localized rollover
text, fresh Button factory, nonnegative priority (default `0`) and optional
context/hover callbacks. Duplicate owner-local IDs are rejected. The handle exposes
`SetVisible`, `SetEnabled`, `SetTooltip` and `RequestButtonRefresh`; visibility
defaults to **false**, command availability to true. Registration alone never
enables gameplay.

The factory receives `UnitHudActionButtonContext`, runs on the Unity thread outside
registry locks and returns an unattached Button fitting 36 by 37 HUD units. Use the
current HUD resource scope for Vanilla styles and sprites. APIShared owns the
Command, Visibility and IsEnabled properties. A factory failure isolates that entry;
an explicit button refresh or a new HUD/player-colour context permits another attempt.
Commands recheck current context and `CanExecute`, run outside registry locks and
are exception-isolated. No implicit network command is sent. Consumers retain
feature authorization and multiplayer synchronization.

If HUD grouping or its namescope is incompatible, Vanilla remains unchanged and
typed presentation pauses until a HUD or mission reset, a new registration, or an
explicit `RequestButtonRefresh`; ordinary visibility or enabled-state changes do not retry it.

Visible entries sort by ascending priority, then ordinal owner GUID and button ID.
Vanilla controls, foreign controls and existing legacy-host assignments reserve
their positions first. The first page keeps Vanilla actions and uses up to two free
positions for registered actions. When every action fits, no navigation is shown.
Otherwise a split navigation button occupies the bottom-right position, or the
bottom-middle position if the right one is reserved. If both are reserved, narrow
navigation appears immediately beside the grid at the ordinary Engineer Back
anchor. The Engineer construction submenu itself remains Vanilla and suspends paging.

The upper half points right and advances; the lower half points left and goes back.
Both directions wrap, including first page to last page through Back. Navigation
stays in the same position on all pages of the current layout. Further pages use the
same three-column, two-row action field, temporarily hiding only the Vanilla group
while its internal state keeps updating. They can hold five registered actions, or
six when navigation is outside; foreign controls and legacy assignments still
reserve their positions. Entries already direct on the first page are not repeated.
Hidden and failed entries occupy no position; disabled entries remain visible and
support rollover text. The separate own-troop button strip described below keeps
its existing layout and paging.

Invoking an action keeps the current page. There is no overflow popup or auto-close
checkbox; the former local `TroopActions.AutoCloseMenu` value is no longer read.
Selection/player changes, a different or hidden HUD, modal menus, the Engineer
submenu, mission end and HUD replacement return to the first page. If the visible
action set changes within the same selection, the current page is clamped to the
remaining pages. If overflow disappears, the first page is restored. Commands
recheck current page membership as well as selection and command availability, so
an old button cannot invoke an action that has moved off the current page. HUD clicks
do not become world clicks; world clicks retain ordinary game behavior. Page state
is local presentation state and is not saved or synchronized.

The service requires a valid, interactive own-troop selection, including the editor
where that context exists. Context callbacks report gains/losses of that context for
a visible registration; changing pages does not change context.
Rollover text uses the Vanilla troop location, never a popup. If `hoverChanged` is
supplied, the consumer owns rollover presentation and must clear it on false; this
also supports rich metadata and disabled-button descriptions. Hover loss is reported
when a button is hidden or its presentation ends. Callbacks run on the Unity thread
outside locks and failures do not stop other registrations.

Legacy `SerpTroopAction_` hosts keep their existing contract and slot order. They are
not automatically moved onto additional pages: consumers must opt in through the typed
registration. [HudExample](../examples/ThirdPartyMod/HudExample.cs) shows both this
registration and the independent strip/side-HUD interfaces.

## Own-troop action buttons

Acquire the owner-bound HUD service with `ModApiClient.TryGetUnitHudPresentation`,
then test for the optional `IUnitHudActionButtonsCapability` interface.
`TryRegisterActionButton` accepts an owner-local ID, command, nonempty localized
tooltip, content factory and optional sort order (default `0`). It returns a
process-lived logical handle for visibility, enabled state, Vanilla rollover text updates and
content refresh. No consumer supplies screen coordinates. Duplicate owner-local
IDs are rejected; the same ID under a different owner is independent.

Active visible entries are sorted by ascending order, then ordinal owner GUID
and button ID, and placed right to left beside Vanilla's Control Groups button.
Hidden entries consume no slots. A small arrow to its right cycles pages when
the measured space is insufficient. Owner activation applies to these entries
as well as existing HUD contributions.

Content factories run on the Unity thread outside the registration lock and
must return fresh unattached content fitting 35 by 35 HUD units. They run again
after explicit refresh, HUD replacement or player/colour changes; the context
contains the current HUD resource scope and the remapped Vanilla player colour.
Factory failures hide that entry until refresh or a context change and do not
stop other entries. Commands are reauthorized and exception-isolated at execution.
No implicit network command is sent: consumers retain their own multiplayer policy.

The strip is restricted to a nonempty local selection in the interactive Vanilla
troop container. Replacement foreign-unit displays cannot enable it merely by
setting `Show_HUD_Troops`. Context notifications report availability changes
(including owner/button visibility changes), not page changes; hover notifications
include hiding hovered entries. These optional callbacks also run on the Unity
thread, outside locks, with exception isolation. Registrations have no hook teardown.

## Unit HUD sprite colours

Requires APIShared 0.24.0 or later.

`PlayerColours.TryGetUiColour(playerId, out uiColour)` reads the colour Vanilla's unit HUD
sprite update uses for a player: UI/portrait order 1..8, not the material palette order of
map sprites and labels. Unity main thread, allocation-free, `false` without Vanilla's mapping.

`UnitHudSpriteColours.TryLease(ownerGuid, playerId, out reason)` draws Vanilla's troop and
recruitment icons, troop portraits and control groups in another player's colour, for example
for a spectated or input-controlled player; `Release(ownerGuid)` ends it. Contracts: [lease](../src/Presentation/UnitHud/UnitHudSpriteColours.cs),
[colour lookup](../src/Players/PlayerColours.cs); usage and limits in the
[guide](THIRD_PARTY_GUIDE.md#unit-hud-sprites-in-another-players-colour).

## Lord skins

Requires APIShared 0.36.0 or later. `LordSkins.TryGetForPlayer` reads the appearance
of the player's living, registered Lord on the Unity main thread.
`LordSkins.TryGetFromMaterial` classifies a captured unit material on any thread.
See the [contract](../src/Players/LordSkins.cs) and the
[integration guide](THIRD_PARTY_GUIDE.md#identifying-a-lord-skin).

## Stable horse slots

[StableHorseAccess](../src/Buildings/StableHorseAccess.cs) counts free horses, returns
ordered candidates and checks reservations, release, transfer, consumption and
same-operation rollback. See [the stable horse integration contract](THIRD_PARTY_GUIDE.md#stable-horse-slots).

## Checked building access and zero-based indices

`BuildingAccess.TryGetById` resolves one-based building IDs using the current or an
already captured Script Extender manager. It rejects invalid IDs before lookup,
returns a null pointer on every failure, and reports `BuildingLookupFailure`
without logging. Identity, owner, life state and the game-thread contract remain
with the caller. `IndexBounds.IsValidIndex(index, length)` is a pure zero-based
range check; index 0 is valid when length is positive. It does not convert game IDs
or replace specialized storage bounds. See [checked access usage](THIRD_PARTY_GUIDE.md#checked-entity-access-and-index-bounds).

## Player views and control

`PlayerPerspectiveAPI` selects original-spectator views (`TrySetSpectatorView`) and identity-preserving
views for eliminated participants (`TrySetEliminatedPlayerView`, 0.24.0 or later), and lets an original
spectator control one chosen player with Vanilla input (`TryRegisterSpectatorControl`,
`TrySetSpectatorControl`, 0.24.0 or later). `ObserverCommandExceptions` (0.25.0 or later) lets mods allow
single local commands that an enforcing mod would veto for an observer. See
[player views and control](PLAYER_CONTROL.md).

## Direct helpers and advanced integration

`LocalSelectionAPI`, `MarkedUnitSelectionAPI` and `PlayerPerspectiveAPI` provide selection/perspective access independent of a custom command engine. `PlayerPerspectiveAPI.SubscribeChanges(ownerGuid, registrationId, callback)` reports immutable confirmed transitions (`Selected`, `Cleared`, `Uncertain`) with previous/current IDs and a monotonic sequence. Duplicate selections are silent. Notifications are queued in transition order and callbacks run outside the transition lock with per-observer exception isolation; UI dispatch belongs to the subscriber. Subscribe first, then read the initial snapshot: there is no implicit replay. Clear/uncertain notifications carry `-1` as the new override, not as a native player ID. Disposing stops future captures; already queued notifications may still arrive. `UnitAccess` validates unit lookup/liveness; its unsafe pointer views are immediate-use advanced contracts and must not outlive their valid game state. `GatehouseDrawbridgeCoupling` is a pure spatial helper: callers supply validated bounds and live identity predicates; it grants no ownership or access permission.

`AssassinPathAPI`, `AssassinAttackControlAPI`, `EnemyGatePathPolicyBridge`, `EnemyBridgeDiagnosticBridge` and `TemporaryGateRouteAcceptanceBridge` expose specialized path integration/diagnostics. They are not a general-purpose movement-command API. Use their documented immediate context and ownership contracts; do not retain transient native contexts. The owner of the movement path-builder detour opens the single-unit route output frame with `AssassinPathAPI.BeginRouteOutput` (complete, then leave in finally) and the owner of the topology hook reports it once with `EnemyBridgeDiagnosticBridge.PublishTopologyOwner`. `SavegameModSettings` supplies typed save/trail settings integration. `LobbyPreparationOverride` is advanced shared lobby-preparation integration, not an alternative general lifecycle service.

Scanners, memory writers and concrete services are not supported public extension points. Native addresses are public only as coordination data in the [native-site registry](NATIVE_SITES.md) and as the audited layout of an explicitly requested backend (`GateRoutingNativeLayout` for the gate-routing provider, see [gate routing](GATE_ROUTING.md#advanced-native-provider)). The registry records and reports who uses which span of CrusaderDE.dll and installs, scans or writes nothing itself. It supplements shared services for hooks APIShared does not cover yet; a point that several mods need belongs in a shared service. Command dispatch and formation implementations live in the consuming mods. Prefer Script Extender APIs directly for ordinary unit commands, pathing data, messages and events already supplied there.

`SavegameModSettings` prepares save settings before initialization and coordinates
authenticated multiplayer load readiness using the existing settings transports.
APIShared also owns the load dialog checkbox and remembers its last explicit local
choice across saves and process restarts (initially off). Without a usable checkbox,
automatic loads use current supported settings, subject to saved mission/creator rules.
[`SaveLoadDialogEvents`](../src/Savegames/SaveLoadDialogEvents.cs) coordinates ordered,
owner-bound dialog gates and preparation. Preparations can reject the current attempt
with a player-facing reason. See [dialog integration](MOD_SETTINGS.md#loadsave-requester-integration).
`APIShared.Savegames.MultiplayerSavePreparation` exposes immutable, owner-observed
progress of the existing multiplayer load attempt. Typed
`APIShared.Lobby.LobbyLaunchGuards.TryRegisterReadiness` callbacks distinguish pending
requirements from invalid attempts; the coordinator alone releases a checked load.
See [prepared-save lifetime and admission](SAVE_DATA.md#prepared-multiplayer-save-lifetime).
`APIShared.Lobby.LobbyActionEvents` observes local lobby commands, including actual
Ready-to-Unready transitions, without a competing hook or another invocation.
Solo multiplayer needs only local readiness; Coop detection remains in the central
mission mode service. See [settings integration](MOD_SETTINGS.md#external-settings-and-application-backends)
and the adjacent save-restoration notes for personal-storage and timeout behavior.
Save readiness uses protocol 2. The host also compares every player's stored copy
of declared simulation-relevant save records. See [multiplayer record comparison](SAVE_DATA.md#multiplayer-record-comparison).
New-map starts use a separate readiness channel with protocol 4. The comparison
uses the actual AI count and includes Trail details only for active Coop Trails.
The host proposal carries per-category digests, and authenticated peers can report
a mismatch while waiting for synchronization. An observation never authorizes a
start. All players need a build that supports the same map readiness protocol.

`APIShared.ModSettings.ToolTipPresentation` exposes common tooltip sizes for external XAML without source links. Resolution-sensitive properties must be read on the Unity thread. `SharedToolTipSizing.Enabled` explicitly applies these values whenever an owned popup opens; see [sizing ownership](THIRD_PARTY_GUIDE.md#shared-render-and-pause-menu-presentation).

Apply `[APIShared.ModSettings.ExcludeFromSavegameModSettings]` to a plugin class
when it owns a separate persistence protocol or its settings are not mission data.
The inherited attribute excludes that plugin's lobby settings from automatic
savegame capture and restoration. It does not disable presets. Participation does
not depend on a particular plugin GUID or another mod's opt-out field.

Optional consumers requiring APIShared 0.7.1 or newer may call `SavegameModSettings.ExcludePluginFromAutomaticSettings(typeof(MyPlugin))` after dependency validation and before settings registration, instead of applying the exclusion attribute to their independent bootstrap type. This thread-safe registration is idempotent, applies to derived types and lasts until process exit. The exclusion applies only to the registered type and its derived types.

Settings view models show no mod-policy notice by default. Before registration,
call `System_ConfigureDirectLaunchNotice(() => localizedText)` when your mod needs
an explanation for direct campaign/Trail launches. APIShared determines the existing
menu/mission visibility; your mod supplies the message. The provider runs on the UI
reader's thread, is retained by the view model and may update its localized text.
Exceptions or empty results preserve its last successful message. Pass `null` to
disable the notice and clear its cached text.

The seven-argument `LobbyModSettingsPresetRegistration.Register` overload accepts
`enableScrollDiagnostics` explicitly. Existing overloads leave this off. Diagnostics
use the caller's logger and mod name; the horizontal-scroll guard itself applies to
all registered pages independently of diagnostics. It is implemented in the
ModSettings UI area alongside the settings search integration.

## Additional weighted route events

`APIShared.Pathfinding.RouteSearchEvents.TryRegister(ownerGuid, registrationId,
pre, post, out reason)` observes participating mods' additional weighted searches.
The current publisher is the Pathfinding mod's command runtime, including its route
core. This is a targeted extension point, not a replacement for Script Extender's
unit-order Pre/Post events. Cached route reuse and topological reachability queries
do not publish a new weighted-search event.

Pre exposes immutable publisher, player, endpoints and traversal permissions.
Positive `GroundEdgeCost` and `MoatEdgeCost` change route preference within
`MaximumEdgeCost`; they do not change native speed, permissions or publication
validation. Actual cadence and improvement limits remain authoritative.
`SkipOriginalFunction` skips this additional calculation, preserving the caller's
existing fallback. It does not cancel the game order. As with Extender's mutable
skip flag, a later valid Pre callback may change an earlier callback's decision.
Use identical deterministic policies on all multiplayer peers.

Registration is available without native readiness. Callbacks run synchronously on
the search caller's thread, outside the registration lock, in ordinal owner/ID order.
The registry retains them for the process lifetime; no replay or unsubscription is
provided. Registrations added during an operation join the next operation.
Throwing or invalid Pre contributions roll back that callback's entire contribution;
other callbacks continue. Pre arguments expire after notification. Post reports
the immutable effective costs and result, including ordinary failed calculations.
Skipped searches and publisher exceptions have no Post; Post cannot cancel an
already executed calculation. Callback errors are isolated and counted in
`CallbackFailures`. Do not issue commands or mutate game state inside callbacks;
nested preference calculations during notifications are skipped without recursion.
See the [public example](../examples/ThirdPartyMod/RouteSearchExample.cs).

A mod that runs its own additional preference search publishes it with
`RouteSearchEvents.BeginSearch(new RouteSearchContext(...), groundCost, moatCost)`
immediately before the calculation. A null result means no observer is registered
(`HasObservers` tells the same in advance); then calculate with the own costs.
Otherwise use the frozen `operation.Pre` costs, skip the calculation when
`SkipOriginalFunction` is set, and call `operation.Complete(...)` once after an
executed calculation, also after an ordinary failure. Initial costs lie in
`1..MaximumEdgeCost`; the context validates its publisher GUID and bounds.

## Route tile rules

Which pathfinding contract fits which rule (tiles, replanning, moat costs, gates, wall climbing):
[Pathfinding rules for mods](PATHFINDING_RULES.md).

`APIShared.Pathfinding.RouteTileRules.TryRegister(ownerGuid, registrationId, out rules, out reason)`
gives a mod one rule set for route engines. `rules.Set(x, y, effect, penalty, players)` marks a
tile `Forbidden` (engines do not route into it; a unit standing on it may leave) or `Penalty`
(entering costs 1..255 extra ground steps of the searching unit); `Clear` and `ClearAll` remove
effects. Over all sets, Forbidden for a player wins, otherwise the largest penalty applies.

Rules are passive: registration installs no hook, scans nothing and changes nothing without an
engine that reads them. They only restrict or penalize engine routes; they never permit a
transition the game forbids, never change unit speed and do not affect Vanilla's own searches or
commands. Call everything on the simulation thread and derive rule data from deterministic game
state; keep multiplayer peers on identical rule mods and settings.

Rules that appear after a move was planned (fire on a route already walked) can carry a
`RouteReplanPolicy` on their set (`rules.ReplanPolicy = new RouteReplanPolicy(trigger, percent,
minimumSteps, waitTicks)`). Supporting engines then re-plan a unit that comes within `trigger`
steps of such a tile, adopt the new route when it is at most `percent` (or `minimumSteps`) longer,
and otherwise stop the unit until a clear route exists or `waitTicks` pass; the unit keeps its
order and target. `RouteTileRules.GetReplanPolicy` and `HasReplanRules` are the engine side.

Engines read `GetEffect(x, y, player, out penalty)` and follow changes with
`ReadChanges(ref cursor, buffer)` (tiles packed as `y * MapSize + x`). A result of -1 means changes
were lost (more than `JournalCapacity` behind or a too small buffer): re-read all rules and continue
from `Version`. `HasRules` lets engines skip the lookup while no set holds an effect. The current
engine is the Pathfinding mod's route core; see `RouteEngineInfo` at runtime.

## Failure and registration rules

`NativeApiState.Ready` means the global API is published. Capability diagnostics may still report `Pending`, `UnsupportedBuild`, `PatternMissing`, `Ambiguous`, `ValidationFailed`, `Conflict` or `Faulted`. `WhenReady` callbacks run once initialization ends, also after failures: each native initialization step is isolated, a failing step leaves its capability `Faulted` with the reason, and a failed native publication makes the state `Unavailable` (see `ApiShared.WhenReady`). Capability acquisitions and diagnostic-bearing registrations report reasons; boolean queries may instead return false as documented. `ConflictOwnerGuid` identifies an owner where applicable. Native hash fields may be empty for managed services or before native initialization.

Registration IDs are unique within an owner and service; stable IDs identify contributors, while ordering follows each service contract. Registrations do not imply replacement or unsubscription. Callback exceptions are isolated where the service explicitly documents that contract; native Vanilla exceptions retain the original propagation rules. No API-wide promise of Unity-thread dispatch exists. Use logical activation to suspend supported presentation features; never dispose a published process-wide hook.

## Customized launch evidence

Mods that own customized trail launches register a snapshot callback through
`CustomizedLaunchOrigins.Register(ownerGuid, capture)` during startup, before the
first mission load. Ordinary consumers need no registration. There is one provider
per exact owner GUID, retained for the process lifetime. Re-registering the same
delegate is harmless; replacing it throws. Providers run synchronously on the
mission capture thread outside the registry lock and should return coherent,
read-only evidence. Providers added during capture participate in the next capture.
No replay, implicit dispatch or disposal is involved. Callback failures, invalid
trail evidence, multiple active providers and evidence that does not fit the start
the game reports are rejected as a whole: the launch is then classified from the
game's own data alone, which is the same on every multiplayer peer, and the decision
is logged as `GAME_MODE_ORIGIN_REJECTED`. No mod is locked and no snapshot is left
conflicting. Registration order never chooses a winning active provider. Return `None` while
inactive; set `SupportsBuiltInOrigins` only if your mod tracks built-in trails too.
The contract uses existing game trail families and ID ranges; it supplies evidence,
not another mod's permission policy. See the optional
[customized launch example](../examples/ThirdPartyMod/CustomizedLaunchExample.cs).

Provider evidence classifies new launches only. A restored save takes its mode and
Customize state from the record APIShared wrote into that save; provider state at
that moment still describes the previous mission and is not consulted. A restart
treats its ready source session as that record. Native data overrides the record
only when it names a definite other mode, and then without Customize. Clear a
pending origin whenever the launch it announced does not start, otherwise the next
plain start inherits it.

## Managed actions and HUD interception

[GameActionEvents](../src/Units/Commands/GameActionEvents.cs) coordinates the exact
`EngineInterface.GameAction(GameActionCommand, int, int, int)` overload. The
KeyFunctions overload, direct native callers, network execution and actual unit
creation are outside this publisher. One hook preserves the installed MonoMod /
Script Extender chain. Register once on the Unity startup thread with owner GUID,
owner-local ID, optional Pre/Post and optional Accepted. Callback lifetimes are the
process lifetime; activate through your own logical settings, never hook teardown.

Pre can change the three payloads or set `SkipOriginalFunction`. Command is fixed;
payload meanings depend on it. Successful vetoes are sticky. A failing Pre rolls
back its payload/veto changes and discards its private State. Ascending order then
ordinal owner GUID/ID defines notification order. Registrations during notification
start on the next invocation. Accepted sees frozen final inputs after all Pre
callbacks, only for an unvetoed call, immediately before the original. It supports
preparations such as recruitment tickets and pre-Stop cancellation without applying
them to a later-vetoed command. Acceptance does not promise native success. Post
runs on normal original return and on veto (result zero), but not on an original
exception. Its final payload and owner-private State support reservation accounting.
Zero is not a negative recruitment acknowledgement; native creation occurs later.

[RecruitmentRequestPolicy](../src/Units/Recruitment/RecruitmentRequestPolicy.cs)
provides pure ceiling/reservation arithmetic. For MakeTroop, the first payload is
the amount and the second is the Vanilla unit type. An untouched Ctrl ceiling of
1000 can use a consumer's Vanilla preview. Explicitly assigning an amount marks it
concrete, including assigning 1000 itself. Reservations must use final Post values
and retain the consumer's observed-unit reconciliation.

[PresentationEvents](../src/Presentation/Events/PresentationEvents.cs) owns named
GUI-check, building-rollover, recruitment/troop-panel hover, siege-ammo, market
button and shared extended-features sites. The original operations are `GuiChecks`, `BuildingRollover`,
`RecruitmentEnter`, `RecruitmentLeave`, `TroopPanelEnter`, `TroopPanelLeave` and
`RechargeSiegeAmmo`. Appended operations are `MarketSelectGoods`,
`MarketCycleGoods`, `MarketBuySell`, `MarketChangeTradeType` and
`ExtendedFeaturesAction`; see the [method and parameter contracts](THIRD_PARTY_GUIDE.md#market-ui-actions).
`TryRegisterViewInputGuard` applies a policy before both Pre and the final managed
call or replacement. A nested view call still checks its input before dispatch.
GUI checks also run while paused. Pre can replace a button parameter or veto
the complete managed call. Post reports normal completion, veto or original
exception; the original exception is rethrown after callbacks. Use
`OriginalCompleted` before augmenting Vanilla writes and State for cleanup even when
it is false. Keep references invocation-local; panels are replaced across maps.
These are presentation callbacks on their actual caller thread, not native events
or simulation clocks. Exceptions isolate registrations and are counted; repeated
errors are logged at exponentially spaced counts. Nested operations from a callback
run their originals without recursive notifications. Do not issue nested GameAction
commands. Native effects sent directly by an explicit replacement UI action remain
the consumer's deterministic multiplayer responsibility.

Presentation Pre may assign a replacement action. It runs once with the final
parameter only after all Pre callbacks; any veto suppresses it as well as Vanilla.
Post exposes WasReplaced and CompletionException, and OriginalCompleted remains
false for replacements. This lets another mod cancel a replacement button action
before native packets or other effects are issued.

[RecruitmentMaterialUi](../src/Units/Recruitment/RecruitmentMaterialUi.cs) coordinates
the complete validated European weapon-stock HUD IL patch. Predicates combine by OR;
true bypasses only fixed stock presentation, preserving other button gates. It does
not remove native material costs or establish affordability. Predicate exceptions
mean false. The installed original IL must match all 26 sites or registration fails.
No source links or private bridge are required by consumers. See the compiled
[interception example](../examples/ThirdPartyMod/InterceptionExample.cs).

[RecruitmentAvailability](../src/Units/Recruitment/RecruitmentAvailability.cs) owns one
GUI-check Post pass for all recruit-button restrictions (limits, extra costs). It runs
only while Vanilla's recruitment in-building modes are active, because only then does
Vanilla rewrite every recruit button's `IsEnabled` earlier in the same check. Each pass
reads the local player, hovered type and requested amount once into a
`RecruitmentAvailabilityContext`; `Sequence` identifies the check so predicates can reuse
derived values across buttons. Buttons that are already disabled are never re-enabled
and not queried. Active predicates combine by OR in owner/ID order and must be side-effect
free; work with side effects belongs in the consumer's own GUI-check registration, whose
order decides whether it runs before (negative order) or after this pass.

[TroopActionHud](../src/Presentation/TroopActions/TroopActionHud.cs) is the single owner of
`HUD_Troops.SetuptroopActionsUI`. After Vanilla's setup it runs every registered
visibility refresher in owner/ID order and then lays out all `SerpTroopAction_` hosts once
(two free slots, priority order, duplicates hidden). `Reflow` lays out a panel after a
consumer changed `WantsVisibility` outside that setup; `RefreshCurrentPanel` repeats
refreshers and layout, for example after a map start. A registration on an already
built panel (direct editor launch) refreshes it immediately. Older mod builds that still
install their own setup hook keep working, because every implementation applies the same
host convention.

The additive typed registration and its paging behavior are described under
[Vanilla troop-action slots and pages](#vanilla-troop-action-slots-and-pages).

## Shared paint sites

Not in packages up to 0.9.1; check the package you require. [PaintEvents](../src/Presentation/Paint/PaintEvents.cs)
owns one hook per managed draw method: `SpriteMapping.SetBodySprite`,
`setGenericBuildingTileGraphic` and `getChevronImage`, `gameTile.setTileColour` and the
`GameMap.addUpdatePixie`/`Fly`/`Org`/`BuildingAnim`/`WallFillin` draw-list updates. A site is hooked
at its first successful registration. Callbacks run after the game's method and the hooks
installed beneath the broker, by ascending order, ordinal owner GUID and ID, and receive a
paint value by reference. A registration that replaces the drawn result claims it first;
the first claim wins and `ClaimOver` layers over a named owner. Sprite-file filters keep
unrelated paints at one table lookup. Nested body paints report the enclosing tracked layer
update. Installation refuses a changed signature or an entry redirected outside MonoMod; the
registration then returns false and consumers keep their own hook. Painting is local
presentation. See [Shared paint sites](PAINT.md) for per-site composition, limitations and
measurements, and the [example](../examples/ThirdPartyMod/PaintExample.cs).

## Lord graphic variants

Not in packages up to 0.79.2; check the package you require. [LordGraphicVariants](../src/Presentation/LordVariants/LordGraphicVariants.cs)
draws replacement building, wall, ground, animation and unit sprites per lord through the shared
[paint sites](PAINT.md). Register package folders (`package.json` plus one atlas folder per
graphics group) or code-built `LordVariantPackage` objects on the Unity main thread. Each package
selects players by custom lord, AI lord, graphics type, culture or all AI. The first
eligible frame wins by selector stage, then package priority, owner GUID and package name.
World queries resolve tile ownership and can find nearby buildings on demand. A code
package can look up a prepared owner for an unoccupied background tile or select by tile facts. Team-colour
files, including many building animations, need a team-colour mask. Confirmed Script Extender overrides can be replaced only by opted-in packages.
The service respects existing paint claims and leaves simulation state untouched.
See [Lord graphic variants](LORD_GRAPHIC_VARIANTS.md) for the package format and
[example](../examples/ThirdPartyMod/LordGraphicVariantExample.cs).

## Native market price queries

For final reserves and transaction quantities use
[AiMarketSellPolicies](AI_MARKET_SELL.md), including native stock safety and optional
ordered adjusters. This separate owner does not change the price-query contract.

[MarketPriceEvents](../src/Economy/MarketPriceEvents.cs) owns the two native market
price queries on the audited image. Pre can supply `ReplacementTotal` and veto the
helper; Post observes the final total and registration-private state. A veto without
a replacement returns zero. Other Pre callbacks may intentionally compose a prior
replacement; no participant can clear a veto. Callback failures roll back that
participant's replacement/veto and do not escape into native callers.
The native player/goods/amount arguments remain unchanged and unvalidated. Consumers
must validate them before indexing tables. These queries cover AI affordability,
trade execution and ally-transfer valuation; they are not general market transaction
or player-trade events. Replacement policies must be consistent across those callers
and multiplayer peers. `CalculateTradeTotal` preserves signed division before
unchecked multiplication. Registration requires LibraryLoaded initialization and
fails closed on unknown native images or already occupied entries. Both permanent
hooks use only the installed NativeX64 Indirect backend, with ten displaced bytes,
validated pointer slots, entry points and trampoline continuation. Foreign consumers
should subscribe here rather than detour CEB10/CEB90 independently.

## Exact troop identities

`ModApiClient.UnitIdentities` registers owner-local variants on existing native
carriers and marks exact slot/UInt32 GlobalId instances, including native-confirmed
pending peasants. Live simulation reads, immutable presentation/member snapshots,
world retirement, one versioned save record and host recovery during native
multiplayer resync are shared. See
[identity ownership, authority and persistence](UNIT_IDENTITIES.md).
`UnitVariantRegistration.MarkAfter` checks save capacity before running a
[consumer-owned acquisition](UNIT_IDENTITIES.md#check-identity-capacity-before-a-purchase).
`UnitCatalog` lets other mods name these troops by key and read any owner's marks
([naming another mod's troops](UNIT_IDENTITIES.md#naming-another-mods-troops)).
`UnitVariantRegistration.TrySetValues` gives a variant its own values (projectile damage, speed,
range, pathfinding, voice, AI recruitment building and price); the
[guide to own troops and barracks](CUSTOM_TROOPS.md) puts these pieces together.

## Native gold and virtual goods

`ModApiClient.GoodsWallet` exchanges a validated native-gold balance and prepared
owner-bound virtual stock under the engine/inventory monitors. Exact replay intent,
world generations and schema-1/schema-2 compatibility are documented in the
[wallet guide](GOODS_WALLET.md).

## Unit settlement events

Not in packages up to 0.9.1; check the package you require. [UnitSettledEvents](../src/Units/Settled/UnitSettledEvents.cs)
reports each unit that Script Extender saw being created (`OnUnitCreate` Post) or
changing type (`OnUnitTransition`: mercenary post and European barracks recruitment,
worker assignment, disband) once the native work has finished: the slot is alive,
has a GlobalId, kept its owner and identity, and a transition has changed its type.
Recruitment reuses the peasant's slot and changes its type many ticks after the
purchase event, so that event alone is too early for per-unit writes.

`UnitSettledNotification` values arrive on the SE simulation-tick thread in trigger
order; each unit reaches registrations by ascending order, ordinal owner GUID and ID.
The first registration subscribes to SE. Nothing is replayed and existing units are
not rescanned after a save load. Units that die, change owner or identity, or wait
more than 3000 ticks are dropped and counted. Callbacks are exception-isolated and
may change the settled unit's simulation state deterministically. The declaration
holds the exact rules; see the [integration guide](THIRD_PARTY_GUIDE.md#reacting-to-created-and-recruited-units)
and the [example](../examples/ThirdPartyMod/UnitSettledExample.cs).

## Versioned save data

`APIShared.Savegames.VersionedSaveData.TryRegister` stores one record per mod in saves through
Script Extender `ModSaveDataAPI`. A record carries an explicit version; consumer-owned
migration steps upgrade older records, entries the current version does not know are written
back unchanged, and too-new, unrecognized or unmigratable data is kept byte for byte. The load
callback runs once per archive load with a documented status, including `NoRecord`. Records
declared `SimulationRelevant` are compared across players before a multiplayer save loads.
`VersionedSaveWriter.UseVersion` selects a compatible envelope version and reader floor
for one capture. Usage, the record-version migration policy, the comparison boundary, limits and
implementation are in [Save data](SAVE_DATA.md).
`VersionedSaveData.GetAtomicWriteBinding(PreCaptureSaveRoute, out reason)` inspects one
route without starting a save. It distinguishes an owned framework binding from a
conditional optional SE provider; see [required atomic records](SAVE_DATA.md#required-atomic-simulation-records)
for the binding-only contract and unchanged failure behavior.
The readonly `VersionedSaveLoad.MissionSessionId` associates synchronous archive
callbacks with queued lifecycle notifications; see the [association contract](SAVE_DATA.md#associating-archive-callbacks-with-a-mission-attempt).
The registry's internal [tracked-origin and enrolled-capture protocol](SAVE_DATA.md#tracked-origins-and-enrolled-captures)
binds existing records to frozen bytes and original markers without adding a
public enrollment or legacy-storage migration API. The existing protected writer
retains [explicit cleanup/commit outcomes](SAVE_DATA.md#critical-save-cleanup-outcomes).
The [internal managed Trail metadata](SAVE_DATA.md#internal-managed-trail-producer-metadata)
has a separate binding and supplies no public pre-capture or enrollment API.

## Steam app access

`ApiShared.ForMod(guid).Steam.GetAppAccess(appId)` reads the current local
Steam user's access to a related app on the Unity main thread. It distinguishes
available access, no access and an unavailable Steam session. See
[Steam game dependencies](THIRD_PARTY_GUIDE.md#steam-game-dependencies) for
the C# example and the asset manifest that delegates startup registration to APIShared.

## Workshop inventory

`APIShared.Workshop.WorkshopInventory` exposes the schema-1 file inventory.
The permanent staging callback cleans only previous APIShared releases; foreign
map packages remain Extender-owned. See [inventory and cleanup](WORKSHOP.md#workshop-package-cleanup).

## Workshop publishing and loose packages

`ApiShared.ForMod(guid).Workshop` provides package validation, subscription and
owned-item queries, upload preparation, installation plans and explicit application.
Steam entry points require initialized Steamworks on Unity. Planning does not
change installed files; application requires consent, stages a verified copy and
returns `AwaitingRestart`: APIShared's preloader swaps the plugin folders at the next
game start, and the game is no longer closed. Signatures are unchanged; see the
[compatibility note](WORKSHOP.md#workshop-publishing-and-loose-packages), the
[keep list](WORKSHOP.md#keep-list-apishared-keeptxt) for player files and
[Workshop contracts and workflows](WORKSHOP.md).

See [Linux deployment](WORKSHOP.md#linux-paths-and-first-install-repair) for path
configuration, the separate first-install repair and platform acceptance limits.

## Situational audio

Requires APIShared **0.8.0** or newer. `APIShared.Audio.SoundEvents` provides owner-bound
Pre/Post registrations for the audited GameMap playback path. Rules can compose
volume factors, replace a Vanilla effect or preloaded clip, set panorama and
suppress a request. Context exposes source/type evidence where safely attributed;
Post reports submission or suppression, not audibility.
See [public audio contracts](AUDIO.md#public-audio-contracts).

### Preloaded custom clips

`SoundClips` loads owner resources and map archives or imports borrowed Extender
clip references. `SoundClipHandle` is distinct from an effect ID; preload before
using `TryReplaceClip`. See [clip contracts](AUDIO.md#preloaded-custom-clips).

### Unit voices

The development unit-voice API is separate from SFX: `UnitVoiceEvents` publishes
Unity Pre/Post for attributed troop/civilian speech, recruitment and special
actions. `UnitVoiceCatalog`, `UnitVoiceSelection` and `UnitVoiceResources` provide
discovery, source/player/situation filters and prepared private mod/map voices,
including process-scoped owned-memory PCM16 preparation without a resource index.
Rules compose request gain or suppress presentation. Emission identity and
playback-time locale/mission evidence remain distinct; `UnitVoiceSource.UnitId` names
the speaking unit only where the source proves it. `UnitVoiceBanks` and
`UnitVariantValues.VoiceBank` give troop variants their own voices.
See [unit-voice contracts and limits](AUDIO.md#unit-voices) and the
[compiled example](../examples/ThirdPartyMod/UnitVoiceExample.cs).

### Native source events

Not in packages up to 0.9.1; check the package you require. `APIShared.Audio.SoundSourceEvents`
publishes attributed calls of the positional wrappers Audio already owns before the native
record is appended: the 91 soldier catalog sources and melee kill cues. `SoundSourceArgs`
carries the acting unit's game ID, GlobalId and type, the killed victim for kill cues, and
`TryReplaceSound`. Use it for exact-unit cue changes instead of detouring 0x2960.
See [native source events](AUDIO.md#native-source-events).

### Pain playback

Select `SoundSituation.MeleePain` to observe ordinary nonfatal melee vocals
before the Unity playback call. Availability depends on validation of the
original native producer. The normal playback veto supports a consumer's
volume or rate policy without changing simulation or adding a hook.
See [the playback contract](AUDIO.md#melee-pain-playback).

`SoundSituation.ProjectilePain` selects ordinary projectile vocals from a
verified living victim. It preserves fatal reactions and has its own
[availability and attribution contract](AUDIO.md#projectile-pain-playback).

### Audio source selections

Not in packages up to 0.9.2; check the package you require. `SoundSourceSelection.TryCreate`
selects catalog sources by `SourceKey` or `SoundSituation`; additional `TryRegister` overloads of
`SoundEvents` and `SoundSourceEvents` take it. Native attribution then runs only for sources some
enabled registration selects; the existing overloads select every source.
See [source selections](AUDIO.md#source-selections).

### Consumer-defined audio policies

Filters, evidence thresholds, repeat limits, quiet modes, regional gain, alternate
cues and live profiles remain consumer-owned. See [policy recipes](AUDIO.md#consumer-filters-repeat-limits-and-other-sound-policies)
and the [compiled example](../examples/ThirdPartyMod/SoundExample.cs).

### Audio runtime demand

Inactive registrations do not create audio demand. Permanent hooks remain rooted; with no active
registration the native bridges test a demand byte and run the original without managed code;
managed dormant playback avoids context allocation and native attribution skips
UnitAccess. With demand, a native return-address filter admits only the sources selected by
enabled registrations. See [implementation and measurements](AUDIO.md#audio-demand-and-dispatch-cost).

## In-game tooltip extensions

`TooltipPresentation` registers owner-bound literal strings or immutable text/image
lines at semantic positions. Existing Vanilla controls and bindings remain intact;
empty contributions reserve no space. Providers retain all gameplay and cost logic.
Targets, positions, threading, lifetime, failure isolation and migration are documented
in the [tooltip guide](TOOLTIPS.md).

## Building tooltip contributions

[`BuildingTooltipPresentation`](../src/Presentation/BuildingTooltip/BuildingTooltipPresentation.cs)
is the compatible plain-text adapter to `TooltipPresentation`. It adds immutable
plain-text lines above the existing costs in both Vanilla building
tooltip variants. Registration is owner-bound, ordered and process-lived; providers
run on Unity's main thread after the existing presentation publishers. Empty lines
hide without reserving layout space; provider failures are isolated. Existing
Vanilla costs, repair extras and backgrounds are preserved. See the
[integration guide](THIRD_PARTY_GUIDE.md#building-tooltip-text) and
[standalone example](../examples/ThirdPartyMod/BuildingTooltipExample.cs).

## Gate routing extensions

`GateAccessRules` supplies passive, ordered access contributions. The explicitly requested
`GateRoutingNativeHooks` backend coordinates the permanent native routing adapters.
See [gate routing contracts](GATE_ROUTING.md) for scope, ownership and limitations.

## Plague standing heights

Owner-bound [plague height policies](THIRD_PARTY_GUIDE.md#plague-standing-height-policies)
share four permanent native sites. Obtain `IPlagueHeightCapability` through
`ModApiClient.TryGetPlagueHeight`; no active owner means Vanilla. Consumers retain
their settings and multiplayer authorization. Existing projectile events are not duplicated.
`ModApiClient.TryGetPlagueHeightPolicy` reads the effective (unioned) policy as `PlagueHeightPolicy`,
for example to predict where clouds damage units (0.24.0 or later).

## Multiplayer map lookup and lobby system hints

`APIShared.Maps.MultiplayerMapLookup` is the single owner of the exact-name/CRC
multiplayer map lookup hook. Owner-bound providers can supply a verified local
`FileHeader` outside Vanilla catalogs; result observers receive the completed
query. No provider means Vanilla; different claimed header instances fail closed.
See [integration and lifetime](THIRD_PARTY_GUIDE.md#multiplayer-map-lookup-and-lobby-system-hints).

`APIShared.Maps.MapLoadPolicy` accepts one optional provider for ordinary local Skirmish
and steam multiplayer matches. A provider can allow the original filename, supply a
short native filename, or reject a local path with a message. The original path and
lobby identity remain authoritative. Register on the Unity thread after APIShared's
`LibraryLoaded` initialization. APIShared uses the original name without a provider.

`APIShared.Lobby.LobbyChatPresentation` registers owner-bound predicates that classify
received lobby text as a system hint. It preserves the original renderer and never
sends packets, changes text or authorizes gameplay. Registrations are process-lived.

`APIShared.Lobby.LobbyLaunchStatus` collects owner-bound launch status providers and
announces deduplicated "please wait", "start blocked" and "ready" lobby messages, so
players learn why Start is unavailable. The host is the only sender of automatic
announcements; lobby members show their own entries locally unless an entry is marked
`LobbyLaunchStatusScope.Lobby`. Consumers keep their checks and enforcement.
`LobbyLaunchStatus.TryShowLocalSystemMessage(lobbyId, text)` also supports an
informational line for the local player in the active Steam lobby. See the
[lobby chat guide](THIRD_PARTY_GUIDE.md#local-lobby-system-messages).

## Lord statistic columns

[`APIShared.Statistics.LordStatistics`](../src/Statistics/LordStatistics.cs) is a renderer-independent,
process-lived catalog of third-party numeric columns. It performs no game reads or polling.
The [contracts](../src/Statistics/LordStatisticColumns.cs) include immutable authorized-player requests,
per-column visibility, optional sorting of hidden values, nullable decimal batches, logical activation,
localized metadata and numeric formatting.
See the [integration guide](THIRD_PARTY_GUIDE.md#lord-statistic-columns) and
[example provider](../examples/ThirdPartyMod/StatisticsExample.cs).

The opt-in [`SharedToolTipSizing`](../src/ModSettings/UI/SharedToolTipSizing.cs) also accepts
`ReferenceElement` and `ReferenceFontSize`: opened popups match the source HUD's pixel scale.
Consumers without a reference retain the established resolution presets.

## Lord message replacement

Requires APIShared 0.47.0 or later. `APIShared.Presentation.LordMessageEvents`
provides owner-bound Pre/Post presentation rules for actual Lord messages. Audio,
video and text can independently retain the original, reference a Vanilla Lord
message or use private mod media / consumer-localized text. `VanillaLordMessages`
resolves original message references without enqueueing a message or using gameplay RNG.
See the [contract and coverage](LORD_MESSAGES.md) and
[consumer example](../examples/ThirdPartyMod/LordMessageExample.cs).

`APIShared.Presentation.NotificationPresentations` requires APIShared 0.77.0
or later. It identifies one native
notification across Unity playback and the serialized simulation. It lets code
that acts on the HUD verify that it still owns the same notification. See
[notification identity](LORD_MESSAGES.md#notification-identity).

## Packaged Lord presentation

Requires APIShared 0.20.0 or later. `APIShared.Presentation.PackagedLordPresentation.TryRegister`
registers an owner-local presentation snapshot; `APIShared.Lords.LordMetadataDocument` preserves
complete lordmeta.json inputs, including unknown fields. Null metadata keeps the authored name
and uses the legacy title fallback at runtime without changing media policy. See the
[integration contract](THIRD_PARTY_GUIDE.md#packaged-lord-presentation).

## Enemy-unit building proximity and Peace Time

Requires APIShared 0.25.0 or later.

`APIShared.Buildings.EnemyProximityPolicies` combines ordered Override and Limit
contributions and authoritative vetoes on the existing Script Extender query.
`APIShared.Simulation.PeaceTimeState.TryGetActive(out bool)` reads the current
native mission state; it does not infer a timer from setup options. Neither service
adds default gameplay policy. See [contracts and examples](ENEMY_PROXIMITY.md).

## Mission-locked preset settings

Requires APIShared 0.25.0 or later. `PresetLobbyModSettingsViewModel.IsApplyingMissionSettingsSnapshot`
distinguishes mission/host restoration from local preset/reset actions. See
[integration](MOD_SETTINGS.md#locking-an-individual-setting-during-a-mission).

## Group moves of units from AI groups

`Commands.GroupMoveExclusion.TryClear(unitId, out wasMarked)` clears the AI's group-move exclusion
mark of one unit you are about to order, so a Vanilla group move does not silently skip a unit
taken from an AI group. Opt-in, simulation state, hash-bound. See the
[usage and multiplayer contract](THIRD_PARTY_GUIDE.md#ordering-units-taken-from-ai-groups).

## Script Extender fixes

APIShared corrects selected Script Extender defects without consumer registration, for example
save-only record persistence in synchronized saves and the classification of multiplayer
save/editor loads, and early Vanilla handshake preservation during prepared lobby
starts. Its internal managed producer can pin a queried normal/editor save's first
archive context; it exposes no public capture or native-write authority. See
[Script Extender fixes](SCRIPT_EXTENDER_FIXES.md#internal-early-save-context).

## Ally gifts and the goods dialog

`Economy.AllyTransfers` exposes synchronous bounded gifts, physical capacity observations, and optional per-request suppression of Vanilla gift chat messages. `AllyTransferEvents` observes the actual native transfer, including Vanilla Chores; managed GameAction completion does not acknowledge delivery. See [transfer contract](ALLY_TRANSFERS.md).

`Presentation.AllyGoodsPanelExtensions` coordinates sections below the visible goods frame or the legacy menu root, opt-in shared frame presentations with consumer-supplied decoration and metrics, compact footer controls with shared overflow, noninteractive per-ware icon markers and immutable selection contexts. Explicit layout roles preserve foreign controls; section registrations expose layout availability independently of gameplay authority. See [dialog extension contract](ALLY_GOODS_PANEL.md).

## Worker production bonus

`APIShared.Economy.WorkerProductionModifiers` composes exact human/AI output bases, signed fixed percentages and signed production percentages per fear level. Desired profiles support factors and fixed values, and prepared status exposes the resolved fear contribution for each level. Its process-held `WorkerProductionBonusOverrides` compatibility facade retains absolute fixed-percentage registration. APIShared owns zero-output completion, Ox transport, display and persisted credits. `APIShared.Lobby.LobbyLaunchGuards` supplies shared Ready/Start and prepared multiplayer-save admission. See the [worker production contract](WORKER_PRODUCTION_BONUS.md).

`APIShared.Economy.ProductionGoodsReceived` observes confirmed production deliveries into final player storage. It reports the effective good and actual received quantity, including output modifiers, with storage and carrier identities. Start goods, trades, refunds, ingredients and failed additions are excluded. See [production receipts](WORKER_PRODUCTION_BONUS.md#received-production-goods).

## Weapon workshop options

`APIShared.Economy.WeaponProduction` registers additional recipes for fletchers,
poleturners, blacksmiths, armourers and tanners. Each option pairs a native work
template with an existing weapon or armour good and can set an output base
amount, manufacturing duration and quantity of the workshop's native ingredient.
APIShared reserves the original recipes within the four choices per workshop type.
It supplies the building HUD, Shift selection, synchronized execution and saved
production state. `WithStoredOutput` binds an owner-matching registered Armory good
for offline/editor production, with atomic native cargo/custom-stock delivery and
verified joint save capture. `TryPrepareManufacturingAdoption` can attach exact-origin,
already-paid native-timed Armourer work to a legacy storage import; Ready and Carrying
need separate qualified adoption. See [the recipe contract and example](WEAPON_PRODUCTION.md)
and [paid manufacturing adoption](WEAPON_PRODUCTION.md#adopt-an-already-paid-legacy-manufacturing-charge).

`TryGetWorkerBatch` provides an immutable protected observation of an existing
additional-recipe worker's latched option, phase and exact worker/home identities;
see [workflow and lifetime limits](WEAPON_PRODUCTION.md#observe-a-workers-latched-batch).
`TryVerifyUnclaimedArmourerCarrier` certifies that a carrying actor in an admitted
offline/editor world has no eligible Armourer recipe or existing framework row.
See [external Armourer custody](WEAPON_PRODUCTION.md#verify-external-armourer-custody).

## Huntable prey

Requires APIShared 0.38.0 or later. `APIShared.Wildlife.HuntablePrey` registers additional unit types that Vanilla
Hunters may hunt, including types outside `eChimps`, and reads the current
catalog (`Current`, always with deer and goat). APIShared admits active types to
Vanilla's Hunter query and releases the Hunter's reservation for them without a
per-unit hook. Each mission freezes the catalog; multiplayer peers must agree on
its digest. `HunterTargetPolicies` admits or refuses query candidates with the
correct Hunter id; `HuntablePreyDefinition.WithBaseMeat` and `HunterMeatYieldEvents`
set the base meat per butchered animal, kept in saves. A type can also admit animals
of the Hunter's own player and remove its corpse when butchering starts. See
[the huntable-prey contract](HUNTING.md).

## Herds

Requires APIShared 0.38.0 or later. `APIShared.Wildlife.Herds` reads Vanilla's animal herds
(`TryGet`, `TryCopyMemberUnitIds`) and spawns new ones the way Vanilla does (`TrySpawn`, in a
simulation tick). `HerdRouteEvents` lets mods shorten or redirect a herd's route right after
Vanilla built it; `HerdFlightRules` keeps chosen deer and goat herds from fleeing from their
sector's threat counters, which `TryGetSectorThreats` reads. See [the herd contract](HERDS.md).

Requires APIShared 0.54.0 or later: `HuntablePreyDefinition.WithMinimumCorpseLifetime(ticks)` keeps
rabbit, camel and chicken corpses at least that many map ticks; the longest request of all active
registrations applies. It is frozen per mission with the catalog and part of the multiplayer digest.
See [corpse lifetime](HUNTING.md#corpse-lifetime).

## Chicken population

Requires APIShared 0.54.0 or later. `APIShared.Wildlife.ChickenPopulationModifiers` changes Vanilla's
chicken target per player with staged `ValueModifierContribution`s (0 to 1000). Providers run
deterministically on the simulation thread; spawning and removal stay Vanilla's. See
[the chicken contract](CHICKENS.md).

## Reachability and line of sight

Requires APIShared 0.54.0 or later. `APIShared.Pathfinding.PathReachability` asks Vanilla's
player-aware path connection layers whether a unit, tile or component can reach another; only
`Unreachable` is a reliable negative. See [reachability](PATHFINDING_RULES.md#asking-whether-a-place-is-reachable).

`APIShared.Sight.LineOfSight` runs Vanilla's own line-of-sight test between world points, units or
tile viewpoints and applies Vanilla's two visibility rules; it changes no state, runs on the simulation
thread and is bound to the audited native build. `SightBlockingBuildings` lets building types that
Vanilla exempts from sight checks (the Hunter's hut) block sight like ordinary buildings, by owner
rules. See [line of sight](LINE_OF_SIGHT.md).

## Building panels and per-building state

Requires APIShared 0.54.0 or later. `APIShared.Presentation.BuildingPanelSections` adds owner-bound
controls to Vanilla's building panels through one shared `HUD_Buildings` host and one open-building
detection. A factory creates the control per HUD instance; `ShowWhen`, `Opened`, `Updated` and
`Closed` run on Unity with an immutable `BuildingPanelContext`. See [building panels](BUILDING_PANELS.md).
Since 0.73.0 a mod that shows another player's building panel registers a presenter, so every
section works there too, and `APIShared.Buildings.BuildingActions` names a section's owner commands
so that presenters and other mods can run them for the owner (see
[presenters and building actions](BUILDING_PANELS.md#presenters-and-building-actions)).
`TryRegisterRecruitmentArea` replaces Vanilla's recruitment area for one building variant on a native
type, coexisting with other owners' variants by a fixed precedence; `TryGetRecruitmentAreaStatus`
explains the effective owner for settings presentation (see
[recruitment-area replacements](BUILDING_PANELS.md#recruitment-area-replacements)).
`PresentationOperation.BuildingPanelSetup` lets an existing panel owner observe the exact
ViewModel immediately after Vanilla configures it. See [observing native panel setup](BUILDING_PANELS.md#observing-native-panel-setup).

`APIShared.Buildings.BuildingStates` stores 1 to 12 small values per building identity (ID and
GlobalId). Owners change values through one tick-synchronous authenticated Chore validated on every
peer, including optional requests for all the sender's buildings of the selected type. Simulation
values are written only by the owning mod. Each table has its own versioned save
record and a fixed native layout readable by native code. See [building state](BUILDING_STATE.md).

`APIShared.Buildings.Variants.BuildingVariants` is the shared registry of building variants: which live
buildings are a mod's own kind of a native building, named by owner GUID and variant ID. It marks the
building of a player's accepted build order and the buildings of AI castle plan steps, which planners
select by the plan's fingerprint, keeps the first valid claim of competing mods, saves the marks in
games and editor maps (also those of mods that are not installed) and publishes an immutable view for
paint and panels. Consumer callbacks run outside its lock and see changes in order. See
[building variants](BUILDING_VARIANTS.md).

## Build-menu availability

Requires APIShared 0.54.0 or later. `APIShared.Buildings.BuildMenuAvailability` allows (respecting the
mission's mapper table) or vetoes build-menu mappers for the local player relative to Vanilla's
decision; a veto wins. It affects only the build menu and placement checks, not simulation, and rules
register before the first mission. See [build menu](BUILD_MENU.md).

## Typed construction costs

`APIShared.Buildings.ConstructionCostTarget` distinguishes structure/tooltip identifiers from
build-menu mappers and resolves their known cost aliases. `ConstructionCosts` provides checked
default/current snapshots, per-material global mutations and Unity-thread display quotes.
Native and managed table bounds are independent; decorations without a native row are never
indexed into either table. No existing SE cost method is patched. See
[typed cost access](THIRD_PARTY_GUIDE.md#typed-construction-costs).

Use `ConstructionCostModifiers` for [registered fixed base costs](THIRD_PARTY_GUIDE.md#registered-construction-base-costs), with ordered contributions and ownership-aware restoration.

Use [`AiBuildingAccessExemptions`](THIRD_PARTY_GUIDE.md#ai-building-access-exemptions)
to contribute standalone building types that AI lords may build and keep without access from their keep.

Human-only extras, saved payments and exact refunds: [HumanConstructionCosts](HUMAN_CONSTRUCTION_COSTS.md). ConstructionRefundPolicies shares action percentages with optional mods. ConstructionDemolition attributes authenticated custom demolition.

`ConstructionCosts.TryGetPlayerMaterialStock` (0.61.0) snapshots the five live materials
for an explicit player under the game engine monitor. Its `ConstructionMaterialStock`
keeps the four physical stocks unsigned and gold signed. Combine it with the live cost
row for simulation checks independent of the local HUD. [Integration guide](THIRD_PARTY_GUIDE.md#construction-material-stock-and-quarry-piles)

`APIShared.Buildings.QuarryPilePlacement` (0.61.0) exposes the native candidate query for
a new quarry, the indexed coordinates used by pile relocation, and a scoped filter for
one synchronous quarry build. [Integration guide](THIRD_PARTY_GUIDE.md#construction-material-stock-and-quarry-piles)

## Managed assembly audit tool

[AssemblyMetadata](../tools/AssemblyMetadata/README.md) is a game-independent
.NET 10 developer CLI for hash-bound, bounded metadata and complete selected IL
reports. Exact type/method filters do not expand to unrelated types or dependency
assemblies. See its guide for fresh-output, no-resolution and resource contracts;
[metadata evidence limits](NATIVE_COMPATIBILITY.md#inspecting-managed-dependencies)
remain separate from runtime/backend qualification.


## Native crash protection settings

APIShared 0.88.4 provides a default-enabled local startup switch for the native
region-search FIFO overflow correction in its own Mod Options tab. It works
without Pathfinding and can be disabled for troubleshooting; changes require a
restart and consumers cannot override the choice. See [startup protection
switches](NATIVE_COMPATIBILITY.md#local-startup-protection-switches) for persistence,
mission editability, compatibility and installation semantics.
